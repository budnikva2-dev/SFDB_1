using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;

namespace SFDB_1.Fluid;

/// <summary>
/// Постоянные проверки физических инвариантов решателя (аудит точности).
/// Запуск: SFDB_1.exe --audit [путь_отчёта]; код выхода 0 — все зелёные, 1 — есть красные.
/// Эталон каждой проверки — закон сохранения или аналитическая формула, а не подогнанный порог.
/// </summary>
public static class Audit
{
    public static int FailCount;
    static StringBuilder log = new();
    const BindingFlags NP = BindingFlags.NonPublic | BindingFlags.Instance;
    static readonly CultureInfo IC = CultureInfo.InvariantCulture;

    static FluidSolver New(int w, int h, params int[] openRows)
    {
        var s = new FluidSolver(1, 0, 0, w, h);          // 1 px = 1 см → Dx = 0.01 м
        s.Solid = new byte[w * h];
        for (int j = 0; j < h; j++)
            for (int i = 0; i < w; i++)
                s.Solid[j * w + i] = openRows.Contains(j) ? (byte)0 : (byte)1;
        s.Initialize();
        return s;
    }
    static int Ci(FluidSolver s, int i, int j) => j * s.W + i;
    static int Ui(FluidSolver s, int i, int j) => j * (s.W + 1) + i;
    static object? Fld(FluidSolver s, string n) => typeof(FluidSolver).GetField(n, NP)!.GetValue(s);
    static object? Call(FluidSolver s, string m, params object[] a)
        => typeof(FluidSolver).GetMethod(m, NP)!.Invoke(s, a);
    static double[] Y(FluidSolver s, int k)
    {
        var y = new double[Components.Count];
        for (int c = 0; c < Components.Count; c++) y[c] = s.F[c][k];
        return y;
    }
    static string N(double v) => v.ToString("G6", IC);
    static void Check(string id, string law, bool ok, string numbers)
    {
        if (!ok) FailCount++;
        log.AppendLine($"[{(ok ? "GREEN" : "RED  ")}] {id}");
        log.AppendLine($"        эталон: {law}");
        log.AppendLine($"        замер : {numbers}");
    }

    // T1 — закон сохранения массы при переменной плотности (ожидаемо ЗЕЛЁНАЯ, страж от регрессий)
    static void T1()
    {
        var s = New(2, 1, 0);
        var S = (float[][])Fld(s, "S")!;
        for (int c = 0; c < Components.Count; c++) { S[c][0] = 0f; S[c][1] = 0f; }
        S[0][0] = 0.7f; S[0][1] = 1.2f;
        Call(s, "DeriveFields");
        int f = Ui(s, 1, 0);
        s.U[f] = 1.0f; s.P[0] = 0f; s.P[1] = 0f;
        double scale = s.Rho[0] * 1.0 * s.Dx;
        Call(s, "Project", 1e-3);
        Check("T1 масса при переменной плотности",
            "после проекции netMass = 0 при любых rho соседних ячеек",
            s.MaxDivergence <= 1e-6 * scale,
            $"rho={N(s.Rho[0])}/{N(s.Rho[1])}, поток до={N(scale)}, MaxDivergence={N(s.MaxDivergence)}, итераций={s.PressureIterations}");
    }

    // T2 — проекция обязана работать и на медленных течениях (H1)
    static void T2()
    {
        var s = New(3, 1, 0);
        s.U[Ui(s, 1, 0)] = 0.001f; s.U[Ui(s, 2, 0)] = 0.001f;
        double scale = s.Rho[1] * 0.001 * s.Dx;
        s.DoProject = true;
        s.Step(1e-3);
        Check("T2 проекция на медленном течении u=1 мм/с",
            "массовый баланс обеспечивается: итераций >= 1 и остаток <= 0.1% потока грани",
            s.PressureIterations >= 1 && s.MaxDivergence <= 1e-3 * scale,
            $"поток грани={N(scale)}, MaxDivergence={N(s.MaxDivergence)}, итераций={s.PressureIterations}, доля небаланса={N(s.MaxDivergence / scale)}");
    }

    // T3 — ламинарный закон Дарси в щели высотой 1 ячейка: стенок две (H-трение)
    static void T3()
    {
        var s = New(6, 3, 1);
        for (int i = 1; i <= 5; i++) s.U[Ui(s, i, 1)] = 1.0f;
        s.DoProject = false;
        int k = Ci(s, 3, 1);
        double rho = s.Rho[k], dh = s.HydraulicD[k];
        double mu = MixtureProps.Viscosity(Y(s, k), Components.Atmosphere + s.P[k], s.T[k]);
        double u0 = 1.0, dt = 0.01;
        s.Step(dt);
        double u1 = s.U[Ui(s, 3, 1)];
        double kMeas = (u0 / u1 - 1.0) / dt;
        double k1 = 8.0 * mu / (rho * dh * s.Dx);
        double wallsEff = kMeas / k1;
        Check("T3 трение в щели высотой 1 ячейка",
            "ламинар: dragK = walls*8*mu/(rho*dh*Dx), физических стенок 2 ⇒ walls_eff = 2",
            Math.Abs(wallsEff - 2.0) <= 0.05,
            $"dh={N(dh)}, Re={N(u0 * rho * dh / mu)}, dragK замер={N(kMeas)}, на 1 стенку={N(k1)}, walls_eff={N(wallsEff)}, u: {N(u0)} -> {N(u1)}");
    }

    // T4 — поперечный сдвиг и аналогия Рейнольдса: nu_t>0 и Le -> Pr/Sc (H2+H3+H8)
    static void T4()
    {
        var s = New(8, 5, 1, 2, 3);
        double[] prof = { 0.2, 0.6, 1.0 };
        for (int j = 1; j <= 3; j++)
            for (int i = 1; i <= 7; i++) s.U[Ui(s, i, j)] = (float)prof[j - 1];
        s.DoProject = false;
        s.Step(1e-4);
        int k = Ci(s, 4, 2), f = Ui(s, 4, 2);
        double rho = s.Rho[k], cp = MixtureProps.Cp(Y(s, k));
        double mu = MixtureProps.Viscosity(Y(s, k), Components.Atmosphere + s.P[k], s.T[k]);
        double nuM = mu / rho;
        var UNu = (float[])Fld(s, "UNu")!;
        double nuFace = UNu[f], nuT = nuFace - nuM;
        double shearTrue = (prof[2] - prof[0]) / (2 * s.Dx);
        double dist = Math.Max(1, s.DistWall[k]) * s.Dx;
        double lm = Math.Min(0.41 * dist, 0.5 * s.HydraulicD[k]);
        double nuTshould = lm * lm * Math.Min(shearTrue, 500);
        double nuf = nuFace;
        double D = rho * nuf / FluidSolver.ScTurbulent;
        double kF = (double)Call(s, "kFace", k, Ci(s, 5, 2))!;
        double a = kF / (rho * cp);
        Check("T4 турбулентный перенос в развитом канале",
            "поперечный сдвиг du/dy != 0 ⇒ nu_t > 0; при nu_t >> nu_m Le = D/a -> Pr/Sc = 1",
            nuT > 1e-6 && Math.Abs(D / a - FluidSolver.PrTurbulent / FluidSolver.ScTurbulent) < 0.1,
            $"профиль U по строкам 0.2/0.6/1.0; сдвиг поперечный={N(shearTrue)} 1/с; lm={N(lm)}; nu_m={N(nuM)}; UNu={N(nuFace)}; nu_t={N(nuT)} (ожидается ≈{N(nuTshould)}); kFace={N(kF)}; D={N(D)}; a={N(a)}; Le={N(D / a)}");
    }

    // T5 — первый закон термодинамики: обрезка энтальпии не должна создавать энергию (H4)
    static void T5()
    {
        var s = New(3, 3, 1);
        int wall = Ci(s, 1, 0);
        s.WallH[wall] = 10.0; s.WallT[wall] = -20.0;
        s.RefreshMasks();
        int k = Ci(s, 1, 1);
        double rho = s.Rho[k], cp = MixtureProps.Cp(Y(s, k));
        var Enth = (float[])Fld(s, "Enth")!;
        double e0 = rho * cp * (-10.0);
        Enth[k] = (float)e0; s.T[k] = -10f;
        double dt = 1e-3;
        Call(s, "ApplyWallHeat", dt);
        double e1 = Enth[k];
        double dq = -10.0 * (-10.0 - (-20.0)) / s.Dx;
        double expect = e0 + dt * dq;
        Check("T5 энергия при отрицательной температуре",
            "первый закон: ΔEnth = dt*dq; охлаждение не может превращаться в нагрев",
            Math.Abs(e1 - expect) <= 1e-3 * Math.Abs(e0),
            $"T=-10 C, стенка -20 C, h=10 Вт/(м2·К); dq={N(dq)} Вт/м3; Enth: {N(e0)} -> {N(e1)}; должно быть {N(expect)}; создано энергии {N(e1 - expect)} Дж/м3");
    }

    // T6 — честность физического времени при фактических параметрах вызова из UI (H7)
    static void T6()
    {
        var s = New(8, 3, 1);
        for (int i = 1; i <= 7; i++) s.U[Ui(s, i, 1)] = 30f;
        s.DoProject = false;
        double dt = 0.004 * 3.1623, t0 = s.SimTime;
        s.StepAdaptive(dt, 24);
        double adv = s.SimTime - t0;
        Check("T6 честность физического времени",
            "пройти запрошенный интервал целиком либо явно доложить дефицит вызывающему",
            Math.Abs(adv - dt) <= 1e-6,
            $"запрошено {N(dt)} с (DT=0.004 × timeScale 3.16, maxSubsteps=24); пройдено {N(adv)} с; потеряно {N(100 * (1 - adv / dt))}%; MaxSpeed={N(s.MaxSpeed)} м/с");
    }

    public static string RunAll()
    {
        FailCount = 0; log = new StringBuilder();
        log.AppendLine("SFDB_1 · АУДИТ ТОЧНОСТИ · круг 2 · базовые замеры ДО правок ядра");
        log.AppendLine("Эталоны — законы сохранения и аналитические формулы; пороги не подгонялись.");
        var tests = new (string Name, Action Run)[]
            { ("T1", T1), ("T2", T2), ("T3", T3), ("T4", T4), ("T5", T5), ("T6", T6) };
        foreach (var t in tests)
        {
            try { t.Run(); }
            catch (Exception ex)
            {
                FailCount++;
                log.AppendLine($"[ERROR] {t.Name}: {ex.GetType().Name}: {ex.Message}");
                log.AppendLine("        " + ex.StackTrace);
            }
        }
        log.AppendLine($"ИТОГ: красных {FailCount} из {tests.Length}");
        return log.ToString();
    }
}
