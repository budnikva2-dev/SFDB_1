using System;
using System.Collections.Generic;

namespace SFDB_1.Fluid;

public enum Medium { Gas, Liquid }

/// <summary>
/// 2D-решатель несжимаемой гомогенной смеси на шахматной (MAC) сетке.
/// Плотность переменная (идеальный газ + аддитивные объёмы жидкостей/твёрдых),
/// перенос массы/компонентов/энтальпии консервативный (TVD-потоки на гранях),
/// проекция давления согласована с массовым балансом, стенки — с_DISCRETIZED
/// вязкостью и законом Дарси–Вейсбаха для турбулентного трения.
/// Единицы: длина [м], время [с], скорость [м/с], давление [Па] (внутри),
/// плотность [кг/м³], температура [°C], энтальпия [Дж/кг].
/// </summary>
public class FluidSolver
{
    public const double MetersPerPixel = 0.01;      // 1 px эскиза = 1 см
    public const double Gravity = 9.81;             // м/с²
    public const double ScTurbulent = 0.7;
    public const double PrTurbulent = 0.7;

    public readonly int W, H, Cell;
    public readonly double OriginX, OriginY;
    public readonly double Dx;                      // физический размер ячейки [м]

    public byte[] Solid = Array.Empty<byte>();      // 0 = открытая ячейка, 1 = стенка, 2 = снаружи
    public int[] PortZone = Array.Empty<int>();     // >=0 — ячейка-порт с фиксированным давлением зоны
    public int[] DistWall = Array.Empty<int>();     // расстояние до ближайшей стенки в ячейках
    public double[] HydraulicD = Array.Empty<double>(); // гидравлический диаметр канала в ячейке [м]
    double[] Lm2 = Array.Empty<double>();   // квадрат длины смешения по ячейкам (константа сетки)

    // Круг 10: список внутренних ячеек и их активных соседей (строится при перестроении масок).
    // Порядок соседей строго: справа, слева, сверху, снизу — как в ApplyA, чтобы порядок
    // суммирования и все числа остались побитово прежними.
    int[] IntIdx = Array.Empty<int>();
    int[] IntNbr = Array.Empty<int>();
    byte[] IntDeg = Array.Empty<byte>();
    void BuildInterior()
    {
        var list = new List<int>(W * H);
        for (int j = 0; j < H; j++)
            for (int i = 0; i < W; i++)
                if (Interior(Ci(i, j))) list.Add(Ci(i, j));
        IntIdx = list.ToArray();
        IntNbr = new int[IntIdx.Length * 4];
        IntDeg = new byte[IntIdx.Length];
        for (int p = 0; p < IntIdx.Length; p++)
        {
            int k = IntIdx[p], i = k % W, j = k / W, deg = 0;
            if (UType[Ui(i + 1, j)] != 0) IntNbr[4 * p + deg++] = Ci(i + 1, j);
            if (UType[Ui(i, j)] != 0) IntNbr[4 * p + deg++] = Ci(i - 1, j);
            if (VType[Vi(i, j + 1)] != 0) IntNbr[4 * p + deg++] = Ci(i, j + 1);
            if (VType[Vi(i, j)] != 0) IntNbr[4 * p + deg++] = Ci(i, j - 1);
            IntDeg[p] = (byte)deg;
        }
    }

    // Граничные скорости (MAC): U[(W+1)*H] — нормаль по X, V[W*(H+1)] — по Y
    public float[] U = Array.Empty<float>(), V = Array.Empty<float>();
    float[] U0 = Array.Empty<float>(), V0 = Array.Empty<float>();
    public byte[] UType = Array.Empty<byte>(), VType = Array.Empty<byte>(); // 0 неактивна, 1 внутренняя, 2 порт
    public float[] URho = Array.Empty<float>(), VRho = Array.Empty<float>();
    float[] UNu = Array.Empty<float>(), VNu = Array.Empty<float>();

    public float[] P = Array.Empty<float>();        // избыточное давление [Па]
    public float[] T = Array.Empty<float>();        // температура [°C]
    public float[] Rho = Array.Empty<float>();      // плотность [кг/м³]
    public float[] C = Array.Empty<float>();        // скорость звука в ячейке [м/с]
    public float[] Ma = Array.Empty<float>();       // число Маха по локальной |U|
    public float[][] F = Array.Empty<float[]>();    // массовые доли компонентов
    readonly float[][] S = Array.Empty<float[]>();  // парциальные плотности ρ·Y [кг/м³]
    readonly float[] Enth = Array.Empty<float>();   // объёмная энтальпия ρ·cp·T [Дж/м³]
    readonly float[][] F0 = Array.Empty<float[]>();
    readonly float[] Enth0 = Array.Empty<float>();

    public readonly List<(float x, float y)> Particles = new();
    public List<ZoneSpec> ZoneSpecs = new();

    /// <summary>Параметры теплообмена стенки (по ячейкам стенки): коэффициент теплопередачи к среде
    /// за стенкой [Вт/(м²·К)] и её температура [°C]. Заполняются из линий эскиза (LineSeg.HWall/TWall).</summary>
    public double[] WallH = Array.Empty<double>(), WallT = Array.Empty<double>();
    /// <summary>Толщина внутренней стенки [м] и её теплопроводность [Вт/(м·К)]: 4 мм стали.</summary>
    public double WallThick = 0.004, WallK = 45.0;
    double[] filmBuf = Array.Empty<double>();
    public const double Tambient = 20.0;
    public Medium Medium = Medium.Gas;              // legacy-режим (свойства определяются составом)

    // Диагностика для проверок и отчёта
    public double MaxDivergence;                    // макс. остаточный массовый поток через ячейку [кг/(м·с)]
    public double MassIn, MassOut, MassImbalance;    // массовые расходы [кг/(м·с)] на границах-портах
    public double WallHeatWatts;                    // теплопотери через стенки [Вт на 1 м глубины]
    public double MaxSpeed;                         // макс. скорость [м/с]
    public double MaxMach;                          // макс. число Маха по полю
    public double MinSoundSpeed;                    // минимальная скорость звука в поле [м/с]
    public double SimTime;                          // физическое время [с]
    // H7: честность физического времени. Запрошено/пройдено/дефицит за вызов StepAdaptive [с].
    public double RequestedTime, AdvancedTime, TimeDeficit;

    /// <summary>Неизменяемый снимок полей для UI. Публикуется в конце StepAdaptive;
    /// UI читает только его — расчёт остаётся единственным писателем рабочих массивов.</summary>
    public sealed class FrameSnapshot
    {
        public float[] CU = Array.Empty<float>(), CV = Array.Empty<float>();
        public float[] P = Array.Empty<float>(), T = Array.Empty<float>(), Rho = Array.Empty<float>();
        public float[][] F = Array.Empty<float[]>();
        public (float x, float y)[] Particles = Array.Empty<(float, float)>();
        public double SimTime, MaxMach, MinSoundSpeed, RequestedTime, AdvancedTime;
    }
    public FrameSnapshot? Snap;
    void PublishSnapshot()
    {
        var sn = new FrameSnapshot
        {
            CU = (float[])CU.Clone(), CV = (float[])CV.Clone(),
            P = (float[])P.Clone(), T = (float[])T.Clone(), Rho = (float[])Rho.Clone(),
            F = new float[Components.Count][],
            Particles = Particles.ToArray(),
            SimTime = SimTime, MaxMach = MaxMach, MinSoundSpeed = MinSoundSpeed,
            RequestedTime = RequestedTime, AdvancedTime = AdvancedTime
        };
        for (int c = 0; c < Components.Count; c++) sn.F[c] = (float[])F[c].Clone();
        System.Threading.Volatile.Write(ref Snap, sn);
    }
    public int PressureIterations;
    /// <summary>H15: температура больше не подрезается молча. Нарушение принципа максимума
    /// (начальные + граничные данные) только сигнализируется; численная страховка отдельна.</summary>
    public int TempViolations;        // ячеек вне [tClampLo;tClampHi] за последний DeriveFields
    public double TempMaxExcess;      // максимальное превышение границы [K]
    public int TempGuardCount;        // неконечная T заменена фоном (страховка, не физика)
    /// <summary>Как часто пересчитывать скорость звука и число Маха [шагов]. Это показатели:
    /// на скорости, давления, перенос и теплообмен не влияют (подтверждено поиском по решению).</summary>
    public int ThermoEvery = 5;
    int thermoTick; bool thermoDirty = true;

    // ---- Профиль этапов шага (круг 9). Включается только на время замеров. ----
    public static bool Profiling;
    public static readonly long[] StageTicks = new long[9];
    public static readonly long[] StageCalls = new long[9];
    public static long CntFaceVisc, CntSound, CntTemp, CntPcgIter, CntSubstep, CntApplyA;
    public static readonly string[] StageNames =
        { "DeriveFields", "ViscosityDrag", "Buoyancy", "Project", "PortOutflow",
          "Transport", "WallHeat", "Particles", "Step_TOTAL" };
    public static void ProfReset()
    {
        Array.Clear(StageTicks, 0, StageTicks.Length);
        Array.Clear(StageCalls, 0, StageCalls.Length);
        CntFaceVisc = CntSound = CntTemp = CntPcgIter = CntSubstep = CntApplyA = 0;
    }
    static long ProfT0() => Profiling ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
    static void ProfT1(int stage, long t0)
    {
        if (!Profiling) return;
        StageTicks[stage] += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        StageCalls[stage]++;
    }
    public int IterOverride = 0, MaxPressureIter = 160;
    public bool DoProject = true;

    const double SorOmega = 1.72;
    const double ParticleMassKg = 1e-8;             // 10 мкг примеси на одну визуальную точку
    const int MaxParticles = 20000;
    readonly Random rnd = new(11);

    public FluidSolver(int cell, double minX, double minY, int w, int h)
    {
        Cell = cell; W = w; H = h; OriginX = minX; OriginY = minY;
        Dx = cell * MetersPerPixel;
        U = new float[(W + 1) * H]; V = new float[W * (H + 1)];
        U0 = new float[U.Length]; V0 = new float[V.Length];
        UType = new byte[U.Length]; VType = new byte[V.Length];
        URho = new float[U.Length]; VRho = new float[V.Length];
        UNu = new float[U.Length]; VNu = new float[V.Length];
        P = new float[W * H]; T = new float[W * H]; Rho = new float[W * H]; Enth = new float[W * H];
        C = new float[W * H]; Ma = new float[W * H];
        Enth0 = new float[W * H];
        F = new float[Components.Count][]; S = new float[Components.Count][]; F0 = new float[Components.Count][];
        for (int c = 0; c < Components.Count; c++)
        {
            F[c] = new float[W * H]; S[c] = new float[W * H]; F0[c] = new float[W * H];
        }
        PortZone = new int[W * H];
        Array.Fill(PortZone, -1);
        WallH = new double[W * H]; WallT = new double[W * H];
    }

    int Ci(int i, int j) => j * W + i;
    int Ui(int i, int j) => j * (W + 1) + i;
    int Vi(int i, int j) => j * W + i;
    bool Open(int i, int j) => i >= 0 && j >= 0 && i < W && j < H && Solid[Ci(i, j)] == 0;
    bool Interior(int k) => Solid[k] == 0 && PortZone[k] < 0;

    /// <summary>Инициализация полей после построения маски стенок и портов.</summary>
    public void Initialize()
    {
        CU = new float[W * H]; CV = new float[W * H];
        RefreshMasksCore();
        InitFields();
    }

    /// <summary>Warm-start: пересчитать маски и граничные условия после переключения портов/арматуры.
    /// Поля скорости, температуры и состава в области сохраняются (расчёт продолжается).</summary>
    public void RefreshMasks()
    {
        RefreshMasksCore();
        for (int k = 0; k < U.Length; k++) if (UType[k] == 0) { U[k] = 0; U0[k] = 0; }
        for (int k = 0; k < V.Length; k++) if (VType[k] == 0) { V[k] = 0; V0[k] = 0; }
        for (int k = 0; k < W * H; k++)
        {
            int pz = PortZone[k];
            if (pz < 0 || pz >= ZoneSpecs.Count) continue;
            var z = ZoneSpecs[pz];
            double[] y = z.Comp.MassFractions();
            double rk = MixtureProps.Density(y, Components.Atmosphere + z.P * 1000.0, z.T);
            P[k] = (float)(z.P * 1000.0);
            T[k] = (float)z.T;
            Rho[k] = (float)rk;
            Enth[k] = (float)EnthOf(y, rk, z.T);
            for (int c = 0; c < Components.Count; c++) { F[c][k] = (float)y[c]; S[c][k] = (float)(rk * y[c]); }
        }
    }

    /// <summary>Маски: расстояние до стенки, гидравлический диаметр, типы граней, клампы температуры.</summary>
    void RefreshMasksCore()
    {
        DistWall = new int[W * H];
        HydraulicD = new double[W * H];
        Lm2 = new double[W * H];
        for (int j = 0; j < H; j++)
            for (int i = 0; i < W; i++)
            {
                int k = Ci(i, j);
                if (Solid[k] != 0) { DistWall[k] = 0; continue; }
                int d = 1;
                while (true)
                {
                    bool hit = !Open(i - d, j) || !Open(i + d, j) || !Open(i, j - d) || !Open(i, j + d);
                    if (hit || d > Math.Max(W, H)) break;
                    d++;
                }
                DistWall[k] = d;
                // локальный гидравлический диаметр по расстояниям до противоположных стенок
                int lx = 1, rx = 1, dy = 1, uy = 1;
                while (Open(i - lx, j) && lx < W) lx++;
                while (Open(i + rx, j) && rx < W) rx++;
                while (Open(i, j - dy) && dy < H) dy++;
                while (Open(i, j + uy) && uy < H) uy++;
                double lenX = (lx + rx - 1) * Dx, lenY = (dy + uy - 1) * Dx;
                HydraulicD[k] = Math.Max(Dx, 2 * lenX * lenY / Math.Max(1e-6, lenX + lenY));
                { double distC = Math.Max(1, DistWall[k]) * Dx; double lmC = Math.Min(0.41 * distC, 0.5 * HydraulicD[k]); Lm2[k] = lmC * lmC; }
            }

        // типы граней и давление портов
        for (int j = 0; j < H; j++)
            for (int i = 0; i <= W; i++)
            {
                int ku = Ui(i, j);
                bool l = i > 0 && Solid[Ci(i - 1, j)] == 0, r = i < W && Solid[Ci(i, j)] == 0;
                bool lp = l && PortZone[Ci(i - 1, j)] >= 0, rp = r && PortZone[Ci(i, j)] >= 0;
                UType[ku] = (byte)(l && r && !(lp && rp) ? (lp || rp ? 2 : 1) : 0);
            }
        for (int j = 0; j <= H; j++)
            for (int i = 0; i < W; i++)
            {
                int kv = Vi(i, j);
                bool d = j > 0 && Solid[Ci(i, j - 1)] == 0, u = j < H && Solid[Ci(i, j)] == 0;
                bool dp = d && PortZone[Ci(i, j - 1)] >= 0, up = u && PortZone[Ci(i, j)] >= 0;
                VType[kv] = (byte)(d && u && !(dp && up) ? (dp || up ? 2 : 1) : 0);
            }

        double tLo = Tambient, tHi = Tambient;
        foreach (var z in ZoneSpecs)
            if (z.Cells.Count > 0) { tLo = Math.Min(tLo, z.T); tHi = Math.Max(tHi, z.T); }
        for (int k = 0; k < W * H; k++)
            if (Solid[k] == 1 && WallH[k] > 0) { tLo = Math.Min(tLo, WallT[k]); tHi = Math.Max(tHi, WallT[k]); }
        // H14: принцип максимума ограничивает T начальными И граничными данными. Раньше учитывались
        // только текущие порты/стенки, поэтому после закрытия горячего источника (warm-start,
        // переключение арматуры) оставшаяся в аппарате горячая среда объявлялась холодной.
        // Инвентаризуем фактическое тепловое состояние; признак наличия среды — сумма S > 0
        // (при первой инициализации поля ещё нулевые, и цикл ничего не добавляет).
        double[] ySt = new double[Components.Count];
        for (int k = 0; k < W * H; k++)
        {
            if (Solid[k] != 0) continue;
            double sumSt = 0;
            for (int c = 0; c < Components.Count; c++) { double sv = Math.Max(0, S[c][k]); ySt[c] = sv; sumSt += sv; }
            if (sumSt <= 1e-12) continue;
            for (int c = 0; c < Components.Count; c++) ySt[c] /= sumSt;
            double tState = TempOf(ySt, Enth[k], sumSt, T[k]);
            tLo = Math.Min(tLo, tState); tHi = Math.Max(tHi, tState);
        }
        tClampLo = tLo - 0.1; tClampHi = tHi + 0.1;   // пассивная T: начальные + граничные данные, зазор 0.1
        BuildInterior();
        thermoDirty = true;
    }

    /// <summary>Начальные поля: воздух при 20 °C, давления/температуры/состав на портах.</summary>
    void InitFields()
    {
        double[] air = Composition.DefaultAir().MassFractions();
        double rho0 = MixtureProps.Density(air, Components.Atmosphere, Tambient);
        for (int k = 0; k < W * H; k++)
        {
            if (Solid[k] != 0) continue;
            int pz = PortZone[k];
            double pAbs, tk; double[] y;
            if (pz >= 0 && pz < ZoneSpecs.Count)
            {
                var z = ZoneSpecs[pz];
                pAbs = Components.Atmosphere + z.P * 1000.0;
                tk = z.T;
                y = z.Comp.MassFractions();
                P[k] = (float)(z.P * 1000.0);
            }
            else
            {
                pAbs = Components.Atmosphere;
                tk = Tambient;
                y = air;
                P[k] = 0;
            }
            double rk = MixtureProps.Density(y, pAbs, tk);
            Rho[k] = (float)rk;
            T[k] = (float)tk;
            Enth[k] = (float)EnthOf(y, rk, tk);
            for (int c = 0; c < Components.Count; c++) { F[c][k] = (float)y[c]; S[c][k] = (float)(rk * y[c]); }
        }
    }

    // ---------- Выборка граничных полей в произвольной точке (мировые координаты) ----------

    double SampleU(float[] arr, double x, double y)
    {
        double fx = (x - OriginX) / Dx, fy = (y - OriginY) / Dx - 0.5;
        int i0 = Math.Clamp((int)Math.Floor(fx), 0, W), j0 = Math.Clamp((int)Math.Floor(fy), 0, H - 1);
        int i1 = Math.Min(i0 + 1, W), j1 = Math.Min(j0 + 1, H - 1);
        double sx = Math.Clamp(fx - i0, 0, 1), sy = Math.Clamp(fy - j0, 0, 1);
        return (arr[Ui(i0, j0)] * (1 - sx) + arr[Ui(i1, j0)] * sx) * (1 - sy)
             + (arr[Ui(i0, j1)] * (1 - sx) + arr[Ui(i1, j1)] * sx) * sy;
    }

    double SampleV(float[] arr, double x, double y)
    {
        double fx = (x - OriginX) / Dx - 0.5, fy = (y - OriginY) / Dx;
        int i0 = Math.Clamp((int)Math.Floor(fx), 0, W - 1), j0 = Math.Clamp((int)Math.Floor(fy), 0, H);
        int i1 = Math.Min(i0 + 1, W - 1), j1 = Math.Min(j0 + 1, H);
        double sx = Math.Clamp(fx - i0, 0, 1), sy = Math.Clamp(fy - j0, 0, 1);
        return (arr[Vi(i0, j0)] * (1 - sx) + arr[Vi(i1, j0)] * sx) * (1 - sy)
             + (arr[Vi(i0, j1)] * (1 - sx) + arr[Vi(i1, j1)] * sx) * sy;
    }

    /// <summary>Samples velocity using the particle grid's world-pixel coordinate convention.</summary>
    double SampleUPx(float[] arr, double xPx, double yPx)
        => SampleU(arr, (xPx - OriginX) / Cell * Dx + OriginX, (yPx - OriginY) / Cell * Dx + OriginY);

    /// <summary>Samples velocity using the particle grid's world-pixel coordinate convention.</summary>
    double SampleVPx(float[] arr, double xPx, double yPx)
        => SampleV(arr, (xPx - OriginX) / Cell * Dx + OriginX, (yPx - OriginY) / Cell * Dx + OriginY);

    // ---------- Основной шаг по физическому времени dt [с] ----------

    /// <summary>Ячейковые (усреднённые с граней) скорости для визуализации и пробы.</summary>
    public float[] CU = [], CV = [];
    double tClampLo = -100, tClampHi = 800;

    /// <summary>Устойчивое продвижение на интервал dt с разбиением по CFL/вязкости.
    /// Возвращает фактически пройденное время [с]; дефицит не скрывается (H7).</summary>
    public double StepAdaptive(double dt, int maxSubsteps = 120)
    {
        double requested = Math.Clamp(dt, 0, 0.05);
        double left = requested;
        for (int n = 0; n < maxSubsteps && left > 1e-9; n++)
        {
            double cfl = 0.35 * Dx / Math.Max(1.0, MaxSpeed);
            double maxNu = 0.005;
            if (n == 0)
                for (int k = 0; k < W * H; k++)
                    if (Solid[k] == 0) maxNu = Math.Max(maxNu, FaceViscosity(k, 50));
            double visc = 0.22 * Dx * Dx / maxNu;
            // не выходить за остаток интервала: нижний зажим 1e-6 не должен превышать left
            double sub = Math.Min(left, Math.Clamp(Math.Min(left, Math.Min(cfl, visc)), 1e-6, 0.002));
            Step(sub);
            left -= sub;
        }
        RequestedTime = requested;
        TimeDeficit = Math.Max(0.0, left);
        AdvancedTime = requested - TimeDeficit;
        PublishSnapshot();
        return AdvancedTime;
    }

    public void Step(double dt)
    {
        if (dt <= 0) return;
        dt = Math.Min(dt, 0.1);
        SimTime += dt;
        CntSubstep++;
        long pfAll = ProfT0();

        // 0) производные поля по парциальным плотностям
        long pf0 = ProfT0(); DeriveFields(); ProfT1(0, pf0);

        // 1) полулагранжева адвекция граничных скоростей + вязкость + трение + плавучесть
        Array.Copy(U, U0, U.Length); Array.Copy(V, V0, V.Length);
        double invDx = 1.0 / Dx;
        for (int j = 0; j < H; j++)
            for (int i = 0; i <= W; i++)
            {
                int k = Ui(i, j);
                if (UType[k] == 0) { U[k] = 0; continue; }
                double x = OriginX + i * Dx, y = OriginY + (j + 0.5) * Dx;
                double u = U0[k], v = SampleV(V0, x, y);
                U[k] = (float)SampleU(U0, x - u * dt, y - v * dt);
            }
        for (int j = 0; j <= H; j++)
            for (int i = 0; i < W; i++)
            {
                int k = Vi(i, j);
                if (VType[k] == 0) { V[k] = 0; continue; }
                double x = OriginX + (i + 0.5) * Dx, y = OriginY + j * Dx;
                double u = SampleU(U0, x, y), v = V0[k];
                V[k] = (float)SampleV(V0, x - u * dt, y - v * dt);
            }
        long pf1 = ProfT0(); ApplyViscosityAndWallDrag(dt); ProfT1(1, pf1);
        long pf2 = ProfT0(); ApplyBuoyancy(dt); ProfT1(2, pf2);

        // 2) проекция давления (согласованный массовый баланс)
        long pf3 = ProfT0();
        if (DoProject) Project(dt);
        else ComputeDiagnostics();
        ProfT1(3, pf3);

        // 2b) границы портов по направлению потока: втекание — состояние порта (T, состав),
        //     вытекание — нулевой градиент (иначе порт-сток навязывал бы свою температуру)
        long pf4 = ProfT0(); ApplyPortOutflow(); ProfT1(4, pf4);

        // 3) консервативный перенос компонентов и энтальпии
        long pf5 = ProfT0(); TransportScalars(dt, invDx); ProfT1(5, pf5);

        // 4) теплопотери через стенки
        long pf6 = ProfT0(); ApplyWallHeat(dt); ProfT1(6, pf6);

        // 5) частицы механических примесей, связанные с ppm
        long pf7 = ProfT0(); TransportParticles(dt); ProfT1(7, pf7);
        ProfT1(8, pfAll);
    }

    void DeriveFields()
    {
        TempViolations = 0; TempMaxExcess = 0; TempGuardCount = 0;
        bool doThermo = thermoDirty || ThermoEvery <= 1 || thermoTick % ThermoEvery == 0;
        thermoTick++; thermoDirty = false;
        double[] y = new double[Components.Count];
        for (int k = 0; k < W * H; k++)
        {
            if (Solid[k] != 0) continue;
            double sum = 0;
            for (int c = 0; c < Components.Count; c++) sum += Math.Max(0, S[c][k]);
            double r = Math.Max(0.05, sum);   // защита от «вакуумной» ячейки при ads/diff
            double inv = 1.0 / r;
            double sn = 0;
            for (int c = 0; c < Components.Count; c++)
            {
                y[c] = Math.Max(0, S[c][k]) * inv;
                sn += y[c];
            }
            if (sn > 1e-9 && Math.Abs(sn - 1) > 1e-5)
                for (int c = 0; c < Components.Count; c++) y[c] /= sn;
            Rho[k] = (float)r;
            for (int c = 0; c < Components.Count; c++) F[c][k] = (float)y[c];
            // H5: T из энтальпии с cp(T), тёплый старт от T прошлого шага.
            // H15: принцип максимума — свойство схемы, а не принуждение. Выход за границы
            // начальных+граничных данных НЕ исправляется молча, а считается и показывается.
            double tRaw = TempOf(y, Enth[k], r, T[k]);
            if (!double.IsFinite(tRaw)) { tRaw = Tambient; TempGuardCount++; }
            double excess = Math.Max(tClampLo - tRaw, tRaw - tClampHi);
            if (excess > 1e-6) { TempViolations++; TempMaxExcess = Math.Max(TempMaxExcess, excess); }
            T[k] = (float)tRaw;
            int ci = k % W, cj = k / W;
            CU[k] = (float)(0.5 * (U[Ui(ci, cj)] + U[Ui(ci + 1, cj)]));
            CV[k] = (float)(0.5 * (V[Vi(ci, cj)] + V[Vi(ci, cj + 1)]));
            // термодинамика: скорость звука по EOS (правило Вуда) и число Маха
            if (doThermo)
            {
                CntSound++; double cLoc = Thermo.SoundSpeed(y, Components.Atmosphere + P[k], T[k]);
                C[k] = (float)cLoc;
                Ma[k] = (float)(Math.Sqrt((double)CU[k] * CU[k] + CV[k] * CV[k]) / Math.Max(1.0, cLoc));
            }
        }
    }

    /// <summary>Вязкость на грани: молекулярная + турбулентная (длина смешения Прандтля).</summary>
    double[] yBuf = new double[Components.Count];
    double[] yFBuf = new double[Components.Count];
    float[][]? dSBuf;
    float[]? dHBuf;
    float[]? rhsBuf, iruBuf, irvBuf, pcgR, pcgZ, pcgD, pcgAD, pcgDiag;

    double FaceViscosity(int kCell, double shear)
    {
        CntFaceVisc++;
        for (int c = 0; c < Components.Count; c++) yBuf[c] = F[c][kCell];
        double mu = MixtureProps.Viscosity(yBuf, P[kCell] + Components.Atmosphere, T[kCell]);
        double nu = mu / Math.Max(1e-4, Rho[kCell]);
        double lm2 = Lm2.Length == W * H ? Lm2[kCell] : Sq(Math.Min(0.41 * Math.Max(1, DistWall[kCell]) * Dx, 0.5 * HydraulicD[kCell]));
        return Math.Min(0.05, nu + lm2 * Math.Min(shear, 500));
    }
    static double Sq(double v) => v * v;
    /// <summary>Та же вязкость, но молекулярная часть посчитана один раз на ячейку при входе
    /// в метод: внутри метода состав/давление/температура/плотность не меняются.</summary>
    double FaceViscosityCached(int kCell, double shear, double[] nuMol)
    {
        CntFaceVisc++;
        return Math.Min(0.05, nuMol[kCell] + Lm2[kCell] * Math.Min(shear, 500));
    }
    /// <summary>Молекулярная кинематическая вязкость по ячейкам на время одного метода.</summary>
    double[] BuildNuMol()
    {
        var arr = new double[W * H];
        for (int k = 0; k < W * H; k++)
        {
            if (Solid[k] != 0) continue;
            for (int c = 0; c < Components.Count; c++) yBuf[c] = F[c][k];
            arr[k] = MixtureProps.Viscosity(yBuf, P[k] + Components.Atmosphere, T[k]) / Math.Max(1e-4, Rho[k]);
        }
        return arr;
    }

    void ApplyViscosityAndWallDrag(double dt)
    {
        double h2 = Dx * Dx;
        var nuMol = BuildNuMol();   // один раз на метод: внутри меняются только U/V
        // явная диффузия с ограничением устойчивости по подшагам
        double maxNu = 1e-5;
        for (int k = 0; k < W * H; k++)
            if (Solid[k] == 0) maxNu = Math.Max(maxNu, FaceViscosityCached(k, 50, nuMol));
        double dtSafe = Math.Min(dt, 0.22 * h2 / maxNu);
        int sub = Math.Max(1, (int)Math.Ceiling(dt / dtSafe));
        double ds = dt / sub;

        for (int it = 0; it < sub; it++)
        {
            Array.Copy(U, U0, U.Length); Array.Copy(V, V0, V.Length);
            // U-грани: лапласиан по X и Y + трение о стенки по Y
            for (int j = 0; j < H; j++)
                for (int i = 0; i <= W; i++)
                {
                    int k = Ui(i, j);
                    if (UType[k] == 0) continue;
                    int cRef = i < W ? Ci(i, j) : Ci(i - 1, j);
                    // H2+H8: поперечный сдвиг du/dy. Соседние грани Ui(i,j±1) отстоят на 2*Dx;
                    // у стенки — no-slip на расстоянии Dx/2 от грани.
                    double shY = (j > 0 && UType[Ui(i, j - 1)] != 0 && j < H - 1 && UType[Ui(i, j + 1)] != 0)
                        ? (U0[Ui(i, j - 1)] - U0[Ui(i, j + 1)]) / (2 * Dx)
                        : U0[k] / (0.5 * Dx);
                    double nu = FaceViscosityCached(cRef, Math.Abs(shY), nuMol);
                    UNu[k] = (float)nu;
                    double lap = 0;
                    if (i > 0 && UType[Ui(i - 1, j)] != 0) lap += nu * (U0[Ui(i - 1, j)] - U0[k]) / h2;
                    if (i < W && UType[Ui(i + 1, j)] != 0) lap += nu * (U0[Ui(i + 1, j)] - U0[k]) / h2;
                    if (j > 0 && UType[Ui(i, j - 1)] != 0) lap += nu * (U0[Ui(i, j - 1)] - U0[k]) / h2;
                    if (j < H - 1 && UType[Ui(i, j + 1)] != 0) lap += nu * (U0[Ui(i, j + 1)] - U0[k]) / h2;
                    double u = U0[k] + ds * lap;
                    // касательная стенка сверху/снизу → закон Дарси–Вейсбаха (турбулентное трение)
                    int walls = 0;
                    double dh = Dx;
                    double rho = Rho[cRef];
                    if (j > 0 && !Open(i, j - 1) && Open(i, j)) { walls++; dh = HydraulicD[cRef]; }
                    if (j < H - 1 && !Open(i, j + 1) && Open(i, j)) { walls++; dh = HydraulicD[cRef]; }
                    if (walls > 0)
                    {
                        for (int c = 0; c < Components.Count; c++) yBuf[c] = F[c][cRef];
                        double mu = MixtureProps.Viscosity(yBuf, P[cRef] + Components.Atmosphere, T[cRef]);
                        double re = Math.Abs(u) * rho * dh / Math.Max(1e-6, mu);
                        double fD = FrictionFactor(re, dh);
                        double dragK = walls * fD * Math.Abs(u) / (8.0 * Dx);
                        u /= 1.0 + ds * dragK;
                    }
                    U[k] = (float)u;
                }
            // V-грани: лапласиан + трение о вертикальные стенки
            for (int j = 0; j <= H; j++)
                for (int i = 0; i < W; i++)
                {
                    int k = Vi(i, j);
                    if (VType[k] == 0) continue;
                    int cRef = j < H ? Ci(i, j) : Ci(i, j - 1);
                    // H2+H8: поперечный сдвиг dv/dx. Соседние грани Vi(i±1,j) отстоят на 2*Dx.
                    double shX = (i > 0 && VType[Vi(i - 1, j)] != 0 && i < W - 1 && VType[Vi(i + 1, j)] != 0)
                        ? (V0[Vi(i - 1, j)] - V0[Vi(i + 1, j)]) / (2 * Dx)
                        : V0[k] / (0.5 * Dx);
                    double nu = FaceViscosityCached(cRef, Math.Abs(shX), nuMol);
                    VNu[k] = (float)nu;
                    double lap = 0;
                    if (i > 0 && VType[Vi(i - 1, j)] != 0) lap += nu * (V0[Vi(i - 1, j)] - V0[k]) / h2;
                    if (i < W - 1 && VType[Vi(i + 1, j)] != 0) lap += nu * (V0[Vi(i + 1, j)] - V0[k]) / h2;
                    if (j > 0 && VType[Vi(i, j - 1)] != 0) lap += nu * (V0[Vi(i, j - 1)] - V0[k]) / h2;
                    if (j < H && VType[Vi(i, j + 1)] != 0) lap += nu * (V0[Vi(i, j + 1)] - V0[k]) / h2;
                    double v = V0[k] + ds * lap;
                    int walls = 0;
                    double dh = Dx;
                    double rho = Rho[cRef];
                    if (i > 0 && !Open(i - 1, j) && Open(i, j)) { walls++; dh = HydraulicD[cRef]; }
                    if (i < W - 1 && !Open(i + 1, j) && Open(i, j)) { walls++; dh = HydraulicD[cRef]; }
                    if (walls > 0)
                    {
                        for (int c = 0; c < Components.Count; c++) yBuf[c] = F[c][cRef];
                        double mu = MixtureProps.Viscosity(yBuf, P[cRef] + Components.Atmosphere, T[cRef]);
                        double re = Math.Abs(v) * rho * dh / Math.Max(1e-6, mu);
                        double fD = FrictionFactor(re, dh);
                        double dragK = walls * fD * Math.Abs(v) / (8.0 * Dx);
                        v /= 1.0 + ds * dragK;
                    }
                    V[k] = (float)v;
                }
        }
        // неактивные грани — всегда ноль
        for (int k = 0; k < U.Length; k++) if (UType[k] == 0) U[k] = 0;
        for (int k = 0; k < V.Length; k++) if (VType[k] == 0) V[k] = 0;
    }

    void ApplyBuoyancy(double dt)
    {
        double sum = 0, n = 0;
        for (int k = 0; k < W * H; k++) if (Interior(k)) { sum += Rho[k]; n++; }
        double refRho = n > 0 ? sum / n : 1.2;
        for (int j = 1; j < H; j++)
            for (int i = 0; i < W; i++)
            {
                int k = Vi(i, j);
                if (VType[k] != 1) continue;   // плавучесть только на внутренних гранях
                int d = Ci(i, j - 1), u = Ci(i, j);
                double r = 0.5 * (Rho[d] + Rho[u]);
                V[k] += (float)(dt * Gravity * (refRho - r) / refRho);
            }
    }

    void UpwindDensities()
    {
        for (int j = 0; j < H; j++)
            for (int i = 0; i <= W; i++)
            {
                int k = Ui(i, j);
                if (UType[k] == 0) continue;
                int l = Ci(i - 1, j), r = Ci(i, j);
                URho[k] = U[k] >= 0 ? Rho[l] : Rho[r];
            }
        for (int j = 0; j <= H; j++)
            for (int i = 0; i < W; i++)
            {
                int k = Vi(i, j);
                if (VType[k] == 0) continue;
                int d = Ci(i, j - 1), u = Ci(i, j);
                VRho[k] = V[k] >= 0 ? Rho[d] : Rho[u];
            }
    }

    /// <summary>Решение уравнения Пуассона для давления с согласованными D и G
    /// и граничными условиями Дирихле в ячейках-портах.</summary>
    void Project(double dt)
    {
        UpwindDensities();
        double h = Dx;
        if (rhsBuf is null) rhsBuf = new float[W * H];
        if (iruBuf is null) iruBuf = new float[U.Length];
        if (irvBuf is null) irvBuf = new float[V.Length];
        var rhs = rhsBuf; var iru = iruBuf; var irv = irvBuf;
        // обратная плотность на гранях для коррекции импульса u -= dt/ρ ∇p
        for (int k = 0; k < iru.Length; k++) iru[k] = (float)(1.0 / Math.Max(0.05, URho[k]));
        for (int k = 0; k < irv.Length; k++) irv[k] = (float)(1.0 / Math.Max(0.05, VRho[k]));
        int maxIter = IterOverride > 0 ? IterOverride : MaxPressureIter;

        for (int j = 0; j < H; j++)
            for (int i = 0; i < W; i++)
            {
                int k = Ci(i, j);
                if (!Interior(k)) continue;
                double netMass = 0;
                // массовый поток через каждую активную грань из ячейки k (положительный — наружу)
                if (UType[Ui(i + 1, j)] != 0) netMass += URho[Ui(i + 1, j)] * U[Ui(i + 1, j)] * h;
                if (UType[Ui(i, j)] != 0) netMass -= URho[Ui(i, j)] * U[Ui(i, j)] * h;
                if (VType[Vi(i, j + 1)] != 0) netMass += VRho[Vi(i, j + 1)] * V[Vi(i, j + 1)] * h;
                if (VType[Vi(i, j)] != 0) netMass -= VRho[Vi(i, j)] * V[Vi(i, j)] * h;
                rhs[k] = (float)(-netMass / dt);
            }

        // предобусловленный метод сопряжённых градиентов (PCG):
        // массово-консервативный лапласиан ∇²p = ∇·(ρu)/dt, коррекция u -= dt/ρ ∇p
        // ⇒ ∇·(ρu') = 0, масса сохраняется при переменной плотности (метан/вода/воздух)
        int n = W * H;
        pcgR ??= new float[n]; pcgZ ??= new float[n]; pcgD ??= new float[n];
        pcgAD ??= new float[n]; pcgDiag ??= new float[n];
        var r = pcgR; var z = pcgZ; var d = pcgD; var ad = pcgAD; var diagArr = pcgDiag;

        void ApplyA(float[] x, float[] ax)
        {
            CntApplyA++;
            for (int p = 0; p < IntIdx.Length; p++)
            {
                int k = IntIdx[p], b = 4 * p, deg = IntDeg[p];
                double sum = 0;
                for (int t = 0; t < deg; t++) sum += x[k] - x[IntNbr[b + t]];
                ax[k] = (float)sum;
            }
        }
        double bscale = 0;
        ApplyA(P, ad);
        double rz = 0;
        for (int p = 0; p < IntIdx.Length; p++)
        {
            int k = IntIdx[p];
            double dg = IntDeg[p];
            diagArr[k] = (float)dg;
            r[k] = (float)(rhs[k] - ad[k]);
            z[k] = (float)(r[k] / Math.Max(1e-9, dg));
            d[k] = z[k];
            rz += r[k] * z[k];
            bscale = Math.Max(bscale, Math.Abs(r[k]));
        }
        int iters = 0;
        // H1: критерий относительный — остаточный дисбаланс <= 0.01% характерного потока.
        // Абсолютный пол 0.02 Па отключал проекцию на медленных течениях (ниже ~0.6 мм/с при Dx=4 см).
        double tol = 1e-4 * bscale;
        for (int it = 0; it < maxIter && Math.Sqrt(rz) > tol; it++)
        {
            ApplyA(d, ad);
            double dad = 0;
            for (int p = 0; p < IntIdx.Length; p++) { int k = IntIdx[p]; dad += d[k] * ad[k]; }
            if (dad <= 1e-20) { iters = it + 1; break; }
            double alpha = rz / dad;
            double rzNew = 0;
            for (int p = 0; p < IntIdx.Length; p++)
            {
                int k = IntIdx[p];
                P[k] += (float)(alpha * d[k]);
                r[k] -= (float)(alpha * ad[k]);
                z[k] = (float)(r[k] / Math.Max(1e-9, diagArr[k]));
                rzNew += r[k] * z[k];
            }
            if (Math.Sqrt(rzNew) < tol) { iters = it + 1; break; }
            double beta = rzNew / Math.Max(1e-30, rz);
            for (int p = 0; p < IntIdx.Length; p++) { int k = IntIdx[p]; d[k] = (float)(z[k] + beta * d[k]); }
            rz = rzNew;
            iters = it + 1;
        }
        PressureIterations = iters; CntPcgIter += iters;
        // физический предел: абсолютное давление не может быть ниже ~1 кПа; сверху — предел шкалы ати
        double pFloor = -Components.Atmosphere + 1000.0;
        double pCeil = Components.AtiToKPa(500) * 1000.0 * 1.05;
        for (int p = 0; p < IntIdx.Length; p++) { int k = IntIdx[p]; P[k] = (float)Math.Clamp(P[k], pFloor, pCeil); }

        // коррекция граничных скоростей: u -= dt/ρ * (P_R - P_L)/h (согласована с оператором выше)
        double maxV = Math.Max(4.0, 0.45 * h / dt);
        for (int j = 0; j < H; j++)
            for (int i = 0; i <= W; i++)
            {
                int k = Ui(i, j);
                if (UType[k] == 0) continue;
                double pr = P[Ci(Math.Min(i, W - 1), j)], pl = P[Ci(Math.Max(i - 1, 0), j)];
                U[k] = (float)Math.Clamp(U[k] - dt * iru[k] * (pr - pl) / h, -maxV, maxV);
            }
        for (int j = 0; j <= H; j++)
            for (int i = 0; i < W; i++)
            {
                int k = Vi(i, j);
                if (VType[k] == 0) continue;
                double pu = P[Ci(i, Math.Min(j, H - 1))], pd = P[Ci(i, Math.Max(j - 1, 0))];
                V[k] = (float)Math.Clamp(V[k] - dt * irv[k] * (pu - pd) / h, -maxV, maxV);
            }
        ComputeDiagnostics();
    }

    void ComputeDiagnostics()
    {
        UpwindDensities();
        double h = Dx, maxDiv = 0;
        double massIn = 0, massOut = 0;
        for (int j = 0; j < H; j++)
            for (int i = 0; i < W; i++)
            {
                int k = Ci(i, j);
                if (!Interior(k)) continue;
                double net = 0;
                if (UType[Ui(i + 1, j)] != 0) net += URho[Ui(i + 1, j)] * U[Ui(i + 1, j)] * h;
                if (UType[Ui(i, j)] != 0) net -= URho[Ui(i, j)] * U[Ui(i, j)] * h;
                if (VType[Vi(i, j + 1)] != 0) net += VRho[Vi(i, j + 1)] * V[Vi(i, j + 1)] * h;
                if (VType[Vi(i, j)] != 0) net -= VRho[Vi(i, j)] * V[Vi(i, j)] * h;
                maxDiv = Math.Max(maxDiv, Math.Abs(net));
                // учёт потоков через порты (H11: сосед только внутри домена — иначе Ci(i±1,j)
                // переносит строку, а на границе даёт выход за массив)
                if (i + 1 < W && PortZone[Ci(i + 1, j)] >= 0 && UType[Ui(i + 1, j)] != 0)
                { double f = URho[Ui(i + 1, j)] * U[Ui(i + 1, j)] * h; if (f > 0) massOut += f; else massIn -= f; }
                if (i > 0 && PortZone[Ci(i - 1, j)] >= 0 && UType[Ui(i, j)] != 0)
                { double f = -URho[Ui(i, j)] * U[Ui(i, j)] * h; if (f > 0) massOut += f; else massIn -= f; }
                if (j + 1 < H && PortZone[Ci(i, j + 1)] >= 0 && VType[Vi(i, j + 1)] != 0)
                { double f = VRho[Vi(i, j + 1)] * V[Vi(i, j + 1)] * h; if (f > 0) massOut += f; else massIn -= f; }
                if (j > 0 && PortZone[Ci(i, j - 1)] >= 0 && VType[Vi(i, j)] != 0)
                { double f = -VRho[Vi(i, j)] * V[Vi(i, j)] * h; if (f > 0) massOut += f; else massIn -= f; }
            }
        MaxDivergence = maxDiv;
        MassIn = massIn; MassOut = massOut;
        MassImbalance = Math.Abs(massIn - massOut) / Math.Max(1e-9, Math.Max(massIn, massOut));
        double vmax = 0;
        for (int k = 0; k < U.Length; k++) if (UType[k] != 0) vmax = Math.Max(vmax, Math.Abs(U[k]));
        for (int k = 0; k < V.Length; k++) if (VType[k] != 0) vmax = Math.Max(vmax, Math.Abs(V[k]));
        MaxSpeed = vmax;
        double mmax = 0, cmin = double.MaxValue;
        for (int k = 0; k < W * H; k++)
        {
            if (Solid[k] != 0) continue;
            if (C[k] > 0) cmin = Math.Min(cmin, C[k]);
            mmax = Math.Max(mmax, Ma[k]);
        }
        MaxMach = mmax;
        MinSoundSpeed = cmin == double.MaxValue ? 0 : cmin;
    }

    /// <summary>Эквивалентная шероховатость стенок [мм]; по умолчанию — новая сталь 0,045 мм.</summary>
    public double RoughnessMm = 0.045;

    /// <summary>Коэффициент трения Дарси: Хааланд для турбулентного режима, 64/Re для ламинарного.</summary>
    public double FrictionFactor(double re, double dh)
    {
        if (re <= 0) return 0;
        if (re <= 2300) return 64.0 / re;
        double rel = RoughnessMm * 1e-3 / Math.Max(1e-9, dh);
        double inv = -1.8 * Math.Log10(Math.Pow(rel / 3.7, 1.11) + 6.9 / re);
        return 1.0 / Math.Max(1e-6, inv * inv);
    }

    /// <summary>Граничные условия портов по направлению потока. Порт не задаёт направление:
    /// если поток втекает — берётся состояние порта (T, состав), если вытекает — нулевой градиент
    /// от соседней ячейки области. Давление порта всегда задано (Дирихле, см. Project).</summary>
    void ApplyPortOutflow()
    {
        int nc = Components.Count;
        for (int j = 0; j < H; j++)
            for (int i = 0; i < W; i++)
            {
                int k = Ci(i, j);
                if (Solid[k] != 0 || PortZone[k] < 0) continue;
                double outNet = 0, bestIn = 0; int kB = -1;
                if (i + 1 < W && Interior(Ci(i + 1, j)) && UType[Ui(i + 1, j)] != 0)
                { double f = U[Ui(i + 1, j)]; outNet += f; if (-f > bestIn) { bestIn = -f; kB = Ci(i + 1, j); } }
                if (i - 1 >= 0 && Interior(Ci(i - 1, j)) && UType[Ui(i, j)] != 0)
                { double f = -U[Ui(i, j)]; outNet += f; if (-f > bestIn) { bestIn = -f; kB = Ci(i - 1, j); } }
                if (j + 1 < H && Interior(Ci(i, j + 1)) && VType[Vi(i, j + 1)] != 0)
                { double f = V[Vi(i, j + 1)]; outNet += f; if (-f > bestIn) { bestIn = -f; kB = Ci(i, j + 1); } }
                if (j - 1 >= 0 && Interior(Ci(i, j - 1)) && VType[Vi(i, j)] != 0)
                { double f = -V[Vi(i, j)]; outNet += f; if (-f > bestIn) { bestIn = -f; kB = Ci(i, j - 1); } }
                if (outNet > 0)
                {
                    // поток идет из порта в область — ячейка порта несёт состояние порта (T, состав)
                    int pz = PortZone[k];
                    if (pz < 0 || pz >= ZoneSpecs.Count) continue;
                    var z = ZoneSpecs[pz];
                    double[] y = z.Comp.MassFractions();
                    double rk = MixtureProps.Density(y, Components.Atmosphere + z.P * 1000.0, z.T);
                    T[k] = (float)z.T;
                    Rho[k] = (float)rk;
                    Enth[k] = (float)EnthOf(y, rk, z.T);
                    for (int c = 0; c < nc; c++) { F[c][k] = (float)y[c]; S[c][k] = (float)(rk * y[c]); }
                    continue;
                }
                if (kB < 0) continue;   // поток уходит из области — нулевой градиент от Interior-соседа
                T[k] = T[kB];
                Rho[k] = Rho[kB];
                Enth[k] = Enth[kB];
                for (int c = 0; c < nc; c++) { F[c][k] = F[c][kB]; S[c][k] = S[c][kB]; }
            }
    }

    // ---------- Консервативный перенос компонентов и энтальпии ----------

    void TransportScalars(double dt, double invDx)
    {
        int nc = Components.Count;
        Array.Copy(Enth, Enth0, Enth.Length);
        for (int c = 0; c < nc; c++) Array.Copy(S[c], F0[c], S[c].Length); // F0 хранит S_old
        if (dSBuf is null)
        {
            dSBuf = new float[nc][];
            for (int c = 0; c < nc; c++) dSBuf[c] = new float[W * H];
            dHBuf = new float[W * H];
        }
        var dS = dSBuf;
        var dH = dHBuf!;
        // активные компоненты (присутствуют хотя бы в одной ячейке) — ускоряет перенос в 2–4 раза
        int[] activeC = new int[nc]; int na = 0;
        for (int c = 0; c < nc; c++)
        {
            bool present = false;
            var sc = S[c];
            for (int k = 0; k < W * H; k++) if (sc[k] > 1e-7f) { present = true; break; }
            if (present) { activeC[na++] = c; Array.Clear(dS[c]); }
            else Array.Clear(dS[c]);
        }
        Array.Clear(dH);
        double h = Dx, invh2 = invDx * invDx;

        // поток из A в B; kUp2 — вторая ячейка против потока (для TVD-ограничителя)
        void FaceFlux(int kA, int kB, int kUp2, double uFace, double rhoFace, double nuFace, double kFace)
        {
            double rA = 1.0 / Math.Max(1e-4, Ssum(kA));
            double rB = 1.0 / Math.Max(1e-4, Ssum(kB));
            double mf = rhoFace * uFace * h;                 // массовый поток [кг/(м·с)]
            double rUp2 = kUp2 >= 0 && Solid[kUp2] == 0 ? 1.0 / Math.Max(1e-4, Ssum(kUp2)) : -1;
            double dDiff = rhoFace * (nuFace / ScTurbulent); // коэффициент диффузии [кг/(м·с)]
            double[] yF = yFBuf;
            for (int a = 0; a < na; a++)
            {
                int c = activeC[a];
                double yA = F0[c][kA] * rA, yB = F0[c][kB] * rB;
                double yUp = uFace >= 0 ? yA : yB, yDn = uFace >= 0 ? yB : yA;
                double yUU = rUp2 > 0 ? F0[c][kUp2] * rUp2 : yUp;
                double denom = yDn - yUp;
                double r = Math.Abs(denom) > 1e-12 ? (yUp - yUU) / denom : 0;
                double phi = (r + Math.Abs(r)) / (1 + Math.Abs(r));   // Ван Лир
                double faceY = yUp + 0.5 * phi * denom;
                yF[c] = Math.Clamp(faceY, Math.Min(yUp, yDn), Math.Max(yUp, yDn));
            }
            double sumY = 0; for (int a = 0; a < na; a++) sumY += yF[activeC[a]];
            if (sumY > 1e-9) for (int a = 0; a < na; a++) yF[activeC[a]] /= sumY;
            for (int a = 0; a < na; a++)
            {
                int c = activeC[a];
                double flux = mf * yF[c] - dDiff * (F0[c][kB] * rB - F0[c][kA] * rA);
                dS[c][kA] -= (float)(dt * invh2 * flux);
                dS[c][kB] += (float)(dt * invh2 * flux);
            }
            double hA = Enth0[kA] * rA, hB = Enth0[kB] * rB;
            double fluxH = mf * (uFace >= 0 ? hA : hB) - kFace * (T[kB] - T[kA]);
            dH[kA] -= (float)(dt * invh2 * fluxH);
            dH[kB] += (float)(dt * invh2 * fluxH);
        }

        // обход ВСЕХ активных граней (включая порт–внутренняя), чтобы не терять поток через границу порта
        for (int j = 0; j < H; j++)
            for (int i = 0; i < W; i++)
            {
                int k = Ci(i, j);
                int kU = Ui(i + 1, j);
                if (UType[kU] != 0)
                {
                    int kb = Ci(i + 1, j);
                    if (Interior(k) || Interior(kb))
                    {
                        int kUp2 = U[kU] >= 0 ? (i > 0 ? Ci(i - 1, j) : -1) : (i + 2 < W ? Ci(i + 2, j) : -1);
                        double nuf = UNu[kU];
                        FaceFlux(k, kb, kUp2, U[kU], URho[kU], nuf, kFace(k, kb, nuf));
                    }
                }
                int kV = Vi(i, j + 1);
                if (VType[kV] != 0)
                {
                    int kb = Ci(i, j + 1);
                    if (Interior(k) || Interior(kb))
                    {
                        int kUp2 = V[kV] >= 0 ? (j > 0 ? Ci(i, j - 1) : -1) : (j + 2 < H ? Ci(i, j + 2) : -1);
                        double nuf = VNu[kV];
                        FaceFlux(k, kb, kUp2, V[kV], VRho[kV], nuf, kFace(k, kb, nuf));
                    }
                }
            }

        for (int k = 0; k < W * H; k++)
        {
            if (!Interior(k)) continue;
            double sum = 0;
            for (int c = 0; c < nc; c++) { S[c][k] = (float)Math.Max(0, S[c][k] + dS[c][k]); sum += S[c][k]; }
            Enth[k] = Enth0[k] + dH[k];
            if (sum < 1e-4)
            {
                // H13: состав и энергия сбрасываются вместе, иначе T считается по чужому составу
                double[] ya = Composition.DefaultAir().MassFractions();
                for (int c = 0; c < nc; c++) S[c][k] = (float)(ya[c] * 1.2);
                Enth[k] = (float)EnthOf(ya, 1.2, Tambient);
            }
        }
    }

    double Ssum(int k)
    {
        double s = 0; for (int c = 0; c < Components.Count; c++) s += F0[c][k]; return s;
    }

    /// <summary>Единая связь (состав, T) ↔ объёмная энтальпия [Дж/м3].
    /// Энтальпия от 0 °C с интегральным cp(T) по Thermo, а не cp при 20 °C.</summary>
    double EnthOf(double[] y, double rho, double tC) => rho * Thermo.Enthalpy(y, tC);
    /// <summary>Обратная связь: T по объёмной энтальпии, тёплый старт от текущей T ячейки.</summary>
    double TempOf(double[] y, double enth, double rho, double tGuess)
        { CntTemp++; return Thermo.Temperature(y, enth / Math.Max(0.05, rho), tGuess, 8); }

    double kFace(int kA, int kB, double nuFace)
    {
        double[] y = new double[Components.Count];
        double kMol, cp, rho;
        if (kB >= 0)
        {
            for (int c = 0; c < Components.Count; c++) y[c] = 0.5 * (F[c][kA] + F[c][kB]);
            kMol = MixtureProps.Conductivity(y);
            cp = Thermo.Cp(y, 0.5 * (T[kA] + T[kB]));
            rho = 0.5 * (Rho[kA] + Rho[kB]);
        }
        else
        {
            for (int c = 0; c < Components.Count; c++) y[c] = F[c][kA];
            kMol = MixtureProps.Conductivity(y);
            cp = Thermo.Cp(y, T[kA]);
            rho = Rho[kA];
        }
        return kMol + rho * cp * (nuFace / PrTurbulent);
    }

    /// <summary>Коэффициент теплоотдачи от среды к стенке [Вт/(м²·К)]: Dittus–Boelter (Re > 2300),
    /// иначе Nu = 3,66 (ламинарное течение в канале).</summary>
    double FilmH(int k)
    {
        for (int c = 0; c < Components.Count; c++) yBuf[c] = F[c][k];
        double mu = MixtureProps.Viscosity(yBuf, Components.Atmosphere + P[k], T[k]);
        double cp = Thermo.Cp(yBuf, T[k]);
        double kf = MixtureProps.Conductivity(yBuf);
        double dh = Math.Max(Dx, HydraulicD[k]);
        double u = Math.Sqrt((double)CU[k] * CU[k] + CV[k] * CV[k]);
        double re = Rho[k] * u * dh / Math.Max(1e-6, mu);
        double pr = Math.Clamp(mu * cp / Math.Max(1e-6, kf), 0.3, 2000);
        double nu = re > 2300 ? 0.023 * Math.Pow(re, 0.8) * Math.Pow(pr, 0.4) : 3.66;
        return Math.Max(0.5, nu * kf / dh);
    }

    /// <summary>Теплообмен через стенки. Наружная стенка — по параметрам линии (h, T; по умолчанию
    /// 0,1 Вт/(м²·К) и 20 °C, т.е. практически теплоизолирована). Внутренняя стенка (среда с обеих
    /// сторон) — своя температура не задаётся: конъюгация через 4 мм стали по локальным
    /// коэффициентам теплоотдачи с обеих сторон (температура стенки — из баланса тепловых потоков).</summary>
    void ApplyWallHeat(double dt)
    {
        double watts = 0;
        double rSteel = WallThick / WallK;
        if (filmBuf.Length != W * H) filmBuf = new double[W * H];
        for (int k = 0; k < W * H; k++) filmBuf[k] = Interior(k) ? FilmH(k) : 0;
        int[] di = { -1, 1, 0, 0 }, dj = { 0, 0, -1, 1 };
        const int MaxScan = 6;
        for (int j = 0; j < H; j++)
            for (int i = 0; i < W; i++)
            {
                int k = Ci(i, j);
                if (!Interior(k)) continue;
                double dq = 0;                                     // Вт/м³
                for (int d = 0; d < 4; d++)
                {
                    int ni = i + di[d], nj = j + dj[d];
                    if (ni < 0 || nj < 0 || ni >= W || nj >= H || Open(ni, nj)) continue;
                    int ti = ni, tj = nj, kv = -1, wallCells = 0;
                    while (true)
                    {
                        if (ti < 0 || tj < 0 || ti >= W || tj >= H) break;
                        if (Open(ti, tj)) { kv = Ci(ti, tj); break; }
                        if (++wallCells > MaxScan) break;
                        ti += di[d]; tj += dj[d];
                    }
                    if (kv >= 0)
                    {
                        // внутренняя стенка: конъюгация через сталь
                        double uEff = 1.0 / (1.0 / filmBuf[k] + rSteel + 1.0 / Math.Max(0.5, filmBuf[kv]));
                        double q = uEff * (T[k] - T[kv]);           // Вт/м²
                        dq -= q / Dx;
                        if (d == 1 || d == 3) watts += Math.Abs(q) * Dx;   // пара считается один раз
                    }
                    else
                    {
                        // наружная стенка: параметры линии (по умолчанию h = 0,1, T = 20 °C)
                        int wc = Ci(ni, nj);
                        double hExt = WallH[wc];
                        if (hExt <= 0) continue;
                        double q = hExt * (T[k] - WallT[wc]);
                        dq -= q / Dx;
                        watts += Math.Max(0, q) * Dx;
                    }
                }
                // H4: первый закон термодинамики. Обрезка нулём запрещала T<0 и впрыскивала
                // до 12 кДж/м3 за шаг; знак энергии определяется балансом, а не клампом.
                if (dq != 0) Enth[k] = (float)(Enth[k] + dt * dq);
            }
        WallHeatWatts = watts;
    }

    void TransportParticles(double dt)
    {
        // генерация частиц пропорционально массовому потоку мехпримесей через входные порты
        double mechRate = 0;
        double h = Dx;
        var activePorts = new List<(int Cell, double Weight)>();
        for (int j = 0; j < H; j++)
            for (int i = 0; i < W; i++)
            {
                int k = Ci(i, j);
                if (PortZone[k] < 0) continue;
                int target = -1;
                double inflow = 0;
                int ku = Ui(i + 1, j);
                if (i + 1 < W && UType[ku] != 0 && Interior(Ci(i + 1, j)) && U[ku] > 0)
                { inflow += URho[ku] * U[ku] * h; target = Ci(i + 1, j); }
                ku = Ui(i, j);
                if (i > 0 && UType[ku] != 0 && Interior(Ci(i - 1, j)) && U[ku] < 0)
                { inflow += -URho[ku] * U[ku] * h; target = Ci(i - 1, j); }
                int kv = Vi(i, j + 1);
                if (j + 1 < H && VType[kv] != 0 && Interior(Ci(i, j + 1)) && V[kv] > 0)
                { inflow += VRho[kv] * V[kv] * h; target = Ci(i, j + 1); }
                kv = Vi(i, j);
                if (j > 0 && VType[kv] != 0 && Interior(Ci(i, j - 1)) && V[kv] < 0)
                { inflow += -VRho[kv] * V[kv] * h; target = Ci(i, j - 1); }
                if (inflow <= 0 || target < 0) continue;
                double rate = inflow * F[Components.MechIndex][k];
                mechRate += rate;
                activePorts.Add((target, rate));
            }
        double expected = mechRate * dt / ParticleMassKg;
        int spawn = (int)expected;
        if (rnd.NextDouble() < expected - spawn) spawn++;
        if (Particles.Count + spawn > MaxParticles) spawn = Math.Max(0, MaxParticles - Particles.Count);
        double totalWeight = activePorts.Sum(p => p.Weight);
        for (int n = 0; n < spawn; n++)
        {
            double pick = rnd.NextDouble() * totalWeight, acc = 0;
            int pk = activePorts.Count > 0 ? activePorts[^1].Cell : -1;
            foreach (var (cell, w) in activePorts) { acc += w; if (pick <= acc) { pk = cell; break; } }
            if (pk < 0) break;
            int pi = pk % W, pj = pk / W;
            // спавн в первой внутренней ячейке со случайным смещением (не в порту — иначе частица сразу гибнет)
            Particles.Add(((float)(OriginX + (pi + 0.15 + 0.7 * rnd.NextDouble()) * Cell),
                           (float)(OriginY + (pj + 0.15 + 0.7 * rnd.NextDouble()) * Cell)));
        }

        var dead = new List<int>();
        for (int p = 0; p < Particles.Count; p++)
        {
            var (x, y) = Particles[p];
            float u = (float)SampleUPx(U, x, y), v = (float)SampleVPx(V, x, y);
            float nx = (float)(x + u * dt * (Cell / Dx)), ny = (float)(y + v * dt * (Cell / Dx));
            int ci = (int)((nx - OriginX) / Cell), cj = (int)((ny - OriginY) / Cell);
            if (ci < 0 || cj < 0 || ci >= W || cj >= H || Solid[Ci(ci, cj)] != 0 || PortZone[Ci(ci, cj)] >= 0)
                dead.Add(p);
            else Particles[p] = (nx, ny);
        }
        for (int i = dead.Count - 1; i >= 0; i--) Particles.RemoveAt(dead[i]);
    }

    // ---------- Производные/отчётные методы ----------

    public double CpMixAt(int k) { double[] y = new double[Components.Count]; for (int c = 0; c < y.Length; c++) y[c] = F[c][k]; return Thermo.Cp(y, T[k]); }

    /// <summary>Объёмный расход через ячейку [м³/с на 1 м глубины].</summary>
    public double FlowRateAt(int k)
    {
        int i = k % W, j = k / W;
        double u = 0.5 * ((UType[Ui(i, j)] != 0 ? U[Ui(i, j)] : 0) + (UType[Ui(i + 1, j)] != 0 ? U[Ui(i + 1, j)] : 0));
        double v = 0.5 * ((VType[Vi(i, j)] != 0 ? V[Vi(i, j)] : 0) + (VType[Vi(i, j + 1)] != 0 ? V[Vi(i, j + 1)] : 0));
        return Math.Sqrt(u * u + v * v) * Dx;   // м/с · м = м²/с (на 1 м глубины)
    }

    /// <summary>Массовый расход через ячейку [кг/(м·с) на 1 м глубины].</summary>
    public double MassFluxAt(int k) => FlowRateAt(k) * Rho[k];

    /// <summary>Суммарный объёмный расход через порты зоны [м³/с].</summary>
    public double ZoneFlow(ZoneSpec z)
    {
        double q = 0;
        foreach (int k in z.Cells)
        {
            int i = k % W, j = k / W;
            double u = 0.5 * ((UType[Ui(i, j)] != 0 ? U[Ui(i, j)] : 0) + (UType[Ui(i + 1, j)] != 0 ? U[Ui(i + 1, j)] : 0));
            double v = 0.5 * ((VType[Vi(i, j)] != 0 ? V[Vi(i, j)] : 0) + (VType[Vi(i, j + 1)] != 0 ? V[Vi(i, j + 1)] : 0));
            q += Math.Sqrt(u * u + v * v) * Dx;
        }
        return q;
    }

    /// <summary>Суммарный массовый расход через порты зоны [кг/с].</summary>
    public double ZoneMassFlow(ZoneSpec z) => ZoneFlow(z) * (z.Cells.Count > 0 ? Rho[z.Cells[0]] : 1);

    /// <summary>Знаковый массовый расход порта [кг/(с·м) на 1 м глубины]:
    /// &gt;0 — вещество втекает в область, &lt;0 — вытекает.</summary>
    public double ZoneSignedMassFlow(ZoneSpec z)
    {
        double m = 0, h = Dx;
        foreach (int k in z.Cells)
        {
            int i = k % W, j = k / W;
            // грань с внутренней ячейкой справа: U>0 — поток из порта внутрь
            if (i + 1 < W && Interior(Ci(i + 1, j)) && UType[Ui(i + 1, j)] != 0)
                m += URho[Ui(i + 1, j)] * U[Ui(i + 1, j)] * h;
            if (i > 0 && Interior(Ci(i - 1, j)) && UType[Ui(i, j)] != 0)
                m -= URho[Ui(i, j)] * U[Ui(i, j)] * h;
            if (j + 1 < H && Interior(Ci(i, j + 1)) && VType[Vi(i, j + 1)] != 0)
                m += VRho[Vi(i, j + 1)] * V[Vi(i, j + 1)] * h;
            if (j > 0 && Interior(Ci(i, j - 1)) && VType[Vi(i, j)] != 0)
                m -= VRho[Vi(i, j)] * V[Vi(i, j)] * h;
        }
        return m;
    }

    /// <summary>Среднее давление по открытым ячейкам зоны [кПа].</summary>
    public double ZoneMeanPressure(ZoneSpec z)
    {
        double s = 0; foreach (int k in z.Cells) s += P[k];
        return z.Cells.Count > 0 ? s / z.Cells.Count / 1000.0 : 0;
    }
}


