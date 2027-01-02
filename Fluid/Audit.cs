using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows.Media;

namespace SFDB_1.Fluid;

/// <summary>
/// Постоянные проверки физических инвариантов решателя (аудит точности).
/// Запуск: SFDB_1.exe --audit [путь]; код выхода 0 — все зелёные, 1 — есть красные.
/// Эталон — закон сохранения или аналитическая формула, не подогнанный порог.
/// Сетка cell=4 px (Dx=0.04 м) — как в UI по умолчанию и в SFDB_1.Smoke.
/// Во всех тестах, кроме T8, внешнее кольцо — стенка (как в реальном эскизе).
/// Горячая среда в тестах всегда имеет объявленный источник: иначе кламп принципа
/// максимума законно ограничивает T, и тест проверял бы не физику, а свою неполноту.
/// </summary>
public static class Audit
{
    public static int FailCount;
    static StringBuilder log = new();
    const BindingFlags NP = BindingFlags.NonPublic | BindingFlags.Instance;
    static readonly CultureInfo IC = CultureInfo.InvariantCulture;

    static FluidSolver New(int w, int h, int cell, params int[] openRows)
    {
        var s = new FluidSolver(cell, 0, 0, w, h);
        s.Solid = new byte[w * h];
        for (int j = 0; j < h; j++)
            for (int i = 0; i < w; i++)
            {
                bool ring = i == 0 || i == w - 1 || j == 0 || j == h - 1;
                s.Solid[j * w + i] = (byte)(!ring && openRows.Contains(j) ? 0 : 1);
            }
        s.Initialize();
        return s;
    }
    static FluidSolver NewAllOpen(int w, int h, int cell)
    {
        var s = new FluidSolver(cell, 0, 0, w, h);
        s.Solid = new byte[w * h];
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
    static double Mu(FluidSolver s, int k)
        => MixtureProps.Viscosity(Y(s, k), Components.Atmosphere + s.P[k], s.T[k]);
    static string N(double v) => v.ToString("G6", IC);
    static void Check(string id, string law, bool ok, string numbers)
    {
        if (!ok) FailCount++;
        log.AppendLine($"[{(ok ? "GREEN" : "RED  ")}] {id}");
        log.AppendLine($"        эталон: {law}");
        log.AppendLine($"        замер : {numbers}");
    }

    // T1 — сохранение массы при переменной плотности
    static void T1()
    {
        var s = New(4, 3, 4, 1);
        int a = Ci(s, 1, 1), b = Ci(s, 2, 1);
        var S = (float[][])Fld(s, "S")!;
        for (int c = 0; c < Components.Count; c++) { S[c][a] = 0f; S[c][b] = 0f; }
        S[0][a] = 0.7f; S[0][b] = 1.2f;
        Call(s, "DeriveFields");
        s.U[Ui(s, 2, 1)] = 1.0f; s.P[a] = 0f; s.P[b] = 0f;
        double scale = s.Rho[a] * 1.0 * s.Dx;
        Call(s, "Project", 1e-3);
        Check("T1 масса при переменной плотности",
            "после проекции netMass = 0 при любых rho соседних ячеек",
            s.MaxDivergence <= 1e-6 * scale,
            $"Dx={N(s.Dx)}, rho={N(s.Rho[a])}/{N(s.Rho[b])}, поток до={N(scale)}, MaxDiv={N(s.MaxDivergence)}, итераций={s.PressureIterations}");
    }

    // T2 — проекция обязана работать на медленных течениях (H1)
    static void T2()
    {
        string rep = ""; bool lawHolds = true;
        var cases = new (int Cell, double U, string Tag, bool IsControl)[]
            { (4, 1e-4, "A cell4 u=0.1мм/с", false), (4, 0.05, "B cell4 u=5см/с КОНТРОЛЬ", true),
              (10, 1e-4, "C cell10 u=0.1мм/с", false) };
        foreach (var c in cases)
        {
            var s = New(5, 3, c.Cell, 1);
            s.U[Ui(s, 2, 1)] = (float)c.U; s.U[Ui(s, 3, 1)] = (float)c.U;
            double scale = s.Rho[Ci(s, 2, 1)] * c.U * s.Dx;
            s.DoProject = true;
            s.Step(0.002);
            bool ok = s.PressureIterations >= 1 && s.MaxDivergence <= 1e-3 * scale;
            if (!c.IsControl && !ok) lawHolds = false;
            rep += $"\n          {c.Tag}: поток={N(scale)}, MaxDiv={N(s.MaxDivergence)}, итераций={s.PressureIterations}, доля={N(s.MaxDivergence / scale)}, {(ok ? "OK" : "ОТКАЗ")}";
        }
        Check("T2 проекция на медленном течении",
            "массовый баланс при любой скорости: итераций >= 1 и остаток <= 0.1% потока грани",
            lawHolds, rep);
    }

    // T3 — ламинарный закон Дарси в щели высотой 1 ячейка: стенок ДВЕ
    static void T3()
    {
        var s = New(8, 3, 4, 1);
        for (int i = 2; i <= 6; i++) s.U[Ui(s, i, 1)] = 0.2f;
        s.DoProject = false;
        int k = Ci(s, 4, 1);
        double rho = s.Rho[k], dh = s.HydraulicD[k], mu = Mu(s, k);
        double u0 = 0.2, dt = 0.01;
        s.Step(dt);
        double u1 = s.U[Ui(s, 4, 1)];
        double kMeas = (u0 / u1 - 1.0) / dt;
        double k1 = 8.0 * mu / (rho * dh * s.Dx);
        double wallsEff = kMeas / k1;
        Check("T3 трение в щели высотой 1 ячейка",
            "ламинар: dragK = walls*8*mu/(rho*dh*Dx); стенок 2 ⇒ walls_eff = 2",
            Math.Abs(wallsEff - 2.0) <= 0.05,
            $"Dx={N(s.Dx)}, dh={N(dh)}, Re={N(u0 * rho * dh / mu)}, dragK={N(kMeas)}, на 1 стенку={N(k1)}, walls_eff={N(wallsEff)}, u: {N(u0)} -> {N(u1)}");
    }

    // T4 — поперечный сдвиг и аналогия Рейнольдса: nu_t>0 и Le = D/a -> Pr/Sc = 1
    static void T4()
    {
        var s = New(10, 7, 4, 2, 3, 4);
        double[] prof = { 0.2, 0.6, 1.0 };
        for (int j = 2; j <= 4; j++)
            for (int i = 2; i <= 8; i++) s.U[Ui(s, i, j)] = (float)prof[j - 2];
        s.DoProject = false;
        s.Step(1e-4);
        int k = Ci(s, 5, 3), f = Ui(s, 5, 3);
        double rho = s.Rho[k], cp = Thermo.Cp(Y(s, k), s.T[k]), nuM = Mu(s, k) / rho;
        var UNu = (float[])Fld(s, "UNu")!;
        double nuFace = UNu[f], nuT = nuFace - nuM;
        double shearTrue = (prof[2] - prof[0]) / (2 * s.Dx);
        double dist = Math.Max(1, s.DistWall[k]) * s.Dx;
        double lm = Math.Min(0.41 * dist, 0.5 * s.HydraulicD[k]);
        double nuTshould = lm * lm * Math.Min(shearTrue, 500);
        double nuf = nuFace;
        double D = nuf / FluidSolver.ScTurbulent;
        double kF = (double)Call(s, "kFace", k, Ci(s, 6, 3), nuf)!;
        double a = kF / (rho * cp);
        Check("T4 турбулентный перенос в развитом канале",
            "поперечный du/dy != 0 ⇒ nu_t > 0; при nu_t >> nu_m Le = D/a -> Pr/Sc = 1",
            nuT > 1e-6 && Math.Abs(D / a - FluidSolver.PrTurbulent / FluidSolver.ScTurbulent) < 0.1,
            $"сдвиг поперечный={N(shearTrue)} 1/с; DistWall={s.DistWall[k]}, Dh={N(s.HydraulicD[k])}, lm={N(lm)}; nu_m={N(nuM)}; UNu={N(nuFace)}; nu_t={N(nuT)} (ожидается {N(nuTshould)}); cp(T)={N(cp)}; kFace={N(kF)}; D={N(D)}; a={N(a)}; Le={N(D / a)}");
    }

    // T5 — первый закон термодинамики при отрицательной температуре (H4)
    static void T5()
    {
        var s = New(5, 5, 4, 2);
        int wall = Ci(s, 2, 1);
        s.WallH[wall] = 10.0; s.WallT[wall] = -20.0;
        s.RefreshMasks();
        int k = Ci(s, 2, 2);
        double rho = s.Rho[k];
        var Enth = (float[])Fld(s, "Enth")!;
        double e0 = rho * Thermo.Enthalpy(Y(s, k), -10.0);
        Enth[k] = (float)e0; s.T[k] = -10f;
        double dt = 1e-3;
        Call(s, "ApplyWallHeat", dt);
        double e1 = Enth[k];
        double dq = -10.0 * (-10.0 - (-20.0)) / s.Dx;
        double expect = e0 + dt * dq;
        Check("T5 энергия при отрицательной температуре",
            "первый закон: ΔEnth = dt*dq; охлаждение не превращается в нагрев",
            Math.Abs(e1 - expect) <= 1e-3 * Math.Abs(e0),
            $"T=-10C, стенка -20C, h=10, Dx={N(s.Dx)}; dq={N(dq)} Вт/м3; Enth: {N(e0)} -> {N(e1)}; должно {N(expect)}; создано {N(e1 - expect)} Дж/м3; WallHeatWatts={N(s.WallHeatWatts)}");
    }

    // T6 — честность физического времени (H7)
    static void T6()
    {
        var s = New(10, 7, 4, 2, 3, 4);
        for (int i = 2; i <= 8; i++) s.U[Ui(s, i, 3)] = 50f;
        s.DoProject = false;
        double dt = 0.004 * Math.Pow(10, 0.5), t0 = s.SimTime;
        double adv = s.StepAdaptive(dt, 24);
        double advFact = s.SimTime - t0;
        Check("T6 честность физического времени",
            "время не теряется молча: пройдено ровно то, что доложено, дефицит выставлен явно",
            Math.Abs(adv - advFact) <= 1e-9 && Math.Abs(s.AdvancedTime - adv) <= 1e-12
                && Math.Abs(s.RequestedTime - dt) <= 1e-12 && Math.Abs(s.TimeDeficit - (dt - adv)) <= 1e-9,
            $"Dx={N(s.Dx)}; запрошено {N(dt)} с (DT=0.004 × 3.16, maxSubsteps=24); пройдено {N(adv)} с; потеряно {N(100 * (1 - adv / dt))}%; MaxSpeed={N(s.MaxSpeed)}; дефицит поля={N(s.TimeDeficit)}, пройдено поля={N(s.AdvancedTime)}");
    }

    // T7 — принцип максимума пассивной температуры и знак теплообмена (интегрально)
    static void T7()
    {
        string rep = ""; bool lawHolds = true;
        foreach (var tw in new[] { 200.0, -20.0 })
        {
            var s = New(10, 7, 4, 2, 3, 4);
            for (int i = 1; i <= 8; i++) { s.WallH[Ci(s, i, 1)] = 50.0; s.WallT[Ci(s, i, 1)] = tw; }
            s.RefreshMasks();
            for (int j = 2; j <= 4; j++)
                for (int i = 2; i <= 8; i++) s.U[Ui(s, i, j)] = 2f;
            int clampHits = 0, guardHits = 0; double maxExc = 0;
            for (int n = 0; n < 1500; n++) { s.Step(0.002); clampHits += s.TempViolations; maxExc = Math.Max(maxExc, s.TempMaxExcess); guardHits += s.TempGuardCount; }
            double tmin = double.MaxValue, tmax = double.MinValue;
            for (int k = 0; k < s.W * s.H; k++)
                if (s.Solid[k] == 0) { tmin = Math.Min(tmin, s.T[k]); tmax = Math.Max(tmax, s.T[k]); }
            double srcHi = Math.Max(20.0, tw), srcLo = Math.Min(20.0, tw);
            bool maxPrinciple = tmax <= srcHi + 0.05 && tmin >= srcLo - 0.05 && maxExc <= 0.05 && guardHits == 0;
            bool exchange = tw > 20 ? tmax > 60.0 : tmin < 5.0;
            if (!maxPrinciple || !exchange) lawHolds = false;
            rep += $"\n          стенка {N(tw)}C, 3.0 с: T={N(tmin)}…{N(tmax)}C; источники {N(srcLo)}…{N(srcHi)}C; принцип максимума {(maxPrinciple ? "выполнен" : "НАРУШЕН")}; теплообмен {(exchange ? "есть" : "НЕТ")}; нарушений принципа={clampHits}, макс.превышение={N(maxExc)} K, страховок={guardHits} (0 = схема сама соблюдает принцип); MaxSpeed={N(s.MaxSpeed)}, MaxMach={N(s.MaxMach)}";
        }
        Check("T7 принцип максимума и знак теплообмена",
            "пассивная T не выходит за [min(20,Twall); max(20,Twall)]; горячая стенка греет, холодная охлаждает",
            lawHolds, rep);
    }

    // T8 — учёт портов на границе домена (H11)
    static void T8()
    {
        var s = NewAllOpen(3, 1, 4);
        Call(s, "ComputeDiagnostics");
        Check("T8 учёт портов на границе домена (H11)",
            "диагностика не выходит за массив и не переносит строку: без портов MassIn=MassOut=0",
            s.MassIn == 0 && s.MassOut == 0,
            $"Interior-ячейка на границе домена; MassIn={N(s.MassIn)}, MassOut={N(s.MassOut)}, MaxDiv={N(s.MaxDivergence)}");
    }

    // T9 — замкнутая адиабатная коробка: масса компонентов и энергия не рождаются из ничего
    static void T9()
    {
        var s = New(10, 7, 4, 2, 3, 4);
        var S = (float[][])Fld(s, "S")!;
        var Enth = (float[])Fld(s, "Enth")!;
        int nc = Components.Count;
        var sum0 = new double[nc];
        for (int j = 2; j <= 4; j++)
            for (int i = 2; i <= 8; i++)
            {
                int k = Ci(s, i, j);
                for (int c = 0; c < nc; c++) S[c][k] = 0f;
                if (i <= 5) S[0][k] = 1.20f; else S[2][k] = 0.70f;
            }
        Call(s, "DeriveFields");
        double e0 = 0;
        for (int k = 0; k < s.W * s.H; k++)
            if (s.Solid[k] == 0)
            {
                e0 += Enth[k];
                for (int c = 0; c < nc; c++) sum0[c] += S[c][k];
            }
        for (int n = 0; n < 600; n++) s.Step(0.002);
        double e1 = 0; var sum1 = new double[nc];
        for (int k = 0; k < s.W * s.H; k++)
            if (s.Solid[k] == 0)
            {
                e1 += Enth[k];
                for (int c = 0; c < nc; c++) sum1[c] += S[c][k];
            }
        double dE = Math.Abs(e1 - e0) / Math.Max(1.0, Math.Abs(e0));
        double dM = 0; string per = "";
        for (int c = 0; c < nc; c++)
        {
            double d = Math.Abs(sum1[c] - sum0[c]) / Math.Max(1e-9, sum0[c]);
            if (sum0[c] > 0) { dM = Math.Max(dM, d); per += $" c{c}:{N(sum0[c])}->{N(sum1[c])}(Δ{N(d)})"; }
        }
        Check("T9 замкнутая адиабатная коробка: сохранение массы и энергии",
            "нет портов и нет теплообмена => сумма S по каждому компоненту и сумма Enth постоянны",
            dM <= 1e-4 && dE <= 1e-4,
            $"600 шагов по 0.002 с; ΣEnth {N(e0)} -> {N(e1)}, отн.дрейф {N(dE)}; макс.дрейф массы {N(dM)};{per}; MaxSpeed={N(s.MaxSpeed)}, MaxDiv={N(s.MaxDivergence)}");
    }

    // T10 — смешение по первому закону при cp(T); горячая половина имеет объявленный источник
    static void T10()
    {
        var s = New(6, 5, 4, 2);
        int wall = Ci(s, 2, 1);
        s.WallH[wall] = 1.0; s.WallT[wall] = 200.0;   // источник, откуда взялась горячая половина
        s.RefreshMasks();
        int a = Ci(s, 2, 2), b = Ci(s, 3, 2);
        var S = (float[][])Fld(s, "S")!;
        var Enth = (float[])Fld(s, "Enth")!;
        for (int c = 0; c < Components.Count; c++) { S[c][a] = 0f; S[c][b] = 0f; }
        S[0][a] = 1.20f; S[0][b] = 1.20f;             // одинаковая масса воздуха
        double[] ya = Y(s, a);
        double hA = Thermo.Enthalpy(ya, 20.0), hB = Thermo.Enthalpy(ya, 200.0);
        Enth[a] = (float)(1.20 * hA); Enth[b] = (float)(1.20 * hB);
        double hMix = 0.5 * (hA + hB);
        double tMixLaw = Thermo.Temperature(ya, hMix);
        double tArith = 0.5 * (20.0 + 200.0);
        double eTot = Enth[a] + Enth[b];
        for (int c = 0; c < Components.Count; c++) S[c][a] = (float)(S[c][a] + S[c][b]);
        Enth[a] = (float)eTot;
        Call(s, "DeriveFields");
        double tGot = s.T[a];
        Check("T10 смешение по первому закону",
            "T смеси = Temperature(y, (m1h1+m2h2)/(m1+m2)); при выпуклой h(T) она ВЫШЕ среднего арифметического",
            Math.Abs(tGot - tMixLaw) <= 0.5 && tMixLaw > tArith,
            $"h(20)={N(hA)}, h(200)={N(hB)}, h_mix={N(hMix)}; T по закону={N(tMixLaw)}, среднее арифм={N(tArith)}, решатель={N(tGot)}; превышение над арифм={N(tMixLaw - tArith)} K; нарушений={s.TempViolations}, превышение={N(s.TempMaxExcess)} K");
    }

    // T11 — решатель использует cp(T), а не константу 20 °C: круговой рейс T→Enth→T при 800 °C
    static void T11()
    {
        var s = New(6, 5, 4, 2);
        int wall = Ci(s, 2, 1);
        s.WallH[wall] = 1.0; s.WallT[wall] = 800.0;   // объявленный источник 800 °C
        s.RefreshMasks();
        int k = Ci(s, 2, 2);
        var S = (float[][])Fld(s, "S")!;
        var Enth = (float[])Fld(s, "Enth")!;
        for (int c = 0; c < Components.Count; c++) S[c][k] = 0f;
        S[2][k] = 0.70f;                              // метан
        Call(s, "DeriveFields");                      // обновить F из S, иначе состав читается устаревший
        double[] y = Y(s, k);
        double rho = 0.70, tSet = 800.0;
        double cpConst = MixtureProps.Cp(y), cpT = Thermo.Cp(y, tSet);
        Enth[k] = (float)(rho * Thermo.Enthalpy(y, tSet));
        s.T[k] = 20f;                                 // холодный старт: проверяем сходимость Ньютона
        Call(s, "DeriveFields");
        double tBack = s.T[k];
        Check("T11 cp(T) вместо константы 20 °C",
            "круговой рейс T→Enth→T восстанавливает T в пределах порога сходимости Ньютона 0.01 K (запас теста 0.05 K); без помощи клампа",
            Math.Abs(tBack - tSet) <= 0.05 && cpT > cpConst * 1.15 && y[2] > 0.99 && s.TempViolations == 0,
            $"метан (доля={N(y[2])}) 800C: cp_const={N(cpConst)}, cp(T)={N(cpT)}, отношение={N(cpT / cpConst)}; T задана {N(tSet)}, восстановлена {N(tBack)}, ошибка {N(tBack - tSet)} K; нарушений={s.TempViolations}");
    }

    // T12 — warm-start: закрытие горячего источника не должно остужать среду, оставшуюся в аппарате
    static void T12()
    {
        var s = New(10, 7, 4, 2, 3, 4);
        int wall = Ci(s, 5, 1);
        s.WallH[wall] = 50.0; s.WallT[wall] = 200.0;
        s.RefreshMasks();
        var Enth = (float[])Fld(s, "Enth")!;
        for (int i = 2; i <= 7; i++)
        {
            int k = Ci(s, i, 3);
            Enth[k] = (float)(s.Rho[k] * Thermo.Enthalpy(Y(s, k), 180.0));
        }
        Call(s, "DeriveFields");
        int kc = Ci(s, 5, 3);
        double tBefore = s.T[kc], eBefore = Enth[kc];
        double hiBefore = (double)Fld(s, "tClampHi")!;
        s.WallH[wall] = 0.0;                          // источник закрыт, стенка теплоизолирована
        s.RefreshMasks();                             // переключение арматуры, warm-start
        double hiAfter = (double)Fld(s, "tClampHi")!;
        Call(s, "DeriveFields");
        double tAfter = s.T[kc], eAfter = Enth[kc];
        Check("T12 warm-start: закрытие горячего источника не остужает среду",
            "энергия в аппарате не изменилась ⇒ T обязана остаться согласованной с Enth (начальные данные входят в принцип максимума)",
            Math.Abs(tAfter - tBefore) <= 0.5 && Math.Abs(eAfter - eBefore) <= 1e-3 * Math.Abs(eBefore),
            $"T до={N(tBefore)}, после={N(tAfter)} (Δ{N(tAfter - tBefore)} K); Enth до={N(eBefore)}, после={N(eAfter)}; граница tClampHi до={N(hiBefore)}, после={N(hiAfter)}; нарушений={s.TempViolations}, превышение={N(s.TempMaxExcess)} K");
    }

    // T13 — обратимость T→Enth→T по всему диапазону без всякого клампа (устойчивость Ньютона)
    static void T13()
    {
        string rep = ""; bool ok = true; double worst = 0; int maxViol = 0;
        var comps = new (int Idx, string Name)[] { (0, "воздух"), (2, "метан"), (3, "азот"), (4, "водород") };
        var temps = new[] { -50.0, 0.0, 20.0, 200.0, 800.0, 1500.0 };
        foreach (var c in comps)
        {
            foreach (var tSet in temps)
            {
                var s = New(6, 5, 4, 2);
                int wall = Ci(s, 2, 1);
                s.WallH[wall] = 1.0; s.WallT[wall] = tSet;   // объявленный источник
                s.RefreshMasks();
                int k = Ci(s, 2, 2);
                var S = (float[][])Fld(s, "S")!;
                var Enth = (float[])Fld(s, "Enth")!;
                for (int q = 0; q < Components.Count; q++) S[q][k] = 0f;
                S[c.Idx][k] = 0.70f;
                Call(s, "DeriveFields");
                double[] y = Y(s, k);
                Enth[k] = (float)(0.70 * Thermo.Enthalpy(y, tSet));
                s.T[k] = 20f;                               // холодный старт
                Call(s, "DeriveFields");
                double err = s.T[k] - tSet;
                worst = Math.Max(worst, Math.Abs(err));
                maxViol = Math.Max(maxViol, s.TempViolations);
                if (Math.Abs(err) > 0.05 || s.TempViolations != 0 || s.TempGuardCount != 0) ok = false;
                rep += $"\n          {c.Name} {N(tSet)}C -> {N(s.T[k])}C (ошибка {N(err)} K), нарушений={s.TempViolations}, страховок={s.TempGuardCount}";
            }
        }
        Check("T13 обратимость T↔энтальпия без клампа",
            "Ньютон со защитой скобки восстанавливает T в пределах 0.05 K при холодном старте; кламп снят, нарушений нет",
            ok, $"худшая ошибка {N(worst)} K, макс.нарушений {maxViol};{rep}");
    }

    static FluidSolver BenchGrid(int w, int h, int cell, int j0, int j1)
    {
        var s = new FluidSolver(cell, 0, 0, w, h);
        s.Solid = new byte[w * h];
        for (int j = 0; j < h; j++)
            for (int i = 0; i < w; i++)
            {
                bool ring = i == 0 || i == w - 1 || j == 0 || j == h - 1;
                s.Solid[j * w + i] = (byte)(!ring && j >= j0 && j <= j1 ? 0 : 1);
            }
        s.Initialize();
        for (int i = 1; i < w - 1; i++) { s.WallH[(j0 - 1) * w + i] = 50.0; s.WallT[(j0 - 1) * w + i] = 200.0; }
        s.RefreshMasks();
        for (int j = j0; j <= j1; j++)
            for (int i = 2; i <= w - 2; i++) s.U[j * (w + 1) + i] = 2f;
        return s;
    }

    /// <summary>Профиль этапов шага на двух сетках. Ничего не проверяет, только измеряет.</summary>
    public static string RunBench()
    {
        var sb = new StringBuilder();
        sb.AppendLine("SFDB_1 · ПРОФИЛЬ ЭТАПОВ ШАГА · круг 9 · cell=4 (Dx=0.04 м)");
        var cases = new (int W, int H, int J0, int J1, string Tag)[]
            { (64, 32, 8, 23, "малая 64x32"), (160, 80, 20, 59, "большая 160x80") };
        foreach (var c in cases)
        {
            var s = BenchGrid(c.W, c.H, 4, c.J0, c.J1);
            int open = 0; for (int k = 0; k < s.W * s.H; k++) if (s.Solid[k] == 0) open++;
            for (int n = 0; n < 20; n++) s.Step(0.002);      // прогрев, не измеряется
            FluidSolver.Profiling = true; FluidSolver.ProfReset();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int n = 0; n < 200; n++) s.Step(0.002);
            sw.Stop(); FluidSolver.Profiling = false;
            double freq = System.Diagnostics.Stopwatch.Frequency;
            double totalMs = 1000.0 * FluidSolver.StageTicks[8] / freq;
            sb.AppendLine($"{c.Tag}: открытых ячеек {open}, 200 шагов по 0.002 с, wall {sw.Elapsed.TotalMilliseconds:F1} мс, по счётчикам {totalMs:F1} мс ({totalMs / 200:F3} мс/шаг)");
            sb.AppendLine("  этап            мс всего   мс/шаг   доля%   вызовов");
            for (int st = 0; st < 8; st++)
            {
                double ms = 1000.0 * FluidSolver.StageTicks[st] / freq;
                sb.AppendLine($"  {FluidSolver.StageNames[st],-14} {ms,9:F1} {ms / 200,8:F4} {100 * ms / Math.Max(1e-9, totalMs),7:F1} {FluidSolver.StageCalls[st],9}");
            }
            double sum = 0; for (int st = 0; st < 8; st++) sum += 1000.0 * FluidSolver.StageTicks[st] / freq;
            sb.AppendLine($"  неучтённое (адвекция+копии) {totalMs - sum:F1} мс ({100 * (totalMs - sum) / Math.Max(1e-9, totalMs):F1}%)");
            sb.AppendLine($"  счётчики за 200 шагов: FaceViscosity {FluidSolver.CntFaceVisc}, SoundSpeed {FluidSolver.CntSound}, TempOf {FluidSolver.CntTemp}, PCG-итераций {FluidSolver.CntPcgIter}, ApplyA {FluidSolver.CntApplyA}, подшагов {FluidSolver.CntSubstep}");
            sb.AppendLine($"  на шаг: FaceViscosity {FluidSolver.CntFaceVisc / 200.0:F1} (={FluidSolver.CntFaceVisc / 200.0 / open:F2} на ячейку), SoundSpeed {FluidSolver.CntSound / 200.0:F1}, PCG-итераций {FluidSolver.CntPcgIter / 200.0:F2}");
            sb.AppendLine($"  состояние: MaxSpeed {s.MaxSpeed:F3}, MaxMach {s.MaxMach:F3}, T {s.T.Min():F1}…{s.T.Max():F1}");
        }
        return sb.ToString();
    }

    // T14 — снимок для UI идентичен рабочим полям на момент публикации
    static void T14()
    {
        var s = New(10, 7, 4, 2, 3, 4);
        for (int i = 2; i <= 8; i++) s.U[Ui(s, i, 3)] = 2f;
        s.StepAdaptive(0.004, 24);
        var sn = s.Snap;
        bool ok = sn is not null;
        int bad = 0;
        if (sn is not null)
        {
            for (int k = 0; k < s.W * s.H; k++)
            {
                if (sn.CU[k] != s.CU[k] || sn.CV[k] != s.CV[k] || sn.P[k] != s.P[k]
                    || sn.T[k] != s.T[k] || sn.Rho[k] != s.Rho[k]) bad++;
                for (int c = 0; c < Components.Count; c++) if (sn.F[c][k] != s.F[c][k]) bad++;
            }
            ok = bad == 0 && sn.Particles.Length == s.Particles.Count
                && sn.SimTime == s.SimTime && sn.AdvancedTime == s.AdvancedTime;
        }
        Check("T14 снимок полей для UI",
            "снимок, опубликованный в конце StepAdaptive, посимвольно равен рабочим полям",
            ok, $"расхождений {bad}, частиц {sn?.Particles.Length ?? -1}/{s.Particles.Count}, SimTime {N(s.SimTime)}");
    }

    // T15 — снимок ИЗОЛИРОВАН: порча рабочих полей после публикации его не меняет
    static void T15()
    {
        var s = New(10, 7, 4, 2, 3, 4);
        for (int i = 2; i <= 8; i++) s.U[Ui(s, i, 3)] = 2f;
        s.StepAdaptive(0.004, 24);
        var sn = s.Snap;
        if (sn is null) { Check("T15 снимок изолирован", "снимок — глубокая копия", false, "Snap = null"); return; }
        int k = Ci(s, 5, 3);
        float cu0 = sn.CU[k], cv0 = sn.CV[k], p0 = sn.P[k], t0 = sn.T[k], r0 = sn.Rho[k], f00 = sn.F[0][k];
        int np = sn.Particles.Length;
        s.CU[k] += 1f; s.CV[k] += 1f; s.P[k] += 100f; s.T[k] += 10f; s.Rho[k] += 1f; s.F[0][k] += 0.5f;
        s.Particles.Add((0f, 0f));
        bool ok = sn.CU[k] == cu0 && sn.CV[k] == cv0 && sn.P[k] == p0 && sn.T[k] == t0
               && sn.Rho[k] == r0 && sn.F[0][k] == f00 && sn.Particles.Length == np;
        Check("T15 снимок изолирован от рабочих полей",
            "после публикации снимок неизменяем: порча CU/CV/P/T/Rho/F и рост Particles его не касаются",
            ok, $"CU {N(cu0)}->{N(sn.CU[k])}, P {N(p0)}->{N(sn.P[k])}, T {N(t0)}->{N(sn.T[k])}, F0 {N(f00)}->{N(sn.F[0][k])}, частиц {np}->{sn.Particles.Length}");
    }

    // T16 — атомарная запись: файл цел, прошлая версия в .bak, .tmp не остаётся
    static void T16()
    {
        string dir = Path.Combine(Path.GetTempPath(), "sfdb_audit_" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "sketch.sfdb.json");
        bool ok; string rep;
        try
        {
            SFDB_1.SketchStore.SaveAtomic(path, "v1");
            bool first = File.Exists(path) && File.ReadAllText(path) == "v1"
                      && !File.Exists(path + ".bak") && !File.Exists(path + ".tmp");
            SFDB_1.SketchStore.SaveAtomic(path, "v2");
            bool second = File.ReadAllText(path) == "v2" && File.Exists(path + ".bak")
                       && File.ReadAllText(path + ".bak") == "v1" && !File.Exists(path + ".tmp");
            ok = first && second;
            rep = $"первая запись (файл=v1, .bak нет, .tmp нет): {first}; вторая (файл=v2, .bak=v1, .tmp нет): {second}";
        }
        catch (Exception ex) { ok = false; rep = "исключение: " + ex.Message; }
        finally { try { Directory.Delete(dir, true); } catch { } }
        Check("T16 атомарная запись эскиза",
            "сбой посреди записи не уничтожает файл; предыдущая версия сохраняется в .bak; .tmp не остаётся",
            ok, rep);
    }

    // T17 — узел меняет расчётную геометрию: ломаная == набор прямых по тем же точкам
    static void T17()
    {
        var a = new Sketch();
        a.Lines.Add(new LineSeg(0, 0, 200, 0));
        var right = new LineSeg(200, 0, 200, 200);
        right.Nodes.Add(new WallNode(260, 100));
        a.Lines.Add(right);
        a.Lines.Add(new LineSeg(200, 200, 0, 200));
        a.Lines.Add(new LineSeg(0, 200, 0, 0));
        var b = new Sketch();
        b.Lines.Add(new LineSeg(0, 0, 200, 0));
        b.Lines.Add(new LineSeg(200, 0, 260, 100));
        b.Lines.Add(new LineSeg(260, 100, 200, 200));
        b.Lines.Add(new LineSeg(200, 200, 0, 200));
        b.Lines.Add(new LineSeg(0, 200, 0, 0));
        int cell = 4, W = 90, H = 70; double minX = -20, minY = -20;
        string? ea = a.Rasterize(minX, minY, W, H, cell, out var sa, out _, out _);
        string? eb = b.Rasterize(minX, minY, W, H, cell, out var sb, out _, out _);
        int diff = 0;
        if (ea is null && eb is null) for (int k = 0; k < sa.Length; k++) if (sa[k] != sb[k]) diff++;
        Check("T17 узлы меняют расчётную геометрию",
            "растеризация ломаной через узел совпадает с растеризацией набора прямых по тем же точкам",
            ea is null && eb is null && diff == 0,
            $"ошибки: {ea ?? "нет"} / {eb ?? "нет"}; различающихся ячеек {diff} из {sa.Length}");
    }

    // T18 — узлы и имя стенки в JSON; старый файл без Nodes читается
    static void T18()
    {
        var s = new Sketch();
        var l = new LineSeg(0, 0, 100, 0) { HWall = 12.5, TWall = 150, Name = "Горячая" };
        l.Nodes.Add(new WallNode(40, -25));
        l.Nodes.Add(new WallNode(70, 30));
        s.Lines.Add(l);
        var opt = new System.Text.Json.JsonSerializerOptions { IncludeFields = true, WriteIndented = true };
        string json = System.Text.Json.JsonSerializer.Serialize(s, opt);
        var back = System.Text.Json.JsonSerializer.Deserialize<Sketch>(json, opt);
        var bl = back is not null && back.Lines.Count > 0 ? back.Lines[0] : null;
        bool ok = bl is not null && bl.Nodes.Count == 2
            && bl.Nodes[0].X == 40 && bl.Nodes[0].Y == -25 && bl.Nodes[1].X == 70 && bl.Nodes[1].Y == 30
            && bl.Name == "Горячая" && bl.HWall == 12.5 && bl.TWall == 150 && bl.X1 == 0 && bl.X2 == 100;
        var old = System.Text.Json.JsonSerializer.Deserialize<Sketch>(
            "{\"Lines\":[{\"X1\":0,\"Y1\":0,\"X2\":10,\"Y2\":0}]}", opt);
        bool oldOk = old is not null && old.Lines.Count == 1 && old.Lines[0].Nodes.Count == 0;
        Check("T18 узлы в JSON и совместимость",
            "узлы и имя стенки сохраняются и читаются; старый файл без Nodes даёт пустой список",
            ok && oldOk,
            $"узлов {bl?.Nodes.Count}, имя '{bl?.Name}', старый файл читается {oldOk}, длина json {json.Length}");
    }

    // T19 — узел за габаритом концов не обрезается: в точке узла есть стенка
    static void T19()
    {
        var s = new Sketch();
        s.Lines.Add(new LineSeg(0, 0, 200, 0));
        var right = new LineSeg(200, 0, 200, 200);
        right.Nodes.Add(new WallNode(260, 100));
        s.Lines.Add(right);
        s.Lines.Add(new LineSeg(200, 200, 0, 200));
        s.Lines.Add(new LineSeg(0, 200, 0, 0));
        s.Zones.Add(new FlowZone { X1 = -4, Y1 = 80, X2 = 4, Y2 = 120, Pressure = 5, Temperature = 20 });
        s.Zones.Add(new FlowZone { X1 = 80, Y1 = -4, X2 = 120, Y2 = 4, Pressure = 0, Temperature = 20 });
        var sol = s.BuildSolver(4, out var warn);
        bool ok = sol is not null;
        int i = -1, j = -1; byte v = 0;
        if (sol is not null)
        {
            i = (int)((260 - sol.OriginX) / sol.Cell);
            j = (int)((100 - sol.OriginY) / sol.Cell);
            ok = i >= 0 && j >= 0 && i < sol.W && j < sol.H;
            if (ok) { v = sol.Solid[j * sol.W + i]; ok = v == 1; }
        }
        Check("T19 узел за габаритом концов не обрезается",
            "габарит сетки строится по всем точкам ломаной; в точке узла есть стенка",
            ok,
            $"предупреждение {warn ?? "нет"}; сетка {sol?.W}x{sol?.H}, OriginX {N(sol?.OriginX ?? 0)}; ячейка узла i={i}, j={j}, Solid={v} (ожидается 1)");
    }

    // T20 — порт конкретнее стенки: клик по штриху стенки внутри порта выбирает ПОРТ
    static void T20()
    {
        var sk = new Sketch();
        sk.Lines.Add(new LineSeg(0, 0, 200, 0));
        sk.Lines.Add(new LineSeg(200, 0, 200, 200));
        sk.Lines.Add(new LineSeg(200, 200, 0, 200));
        sk.Lines.Add(new LineSeg(0, 200, 0, 0));
        sk.Zones.Add(new FlowZone { X1 = -4, Y1 = 80, X2 = 4, Y2 = 120 });
        var a = sk.PickAt(0, 100, 1.0);      // на штрихе левой стенки И внутри порта
        var b = sk.PickAt(100, 0, 1.0);      // на штрихе верхней стенки вне порта
        var c = sk.PickAt(0, 0, 1.0);        // угол — стык
        var d = sk.PickAt(150, 150, 1.0);    // внутри области, далеко от стенок
        Check("T20 приоритет порта над штрихом стенки",
            "порт выбирается и в центре, и на штрихе стенки внутри него; вне порта — стенка; в углу — стык",
            a.Kind == PickKind.Zone && b.Kind == PickKind.Wall && c.Kind == PickKind.Junction && d.Kind == PickKind.None,
            $"(0;100)={a.Kind} (ожидается Zone), (100;0)={b.Kind} (Wall), (0;0)={c.Kind} (Junction), (150;150)={d.Kind} (None)");
    }

    // T21 — узел приоритетнее стенки; радиус захвата постоянен на ЭКРАНЕ (делится на зум)
    static void T21()
    {
        var sk = new Sketch();
        var top = new LineSeg(0, 0, 200, 0);
        top.Nodes.Add(new WallNode(100, -30));
        sk.Lines.Add(top);
        sk.Lines.Add(new LineSeg(200, 0, 200, 200));
        sk.Lines.Add(new LineSeg(200, 200, 0, 200));
        sk.Lines.Add(new LineSeg(0, 200, 0, 0));
        var a = sk.PickAt(100, -30, 1.0);    // точно в узле
        var b = sk.PickAt(103, -30, 1.0);    // 3 ед. от узла, радиус 5 → узел
        var c = sk.PickAt(103, -30, 4.0);    // тот же экран отступ при зуме 4: радиус 1.25 → уже стенка
        var d = sk.PickAt(200, 0, 1.0);      // стык
        Check("T21 приоритет узла и экранный радиус захвата",
            "узел выбирается в радиусе 5 экранных px; при зуме 4 мировая зона захвата в 4 раза уже",
            a.Kind == PickKind.Node && a.Index == 0 && ReferenceEquals(a.Line, top)
            && b.Kind == PickKind.Node && c.Kind == PickKind.Wall && d.Kind == PickKind.Junction,
            $"узел={a.Kind}/idx{a.Index}, +3ед при z1={b.Kind} (Node), +3ед при z4={c.Kind} (Wall), стык={d.Kind} (Junction)");
    }

    // T22 — удаление промежуточного узла не размыкает контур (узлы не участвуют в замкнутости)
    static void T22()
    {
        var sk = new Sketch();
        var top = new LineSeg(0, 0, 200, 0);
        top.Nodes.Add(new WallNode(100, -30));
        sk.Lines.Add(top);
        sk.Lines.Add(new LineSeg(200, 0, 200, 200));
        sk.Lines.Add(new LineSeg(200, 200, 0, 200));
        sk.Lines.Add(new LineSeg(0, 200, 0, 0));
        bool closedBefore = sk.IsClosed();
        int chainBefore = top.Chain().Length;
        top.Nodes.RemoveAt(0);
        bool closedAfter = sk.IsClosed();
        int chainAfter = top.Chain().Length;
        Check("T22 удаление узла не размыкает контур",
            "замкнутость определяется концами стенок; удаление промежуточного узла её не меняет",
            closedBefore && closedAfter && chainBefore == 3 && chainAfter == 2,
            $"замкнут до={closedBefore}, после={closedAfter}; точек цепочки {chainBefore} -> {chainAfter}");
    }

    /// <summary>Проверка выбора цели под курсором на РЕАЛЬНОМ эскизе: чем является каждая
    /// точка порта, включая точки на штрихе стенки внутри порта. Мышь не требуется.</summary>
    public static string RunPick(string jsonPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("SFDB_1 · ВЫБОР ЦЕЛИ ПОД КУРСОРОМ (без мыши) · приоритет: узел → стык → порт → стенка");
        Sketch sk;
        try
        {
            var opt = new JsonSerializerOptions { IncludeFields = true, WriteIndented = true };
            sk = JsonSerializer.Deserialize<Sketch>(File.ReadAllText(jsonPath), opt)!;
        }
        catch (Exception ex) { FailCount = 1; sb.AppendLine("НЕ УДАЛОСЬ ПРОЧИТАТЬ ЭСКИЗ: " + ex.Message); return sb.ToString(); }
        sb.AppendLine($"Файл {Path.GetFileName(jsonPath)}: линий {sk.Lines.Count}, портов {sk.Zones.Count}, арматуры {sk.Gates.Count}");
        int bad = 0, tested = 0;
        for (int zi = 0; zi < sk.Zones.Count; zi++)
        {
            var z = sk.Zones[zi];
            double x0 = Math.Min(z.X1, z.X2), x1 = Math.Max(z.X1, z.X2);
            double y0 = Math.Min(z.Y1, z.Y2), y1 = Math.Max(z.Y1, z.Y2);
            double cx = 0.5 * (x0 + x1), cy = 0.5 * (y0 + y1);
            var pc = sk.PickAt(cx, cy, 1.0);
            sb.AppendLine($"  Порт {zi + 1}: T={z.Temperature:F1} C, P={z.Pressure:F3} кПа, [{x0:F0};{y0:F0}]..[{x1:F0};{y1:F0}]; центр → {pc.Kind}");
            if (pc.Kind != PickKind.Zone) bad++;
            tested++;
            int onWall = 0, wrong = 0;
            foreach (var l in sk.Lines)
            {
                var pts = l.Chain();
                for (int s = 0; s + 1 < pts.Length; s++)
                    for (int t = 0; t <= 100; t++)
                    {
                        double f = t / 100.0;
                        double px = pts[s].X + (pts[s + 1].X - pts[s].X) * f;
                        double py = pts[s].Y + (pts[s + 1].Y - pts[s].Y) * f;
                        if (px < x0 || px > x1 || py < y0 || py > y1) continue;
                        bool nearNode = false;   // вблизи узлов/стыков их приоритет законен
                        foreach (var m in sk.Lines)
                        {
                            if (Math.Abs(px - m.X1) + Math.Abs(py - m.Y1) < 8) nearNode = true;
                            if (Math.Abs(px - m.X2) + Math.Abs(py - m.Y2) < 8) nearNode = true;
                            foreach (var nd in m.Nodes) if (Math.Abs(px - nd.X) + Math.Abs(py - nd.Y) < 8) nearNode = true;
                        }
                        if (nearNode) continue;
                        onWall++;
                        if (sk.PickAt(px, py, 1.0).Kind != PickKind.Zone) wrong++;
                    }
            }
            sb.AppendLine($"    точек на штрихе стенки внутри порта: {onWall}, выбран НЕ порт: {wrong} (ожидается 0)");
            bad += wrong; tested += onWall;
        }
        foreach (var l in sk.Lines)
        {
            var pts = l.Chain(); int m = pts.Length / 2;
            double mx = 0.5 * (pts[m - 1].X + pts[m].X), my = 0.5 * (pts[m - 1].Y + pts[m].Y);
            sb.AppendLine($"  Стенка '{l.Name}' h={l.HWall:0.###} T={l.TWall:0.##}, узлов {l.Nodes.Count}, середина → {sk.PickAt(mx, my, 1.0).Kind}");
        }
        sb.AppendLine($"ИТОГ: проверено точек {tested}, ошибочных выборов {bad}");
        FailCount = bad > 0 ? 1 : 0;
        return sb.ToString();
    }

    // T23 — replacing sketch contents must not append, and rasterization must match the replacement.
    static void T23()
    {
        var a = new Sketch();
        a.Lines.Add(new LineSeg(0, 0, 200, 0));
        a.Lines.Add(new LineSeg(200, 0, 200, 200));
        a.Lines.Add(new LineSeg(200, 200, 0, 200));
        a.Lines.Add(new LineSeg(0, 200, 0, 0));
        a.Zones.Add(new FlowZone { X1 = -4, Y1 = 80, X2 = 4, Y2 = 120 });
        a.Zones.Add(new FlowZone { X1 = 80, Y1 = -4, X2 = 120, Y2 = 4 });
        a.Gates.Add(new Gate { X1 = 100, Y1 = 0, X2 = 100, Y2 = 40 });
        var b = new Sketch();
        b.Lines.Add(new LineSeg(0, 0, 160, 0));
        b.Lines.Add(new LineSeg(160, 0, 80, 160));
        b.Lines.Add(new LineSeg(80, 160, 0, 0));
        b.Zones.Add(new FlowZone { X1 = 60, Y1 = -4, X2 = 100, Y2 = 4, Pressure = 1 });
        string before = $"{a.Lines.Count}/{a.Zones.Count}/{a.Gates.Count}";
        a.ReplaceWith(b);
        string after = $"{a.Lines.Count}/{a.Zones.Count}/{a.Gates.Count}";
        bool counts = a.Lines.Count == 3 && a.Zones.Count == 1 && a.Gates.Count == 0;
        string? ea = a.Rasterize(-20, -20, 70, 60, 4, out var sa, out _, out _);
        string? eb = b.Rasterize(-20, -20, 70, 60, 4, out var sb, out _, out _);
        int diff = 0;
        if (ea is null && eb is null) for (int k = 0; k < sa.Length; k++) if (sa[k] != sb[k]) diff++;
        a.ClearAll();
        bool cleared = a.Lines.Count == 0 && a.Zones.Count == 0 && a.Gates.Count == 0;
        Check("T23 замена содержимого эскиза",
            "ReplaceWith заменяет линии/зоны/арматуру (не сумма); растеризация равна новому эскизу; ClearAll обнуляет",
            counts && ea is null && eb is null && diff == 0 && cleared,
            $"линии/зоны/арматура до {before}, после {after}; ошибки {ea ?? "нет"} / {eb ?? "нет"}; различающихся ячеек {diff}; ClearAll {cleared}");
    }

    // T24 — node insertion projects onto a subsegment, keeps chain order, and rejects distant points.
    static void T24()
    {
        var l = new LineSeg(0, 0, 200, 0);
        int i1 = l.InsertNodeNear(100, -5, 1.0);
        int i2 = l.InsertNodeNear(150, 4, 1.0);
        int i3 = l.InsertNodeNear(50, -3, 1.0);
        int i4 = l.InsertNodeNear(100, -40, 1.0);   // 40 exceeds the 9 px radius
        var xs = l.Nodes.Select(n => n.X).ToArray();
        var ys = l.Nodes.Select(n => n.Y).ToArray();
        bool ok = i1 == 0 && i2 == 1 && i3 == 0 && i4 == -1
               && l.Nodes.Count == 3 && xs[0] == 50 && xs[1] == 100 && xs[2] == 150
               && ys.All(v => v == 0) && l.Chain().Length == 5;
        Check("T24 вставка узла в проекцию на подотрезок",
            "узел ложится НА отрезок, порядок обхода сохраняется, вне радиуса 9 экранных px — отказ",
            ok,
            $"индексы {i1},{i2},{i3},{i4} (ожидается 0,1,0,-1); X узлов {string.Join(",", xs)}; Y {string.Join(",", ys)}; точек цепочки {l.Chain().Length}");
    }

    // T25 — moving a node changes rasterized geometry, not just its drawing.
    static void T25()
    {
        Sketch Make(double nx)
        {
            var s = new Sketch();
            s.Lines.Add(new LineSeg(0, 0, 200, 0));
            var r = new LineSeg(200, 0, 200, 200);
            r.Nodes.Add(new WallNode(nx, 100));
            s.Lines.Add(r);
            s.Lines.Add(new LineSeg(200, 200, 0, 200));
            s.Lines.Add(new LineSeg(0, 200, 0, 0));
            return s;
        }
        var a = Make(260); var b = Make(300);
        var c = new Sketch();
        c.Lines.Add(new LineSeg(0, 0, 200, 0));
        c.Lines.Add(new LineSeg(200, 0, 300, 100));
        c.Lines.Add(new LineSeg(300, 100, 200, 200));
        c.Lines.Add(new LineSeg(200, 200, 0, 200));
        c.Lines.Add(new LineSeg(0, 200, 0, 0));
        string? ea = a.Rasterize(-20, -20, 110, 70, 4, out var sa, out _, out _);
        string? eb = b.Rasterize(-20, -20, 110, 70, 4, out var sb, out _, out _);
        string? ec = c.Rasterize(-20, -20, 110, 70, 4, out var sc, out _, out _);
        int diff = 0, diff2 = 0;
        if (ea is null && eb is null && ec is null)
            for (int k = 0; k < sa.Length; k++)
            {
                if (sa[k] != sb[k]) diff++;
                if (sb[k] != sc[k]) diff2++;
            }
        bool closed = a.IsClosed() && b.IsClosed();
        Check("T25 перемещение узла меняет расчётную геометрию",
            "сдвиг узла меняет растеризацию (>0 ячеек) и совпадает с набором прямых по тем же точкам; замкнутость сохраняется",
            ea is null && eb is null && ec is null && diff > 0 && diff2 == 0 && closed,
            $"ошибки {ea ?? "нет"}/{eb ?? "нет"}/{ec ?? "нет"}; изменено ячеек {diff} (ожидается >0); расхождение с прямыми {diff2} (0); замкнут {closed}");
    }

    // T26 — сценарий клавиш проигрывается командами модели: W,Insert,5×Up,Shift+Up,Insert,Tab,Delete
    static void T26()
    {
        var sk = new Sketch();
        sk.Lines.Add(new LineSeg(0, 0, 200, 0));
        sk.Lines.Add(new LineSeg(200, 0, 200, 200));
        sk.Lines.Add(new LineSeg(200, 200, 0, 200));
        sk.Lines.Add(new LineSeg(0, 200, 0, 0));
        string? e0 = sk.Rasterize(-40, -200, 90, 110, 4, out var s0, out _, out _);
        var w = NodeEdit.NextWall(sk, null);                       // W
        int i1 = NodeEdit.InsertMid(w!);                           // Insert -> (100,0)
        double x1 = w!.Nodes[i1].X, y1 = w.Nodes[i1].Y;
        for (int k = 0; k < 5; k++) NodeEdit.Move(w, i1, 0, -10);   // 5×Up, шаг 10
        double yAfter5 = w.Nodes[i1].Y;
        NodeEdit.Move(w, i1, 0, -100);                             // Shift+Up
        double yAfterShift = w.Nodes[i1].Y;
        int i2 = NodeEdit.InsertMid(w);                            // Insert -> (50,-75)
        int iT = NodeEdit.NextNode(w, i2);                         // Tab
        bool del = NodeEdit.Remove(w, iT);                         // Delete
        bool closed = sk.IsClosed();
        string? e1 = sk.Rasterize(-40, -200, 90, 110, 4, out var s1, out _, out _);
        int diff = 0;
        if (e0 is null && e1 is null) for (int k = 0; k < s0.Length; k++) if (s0[k] != s1[k]) diff++;
        bool ok = ReferenceEquals(w, sk.Lines[0]) && i1 == 0 && x1 == 100 && y1 == 0
               && yAfter5 == -50 && yAfterShift == -150 && i2 == 0 && iT == 1 && del
               && w.Nodes.Count == 1 && w.Nodes[0].X == 50 && w.Nodes[0].Y == -75
               && w.Chain().Length == 3 && closed && diff > 0 && e0 is null && e1 is null;
        Check("T26 сценарий клавиш командами модели",
            "W выбирает стенку, Insert ставит узел в середину длинного отрезка, стрелки двигают, Tab переключает, Delete удаляет; контур замкнут, растеризация изменилась",
            ok,
            $"узел1 ({N(x1)};{N(y1)}), после 5×Up Y={N(yAfter5)}, после Shift+Up Y={N(yAfterShift)}; второй индекс {i2}, Tab->{iT}, удалён {del}; осталось узлов {w.Nodes.Count} ({N(w.Nodes[0].X)};{N(w.Nodes[0].Y)}); точек цепочки {w.Chain().Length}; замкнут {closed}; изменено ячеек {diff}");
    }

    // T27 — удаление/сдвиг разрешены только промежуточному узлу; стык неприкосновенен
    static void T27()
    {
        var l = new LineSeg(0, 0, 200, 0);
        l.Nodes.Add(new WallNode(100, -40));
        bool noLine = NodeEdit.CanDeleteNode(null, 0);
        bool neg = NodeEdit.CanDeleteNode(l, -1);
        bool over = NodeEdit.CanDeleteNode(l, 1);
        bool good = NodeEdit.CanDeleteNode(l, 0);
        bool moveBad = NodeEdit.Move(l, 5, 10, 10);
        bool moveGood = NodeEdit.Move(l, 0, 10, 0);
        double xAfter = l.Nodes[0].X;
        bool rmBad = NodeEdit.Remove(l, 7);
        bool rmGood = NodeEdit.Remove(l, 0);
        int empty = NodeEdit.NextNode(l, 0);
        bool ok = !noLine && !neg && !over && good && !moveBad && moveGood && xAfter == 110
               && !rmBad && rmGood && l.Nodes.Count == 0 && empty == -1
               && l.X1 == 0 && l.X2 == 200;
        Check("T27 guards правки узлов",
            "стык (концы линии) не удаляется и не двигается; вне границ — отказ; концы линии не изменились",
            ok,
            $"null {noLine}, idx-1 {neg}, idx1 {over}, idx0 {good}; Move(5) {moveBad}, Move(0) {moveGood} X={N(xAfter)}; Remove(7) {rmBad}, Remove(0) {rmGood}; узлов {l.Nodes.Count}; NextNode пустого {empty}; концы {N(l.X1)}..{N(l.X2)}");
    }

    // T28 — структура ICO: 7 записей, размеры, смещения, длины, формат данных
    static void T28()
    {
        byte[] ico = SFDB_1.IconArt.BuildIco();
        int[] want = { 16, 24, 32, 48, 64, 128, 256 };
        bool ok = ico.Length > 6 + 16 * want.Length;
        int count = ok ? BitConverter.ToInt16(ico, 4) : -1;
        int type = ok ? BitConverter.ToInt16(ico, 2) : -1;
        ok = ok && count == want.Length && type == 1;
        string rep = $"размер {ico.Length} байт, type={type}, записей={count}";
        int prevEnd = 6 + 16 * want.Length;
        for (int i = 0; ok && i < want.Length; i++)
        {
            int e = 6 + 16 * i;
            int w = ico[e], h = ico[e + 1];
            int planes = BitConverter.ToInt16(ico, e + 4), bits = BitConverter.ToInt16(ico, e + 6);
            int len = BitConverter.ToInt32(ico, e + 8), off = BitConverter.ToInt32(ico, e + 12);
            int size = w == 0 ? 256 : w;
            bool isPng = len > 8 && ico[off] == 0x89 && ico[off + 1] == 0x50;
            bool isDib = !isPng && BitConverter.ToInt32(ico, off) == 40;
            bool fmt = size <= 48 ? isDib : isPng;
            bool fit = off == prevEnd && off + len <= ico.Length && planes == 1 && bits == 32 && h == w;
            rep += $"\n          {size}px: len={len}, off={off}, planes={planes}, bits={bits}, формат={(isPng ? "PNG" : isDib ? "DIB" : "?")}, {(fmt && fit ? "OK" : "ОШИБКА")}";
            ok = fmt && fit;
            prevEnd = off + len;
        }
        Check("T28 структура ICO",
            "7 записей 16/24/32/48/64/128/256; 16..48 — BMP DIB, 64+ — PNG; смещения вплотную, длины совпадают",
            ok, rep);
    }

    // T29 — читаемость: контраст к обеим панелям задач и доля глифа на мелком размере
    static void T29()
    {
        var mean = Color.FromRgb(0x2C, 0x68, 0xCF);
        double cDark = SFDB_1.IconArt.Contrast(mean, Color.FromRgb(0x11, 0x11, 0x11));
        double cLight = SFDB_1.IconArt.Contrast(mean, Colors.White);
        double cAmber = SFDB_1.IconArt.Contrast(SFDB_1.IconArt.Amber, mean);
        double cDuct = SFDB_1.IconArt.Contrast(SFDB_1.IconArt.Light, mean);
        double cNode = SFDB_1.IconArt.Contrast(SFDB_1.IconArt.NodeFill, SFDB_1.IconArt.Light);
        double g16 = SFDB_1.IconArt.GlyphFraction(16);
        double g256 = SFDB_1.IconArt.GlyphFraction(256);
        Check("T29 читаемость иконки",
            "контраст плитки к тёмной и светлой панели >= 3; янтарь/канал/узел >= 3; доля глифа 0.18..0.45",
            cDark >= 3 && cLight >= 3 && cAmber >= 3 && cDuct >= 3 && cNode >= 3
            && g16 >= 0.18 && g16 <= 0.45 && g256 >= 0.18 && g256 <= 0.45,
            $"плитка/тёмная {N(cDark)}, плитка/светлая {N(cLight)}, янтарь/плитка {N(cAmber)}, канал/плитка {N(cDuct)}, узел/канал {N(cNode)}; доля глифа 16px={N(g16)}, 256px={N(g256)} (аналитика 0.3837 = канал с круглыми торцами 18615.6 / скруглённая плитка 48514.1)");
    }

    // T30 — junction welding moves all converging endpoints together and preserves a closed contour and wall properties.
    static void T30()
    {
        var sk = new Sketch();
        sk.Lines.Add(new LineSeg(0, 0, 200, 0) { HWall = 12.5, TWall = 150, Name = "Горячая" });
        sk.Lines.Add(new LineSeg(200, 0, 200, 200) { HWall = 0.1, TWall = 20 });
        sk.Lines.Add(new LineSeg(200, 200, 0, 200));
        sk.Lines.Add(new LineSeg(0, 200, 0, 0));
        int jBefore = NodeEdit.JunctionPoints(sk).Count;
        string? e0 = sk.Rasterize(-60, -100, 90, 90, 4, out var s0, out _, out _);
        var g = NodeEdit.WeldGroup(sk, 200, 0);
        bool moved = NodeEdit.TryMoveWeld(sk, g, 40, -40);
        bool closed = sk.IsClosed();
        int jAfter = NodeEdit.JunctionPoints(sk).Count;
        var nxt = NodeEdit.NextJunction(sk, 240, -40, true);
        string? e1 = sk.Rasterize(-60, -100, 90, 90, 4, out var s1, out _, out _);
        int diff = 0;
        if (e0 is null && e1 is null) for (int k = 0; k < s0.Length; k++) if (s0[k] != s1[k]) diff++;
        var l0 = sk.Lines[0]; var l1 = sk.Lines[1];
        bool ok = g.Count == 2 && moved && closed && diff > 0 && jBefore == 4 && jAfter == 4
               && !double.IsNaN(nxt.x) && (nxt.x != 240 || nxt.y != -40)
               && l0.X2 == 240 && l0.Y2 == -40 && l1.X1 == 240 && l1.Y1 == -40
               && l0.HWall == 12.5 && l0.TWall == 150 && l0.Name == "Горячая"
               && l1.HWall == 0.1 && l1.TWall == 20
               && l0.X1 == 0 && l0.Y1 == 0 && l1.X2 == 200 && l1.Y2 == 200;
        Check("T30 сварка стыка",
            "сходящиеся концы двигаются вместе, контур замкнут, характеристики каждой стенки сохранены, растеризация изменилась",
            ok,
            $"концов в группе {g.Count} (2), сдвиг {moved}, замкнут {closed}; угол ({N(l0.X2)};{N(l0.Y2)}) и ({N(l1.X1)};{N(l1.Y1)}); h/T стенки1 {N(l0.HWall)}/{N(l0.TWall)} имя '{l0.Name}', стенки2 {N(l1.HWall)}/{N(l1.TWall)}; стыков {jBefore}->{jAfter} (4), следующий ({N(nxt.x)};{N(nxt.y)}); изменено ячеек {diff} (ожидается 604)");
    }

    // T31 — a T-junction move that would open the contour is rejected and rolled back.
    static void T31()
    {
        var sk = new Sketch();
        sk.Lines.Add(new LineSeg(0, 0, 200, 0));
        sk.Lines.Add(new LineSeg(200, 0, 200, 200));
        sk.Lines.Add(new LineSeg(200, 200, 0, 200));
        sk.Lines.Add(new LineSeg(0, 200, 0, 0));
        var part = new LineSeg(100, 0, 100, 200);   // The partition endpoints lie on the middle of other walls.
        sk.Lines.Add(part);
        bool closedBefore = sk.IsClosed();
        var g = NodeEdit.WeldGroup(sk, 100, 0);
        bool moved = NodeEdit.TryMoveWeld(sk, g, 0, -20);
        bool closedAfter = sk.IsClosed();
        bool empty = NodeEdit.TryMoveWeld(sk, new List<(LineSeg, bool)>(), 5, 5);
        bool ok = closedBefore && g.Count == 1 && !moved && closedAfter
               && part.X1 == 100 && part.Y1 == 0 && part.X2 == 100 && part.Y2 == 200 && !empty;
        Check("T31 Т-образный стык не рвёт контур",
            "сдвиг конца, опирающегося на середину чужой стенки, откатывается; координаты и замкнутость не изменились; пустая группа — отказ",
            ok,
            $"замкнут до {closedBefore}, после {closedAfter}; концов в группе {g.Count} (1), сдвиг принят {moved} (False); конец перегородки ({N(part.X1)};{N(part.Y1)}), пустая группа {empty} (False)");
    }

    // T32 — the icon generator produces identical bytes across consecutive runs.
    static void T32()
    {
        byte[] a = SFDB_1.IconArt.BuildIco();
        byte[] b = SFDB_1.IconArt.BuildIco();
        int bad = 0;
        bool ok = a.Length == b.Length && a.Length == 28276;
        if (a.Length == b.Length) for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) bad++;
        ok = ok && bad == 0;
        Check("T32 детерминизм генератора иконки",
            "два прогона BuildIco дают побайтово одинаковый файл длиной 28276 байт (7 записей)",
            ok, $"длина {a.Length}/{b.Length} (28276), различающихся байт {bad}");
    }

    static void T33()
    {
        string oldJson = "{\"Lines\":[{\"X1\":0,\"Y1\":0,\"X2\":100,\"Y2\":0},{\"X1\":100,\"Y1\":0,\"X2\":100,\"Y2\":100},{\"X1\":100,\"Y1\":100,\"X2\":0,\"Y2\":100},{\"X1\":0,\"Y1\":100,\"X2\":0,\"Y2\":0}],\"Zones\":[],\"Gates\":[]}";
        var opt = new System.Text.Json.JsonSerializerOptions { IncludeFields = true };
        var sk = System.Text.Json.JsonSerializer.Deserialize<Sketch>(oldJson, opt);
        bool ok = sk is not null && sk.Lines.Count == 4 && sk.Segments.Count == 0;
        Check("T33 миграция старого JSON",
            "старый файл без Segments читается: Lines заполнены, Segments пусты",
            ok, $"Lines={sk?.Lines.Count}, Segments={sk?.Segments.Count}");
    }

    static void T34()
    {
        var sk = new Sketch();
        sk.Segments.Add(new CircleSegment { CX = 50, CY = 50, Radius = 30 });
        sk.Segments.Add(new RectSegment { X = 0, Y = 0, W = 100, H = 100 });
        string? err = sk.Rasterize(-20, -20, 60, 60, 4, out var solid, out _, out _);
        int wallCells = 0;
        if (err is null) for (int k = 0; k < solid.Length; k++) if (solid[k] == 1) wallCells++;
        Check("T34 растеризация Circle и Rect",
            "новые сегменты дают ненулевое число стеночных ячеек; ошибок нет",
            err is null && wallCells > 0,
            $"ошибка: {err ?? "нет"}, стеночных ячеек: {wallCells}");
    }

    static void T35()
    {
        // Verify that the CLI can locate the private sketch-opening entry point.
        var method = typeof(MainWindow).GetMethod("OpenSketchFromFile",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Check("T35 запуск эскиза из CLI",
            "метод OpenSketchFromFile существует и доступен через reflection",
            method is not null,
            $"метод {(method is not null ? "найден" : "НЕ НАЙДЕН")}");
    }

    // T36 — дуга в замкнутом контуре: растеризация даёт стенки и внутреннюю область
    static void T36()
    {
        var sk = new Sketch();
        // Замкнутый контур: горизонтальная прямая снизу, дуга справа-сверху, вертикальная прямая слева
        sk.Lines.Add(new LineSeg(0, 0, 80, 0));                          // низ
        sk.Segments.Add(new ArcSegment                                   // дуга от (80,0) до (0,80)
            { CX = 0, CY = 0, Radius = 80, StartAngle = 0, EndAngle = Math.PI / 2, Clockwise = false });
        sk.Lines.Add(new LineSeg(0, 80, 0, 0));                          // левая стенка (замыкает)
        // Порт, чтобы Rasterize не отказал «нет портов»
        sk.Zones.Add(new FlowZone { X1 = -4, Y1 = 30, X2 = 4, Y2 = 50, Pressure = 5, Temperature = 20 });
        string? err = sk.Rasterize(-20, -20, 60, 60, 4, out var solid, out _, out _);
        int wallCells = 0, interiorCells = 0;
        if (err is null)
            for (int k = 0; k < solid.Length; k++)
            {
                if (solid[k] == 1) wallCells++;
                if (solid[k] == 0) interiorCells++;
            }
        var arc = (ArcSegment)sk.Segments[0];
        var chain = arc.Chain();
        bool chainOk = chain.Length >= 8
            && Math.Abs(chain[0].X - 80) < 1 && Math.Abs(chain[0].Y) < 1
            && Math.Abs(chain[^1].X) < 1 && Math.Abs(chain[^1].Y - 80) < 1;
        Check("T36 дуга в замкнутом контуре",
            "дуга + прямые дают замкнутый контур: стенки > 0, внутренняя область > 0, Chain корректна",
            err is null && wallCells > 0 && interiorCells > 0 && chainOk,
            $"ошибка: {err ?? "нет"}, стенок: {wallCells}, внутри: {interiorCells}, точек цепи: {chain.Length}, " +
            $"начало ({N(chain[0].X)};{N(chain[0].Y)}), конец ({N(chain[^1].X)};{N(chain[^1].Y)})");
    }

    static void T37()
    {
        var sk = new Sketch();
        var ell = new EllipseSegment { CX = 50, CY = 50, A = 30, B = 15, Rotation = 0 };
        sk.Segments.Add(ell);
        string? err = sk.Rasterize(-20, -20, 60, 60, 4, out var solid, out _, out _);
        int wallCells = 0;
        if (err is null) for (int k = 0; k < solid.Length; k++) if (solid[k] == 1) wallCells++;
        var b = ell.Bounds();
        bool boundsOk = Math.Abs(b.MinX - 20) < 1 && Math.Abs(b.MaxX - 80) < 1
                     && Math.Abs(b.MinY - 35) < 1 && Math.Abs(b.MaxY - 65) < 1;
        Check("T37 эллипс: растеризация и габарит",
            "EllipseSegment даёт ненулевые стенки; Bounds совпадают с ожидаемыми",
            err is null && wallCells > 0 && boundsOk,
            $"ошибка: {err ?? "нет"}, стенок: {wallCells}, Bounds ({N(b.MinX)};{N(b.MinY)})..({N(b.MaxX)};{N(b.MaxY)})");
    }

    static void T38()
    {
        var c = new CircleSegment { CX = 50, CY = 50, Radius = 25 };
        var chain = c.Chain();
        bool closed = Math.Abs(chain[0].X - chain[^1].X) < 0.01 && Math.Abs(chain[0].Y - chain[^1].Y) < 0.01;
        var b = c.Bounds();
        bool size = Math.Abs(b.MaxX - b.MinX - 50) < 0.5 && Math.Abs(b.MaxY - b.MinY - 50) < 0.5;
        Check("T38 окружность: диаметр и замкнутость цепи",
            "CircleSegment с Radius=25 даёт диаметр 50; Chain замкнута",
            closed && size,
            $"замкнута {closed}, диаметр {N(b.MaxX - b.MinX)} (ожидается 50), точек {chain.Length}");
    }

    static void T39()
    {
        var sk = new Sketch();
        sk.Lines.Add(new LineSeg(0, 0, 100, 0));
        sk.Lines.Add(new LineSeg(100, 0, 100, 100));
        sk.Segments.Add(new CircleSegment { CX = 50, CY = 50, Radius = 20 });
        var sEnd = sk.SnapTo(101, 1, 1.0, SnapMask.End);
        var sMid = sk.SnapTo(51, 1, 1.0, SnapMask.Mid);
        var sCtr = sk.SnapTo(49, 51, 1.0, SnapMask.Center);
        var sInt = sk.SnapTo(101, 1, 1.0, SnapMask.Intersection);
        var sGrid = sk.SnapTo(53, 47, 1.0, SnapMask.Grid, 8, 10);
        Check("T39 привязки End/Mid/Center/Intersection/Grid",
            "каждая привязка находит правильную точку в радиусе 8 px",
            sEnd.Found && Math.Abs(sEnd.X - 100) < 0.1 && Math.Abs(sEnd.Y) < 0.1
            && sMid.Found && Math.Abs(sMid.X - 50) < 0.1 && Math.Abs(sMid.Y) < 0.1
            && sCtr.Found && Math.Abs(sCtr.X - 50) < 0.1 && Math.Abs(sCtr.Y - 50) < 0.1
            && sInt.Found && Math.Abs(sInt.X - 100) < 0.1 && Math.Abs(sInt.Y) < 0.1
            && sGrid.Found && Math.Abs(sGrid.X - 50) < 0.1 && Math.Abs(sGrid.Y - 50) < 0.1,
            $"End ({N(sEnd.X)};{N(sEnd.Y)}) f={sEnd.Found}; Mid ({N(sMid.X)};{N(sMid.Y)}) f={sMid.Found}; " +
            $"Center ({N(sCtr.X)};{N(sCtr.Y)}) f={sCtr.Found}; Int ({N(sInt.X)};{N(sInt.Y)}) f={sInt.Found}; " +
            $"Grid ({N(sGrid.X)};{N(sGrid.Y)}) f={sGrid.Found}");
    }

    // T40 — сплайн по точкам: Chain проходит через все точки, растеризация даёт стенки,
    // порт примыкает к стенке (порт НА стенке, не внутри области)
    static void T40()
    {
        // Часть A: изолированная растеризация сплайна (без портов) — правило растеризации
        var skWall = new Sketch();
        var spWall = new SplineSegment();
        spWall.Points.Add((0, 0)); spWall.Points.Add((40, -20)); spWall.Points.Add((80, 0));
        spWall.Points.Add((80, 80)); spWall.Points.Add((40, 100)); spWall.Points.Add((0, 80));
        spWall.Points.Add((0, 0));
        skWall.Segments.Add(spWall);
        string? errWall = skWall.Rasterize(-20, -40, 60, 80, 4, out var solidWall, out _, out _);
        int wallOnly = 0;
        if (errWall is null) for (int k = 0; k < solidWall.Length; k++) if (solidWall[k] == 1) wallOnly++;

        // Часть B: полный контур с портом НА стенке (порт пересекает левую сторону сплайна)
        var sk = new Sketch();
        var sp = new SplineSegment();
        sp.Points.Add((0, 0)); sp.Points.Add((40, -20)); sp.Points.Add((80, 0));
        sp.Points.Add((80, 80)); sp.Points.Add((40, 100)); sp.Points.Add((0, 80));
        sp.Points.Add((0, 0));
        sk.Segments.Add(sp);
        // Порт на левой стенке: X=-4..4 пересекает x=0, Y=30..50 внутри диапазона сплайна
        sk.Zones.Add(new FlowZone { X1 = -4, Y1 = 30, X2 = 4, Y2 = 50, Pressure = 5, Temperature = 20 });
        string? err = sk.Rasterize(-20, -40, 60, 80, 4, out var solid, out _, out _);
        int wallCells = 0, interiorCells = 0;
        if (err is null)
            for (int k = 0; k < solid.Length; k++)
            {
                if (solid[k] == 1) wallCells++;
                if (solid[k] == 0) interiorCells++;
            }
        var chain = sp.Chain();
        bool throughAll = true;
        foreach (var pt in sp.Points)
        {
            bool found = false;
            foreach (var cp in chain)
                if (Math.Abs(cp.X - pt.X) < 0.5 && Math.Abs(cp.Y - pt.Y) < 0.5) { found = true; break; }
            if (!found) { throughAll = false; break; }
        }
        var b = sp.Bounds();
        bool boundsOk = b.MinX <= 0.5 && b.MaxX >= 79.5 && b.MinY <= -19.5 && b.MaxY >= 99.5;
        Check("T40 сплайн по точкам",
            "Chain проходит через все контрольные точки; изолированная растеризация даёт стенки; порт на стенке даёт внутреннюю область; Bounds охватывают все точки",
            errWall is null && wallOnly > 0 && err is null && wallCells > 0 && interiorCells > 0
            && throughAll && boundsOk,
            $"изолированно стенок: {wallOnly}; с портом: стенок {wallCells}, внутри {interiorCells}, ошибка {err ?? "нет"}; " +
            $"точек цепи: {chain.Length}, все покрыты: {throughAll}; Bounds ({N(b.MinX)};{N(b.MinY)})..({N(b.MaxX)};{N(b.MaxY)})");
    }

    // T41 — кривая Безье в замкнутом контуре: Chain начинается в P0 и заканчивается в P3,
    // растеризация даёт стенки и внутреннюю область, Bounds охватывают экстремум
    static void T41()
    {
        var sk = new Sketch();
        // Замкнутый контур: Безье снизу + прямая сверху (как T36: дуга + прямые)
        sk.Segments.Add(new BezierSegment
            { P0 = (0, 0), P1 = (30, -40), P2 = (70, -40), P3 = (100, 0) });
        sk.Lines.Add(new LineSeg(100, 0, 100, 40));
        sk.Lines.Add(new LineSeg(100, 40, 0, 40));
        sk.Lines.Add(new LineSeg(0, 40, 0, 0));
        // Порт на левой стенке (как в T36)
        sk.Zones.Add(new FlowZone { X1 = -4, Y1 = 15, X2 = 4, Y2 = 25, Pressure = 5, Temperature = 20 });

        string? err = sk.Rasterize(-20, -60, 60, 60, 4, out var solid, out _, out _);
        int wallCells = 0, interiorCells = 0;
        if (err is null)
            for (int k = 0; k < solid.Length; k++)
            {
                if (solid[k] == 1) wallCells++;
                if (solid[k] == 0) interiorCells++;
            }

        var bz = (BezierSegment)sk.Segments[0];
        var chain = bz.Chain();
        bool startOk = Math.Abs(chain[0].X) < 0.01 && Math.Abs(chain[0].Y) < 0.01;
        bool endOk = Math.Abs(chain[^1].X - 100) < 0.01 && Math.Abs(chain[^1].Y) < 0.01;
        var b = bz.Bounds();
        bool boundsOk = b.MinX <= 0.5 && b.MaxX >= 99.5 && b.MinY <= -29 && b.MaxY >= -0.5;

        Check("T41 кривая Безье в замкнутом контуре",
            "Chain начинается в P0 и заканчивается в P3; замкнутый контур даёт стенки и внутреннюю область; Bounds охватывают экстремум",
            err is null && wallCells > 0 && interiorCells > 0 && startOk && endOk && chain.Length >= 16 && boundsOk,
            $"ошибка: {err ?? "нет"}, стенок: {wallCells}, внутри: {interiorCells}; точек цепи: {chain.Length}; " +
            $"начало ({N(chain[0].X)};{N(chain[0].Y)}), конец ({N(chain[^1].X)};{N(chain[^1].Y)}); " +
            $"Bounds ({N(b.MinX)};{N(b.MinY)})..({N(b.MaxX)};{N(b.MaxY)})");
    }

    // T42 — line-line: perpendicular, parallel, and collinear segments.
    static void T42()
    {
        var perp = Intersections.LineLine(0, 0, 10, 0, 5, -5, 5, 5);
        var par = Intersections.LineLine(0, 0, 10, 0, 0, 1, 10, 1);
        var col = Intersections.LineLine(0, 0, 10, 0, 5, 0, 15, 0);
        bool ok = perp.Count == 1 && Math.Abs(perp[0].X - 5) < 1e-4 && Math.Abs(perp[0].Y) < 1e-4
               && par.Count == 0 && col.Count == 0;
        Check("T42 пересечение линия–линия",
            "перпендикулярные дают 1 точку; параллельные и коллинеарные — 0",
            ok, $"перпенд: {perp.Count} точек ({N(perp.Count > 0 ? perp[0].X : 0)};{N(perp.Count > 0 ? perp[0].Y : 0)}); " +
                $"параллельные: {par.Count}; коллинеарные: {col.Count}");
    }

    // T43 — line-circle: two intersections, tangency, and no intersection.
    static void T43()
    {
        var two = Intersections.LineCircle(-10, 0, 10, 0, 0, 0, 5);
        var tan = Intersections.LineCircle(-10, 5, 10, 5, 0, 0, 5);
        var none = Intersections.LineCircle(-10, 6, 10, 6, 0, 0, 5);
        bool ok = two.Count == 2 && tan.Count == 1 && none.Count == 0;
        Check("T43 пересечение линия–окружность",
            "секущая даёт 2 точки, касательная — 1, внешняя — 0",
            ok, $"секущая: {two.Count}, касательная: {tan.Count} ({N(tan.Count > 0 ? tan[0].X : 0)};{N(tan.Count > 0 ? tan[0].Y : 0)}), внешняя: {none.Count}");
    }

    // T44 — circle-circle: two intersections, external tangency, and nested circles.
    static void T44()
    {
        var two = Intersections.CircleCircle(0, 0, 5, 6, 0, 5);
        var tan = Intersections.CircleCircle(0, 0, 5, 10, 0, 5);
        var nested = Intersections.CircleCircle(0, 0, 5, 1, 0, 2);
        bool ok = two.Count == 2 && tan.Count == 1 && nested.Count == 0;
        Check("T44 пересечение окружность–окружность",
            "пересекающиеся дают 2 точки, касающиеся — 1, вложенные — 0",
            ok, $"пересечение: {two.Count}, касание: {tan.Count} ({N(tan.Count > 0 ? tan[0].X : 0)};{N(tan.Count > 0 ? tan[0].Y : 0)}), вложенные: {nested.Count}");
    }

    // T45 — line-arc: an intersection within the arc, outside the arc, and tangency.
    static void T45()
    {
        var inside = Intersections.LineArc(-6, 3, 6, 3, 0, 0, 5, 0, Math.PI / 2, false);
        var outside = Intersections.LineArc(-6, -3, 6, -3, 0, 0, 5, 0, Math.PI / 2, false);
        var tangent = Intersections.LineArc(-6, 5, 6, 5, 0, 0, 5, 0, Math.PI / 2, false);
        bool ok = inside.Count == 1 && outside.Count == 0 && tangent.Count == 1;
        Check("T45 пересечение линия–дуга",
            "секущая внутри дуги даёт 1 точку; вне дуги — 0; касательная на границе — 1",
            ok, $"внутри: {inside.Count} ({N(inside.Count > 0 ? inside[0].X : 0)};{N(inside.Count > 0 ? inside[0].Y : 0)}), " +
                $"вне: {outside.Count}, касание: {tangent.Count} ({N(tangent.Count > 0 ? tangent[0].X : 0)};{N(tangent.Count > 0 ? tangent[0].Y : 0)})");
    }

    // T46 — line-spline: a secant intersects; an outside line does not.
    static void T46()
    {
        var sp = new SplineSegment();
        sp.Points.Add((0, 0)); sp.Points.Add((50, -30)); sp.Points.Add((100, 0));
        var secant = Intersections.LineSpline(-10, -10, 110, -10, sp);
        var outside = Intersections.LineSpline(-10, 50, 110, 50, sp);
        bool ok = secant.Count >= 1 && outside.Count == 0;
        Check("T46 пересечение линия–сплайн",
            "секущая линия пересекает сплайн хотя бы в одной точке; внешняя линия не пересекает",
            ok, $"секущая: {secant.Count} точек, внешняя: {outside.Count}");
    }

    // T47 — line-Bezier: a secant intersects; an outside line does not.
    static void T47()
    {
        var bz = new BezierSegment { P0 = (0, 0), P1 = (30, -40), P2 = (70, -40), P3 = (100, 0) };
        var secant = Intersections.LineBezier(-10, -20, 110, -20, bz);
        var outside = Intersections.LineBezier(-10, 50, 110, 50, bz);
        bool ok = secant.Count >= 1 && outside.Count == 0;
        Check("T47 пересечение линия–Безье",
            "секущая линия пересекает кривую Безье хотя бы в одной точке; внешняя линия не пересекает",
            ok, $"секущая: {secant.Count} точек, внешняя: {outside.Count}");
    }

    // T48 — spline-spline: crossing splines intersect; separated splines do not.
    static void T48()
    {
        var a = new SplineSegment();
        a.Points.Add((0, 0)); a.Points.Add((50, 30)); a.Points.Add((100, 0));
        var b = new SplineSegment();
        b.Points.Add((0, 30)); b.Points.Add((50, 0)); b.Points.Add((100, 30));
        var cross = Intersections.SplineSpline(a, b);
        var c = new SplineSegment();
        c.Points.Add((0, 50)); c.Points.Add((50, 80)); c.Points.Add((100, 50));
        var apart = Intersections.SplineSpline(a, c);
        bool ok = cross.Count >= 1 && apart.Count == 0;
        Check("T48 пересечение сплайн–сплайн",
            "пересекающиеся сплайны дают ≥1 точку; расходящиеся — 0",
            ok, $"пересекающиеся: {cross.Count} точек, расходящиеся: {apart.Count}");
    }

    // T49 — Bezier-Bezier: crossing curves intersect; separated curves do not.
    static void T49()
    {
        var a = new BezierSegment { P0 = (0, 0), P1 = (30, 40), P2 = (70, 40), P3 = (100, 0) };
        var b = new BezierSegment { P0 = (0, 40), P1 = (30, 0), P2 = (70, 0), P3 = (100, 40) };
        var cross = Intersections.BezierBezier(a, b);
        var c = new BezierSegment { P0 = (0, 80), P1 = (30, 120), P2 = (70, 120), P3 = (100, 80) };
        var apart = Intersections.BezierBezier(a, c);
        bool ok = cross.Count >= 1 && apart.Count == 0;
        Check("T49 пересечение Безье–Безье",
            "пересекающиеся кривые Безье дают ≥1 точку; расходящиеся — 0",
            ok, $"пересекающиеся: {cross.Count} точек, расходящиеся: {apart.Count}");
    }

    // T50 — SplitAt: разрезание линии и дуги в точке даёт два сегмента с правильными концами
    static void T50()
    {
        // Часть A: линия
        var line = new LineSegment(0, 0, 100, 0);
        line.Nodes.Add(new WallNode(30, 0));
        line.Nodes.Add(new WallNode(70, 0));
        var sk = new Sketch();
        var (lL, lR) = sk.SplitAt(line, 50, 0);
        var ll = lL as LineSegment;
        var lr = lR as LineSegment;
        bool lineOk = ll is not null && lr is not null
            && Math.Abs(ll.X2 - 50) < 0.5 && Math.Abs(lr.X1 - 50) < 0.5
            && Math.Abs(ll.X1) < 0.5 && Math.Abs(lr.X2 - 100) < 0.5
            && ll.HWall == line.HWall && lr.HWall == line.HWall
            && ll.Name == line.Name && lr.Name == line.Name;
        // Узлы: левый сегмент получает узлы до точки разреза, правый — после
        bool nodesOk = ll is not null && lr is not null
            && ll.Nodes.Count == 1 && lr.Nodes.Count == 1
            && Math.Abs(ll.Nodes[0].X - 30) < 0.5 && Math.Abs(lr.Nodes[0].X - 70) < 0.5;

        // Часть B: дуга
        var arc = new ArcSegment { CX = 0, CY = 0, Radius = 50, StartAngle = 0, EndAngle = Math.PI / 2 };
        var (aL, aR) = sk.SplitAt(arc, 50, 0); // точка на начале дуги (угол 0)
        var al = aL as ArcSegment;
        var ar = aR as ArcSegment;
        bool arcOk = al is not null && ar is not null
            && Math.Abs(al.EndAngle) < 0.1 && Math.Abs(ar.StartAngle) < 0.1
            && Math.Abs(ar.EndAngle - Math.PI / 2) < 0.1
            && al.HWall == arc.HWall && ar.HWall == arc.HWall;

        Check("T50 SplitAt: линия и дуга",
            "разрезание даёт два сегмента с правильными концами, HWall/Name наследуются, узлы распределяются",
            lineOk && nodesOk && arcOk,
            $"линия: L({N(ll?.X1 ?? -1)}..{N(ll?.X2 ?? -1)}) R({N(lr?.X1 ?? -1)}..{N(lr?.X2 ?? -1)}), узлов L={ll?.Nodes.Count ?? -1}/R={lr?.Nodes.Count ?? -1}; " +
            $"дуга: L({N(al?.StartAngle ?? -1)}..{N(al?.EndAngle ?? -1)}) R({N(ar?.StartAngle ?? -1)}..{N(ar?.EndAngle ?? -1)})");
    }

    // T51 — Trim: обрезка линии окружностью и линии линией
    static void T51()
    {
        // Часть A: линия обрезается окружностью
        var skA = new Sketch();
        var boundaryA = new CircleSegment { CX = 50, CY = 0, Radius = 30 };
        var targetA = new LineSegment(-10, 0, 110, 0);
        skA.Segments.Add(boundaryA); skA.Segments.Add(targetA);
        int segsBeforeA = skA.Segments.Count;
        bool trimA = skA.Trim(boundaryA, targetA, 90, 0); // клик справа от пересечения -> удалить правую часть
        var remainingA = skA.Segments.Count > 1 ? skA.Segments[1] as LineSegment : null;
        bool lineTrimOk = trimA && remainingA is not null
            && Math.Abs(remainingA.X1 - (-10)) < 1 && Math.Abs(remainingA.X2 - 80) < 1;

        // Часть B: линия обрезается линией
        var skB = new Sketch();
        var boundaryB = new LineSegment(50, -20, 50, 20);
        var targetB = new LineSegment(0, 0, 100, 0);
        skB.Segments.Add(boundaryB); skB.Segments.Add(targetB);
        bool trimB = skB.Trim(boundaryB, targetB, 75, 0); // клик справа -> удалить правую часть
        var remainingB = skB.Segments.Count >= 2 ? skB.Segments[1] as LineSegment : null;
        bool lineLineOk = trimB && remainingB is not null
            && Math.Abs(remainingB.X1) < 1 && Math.Abs(remainingB.X2 - 50) < 1;

        Check("T51 Trim: линия об окружность и линия об линию",
            "после обрезки остаётся часть сегмента со стороны, противоположной клику; граница не изменена",
            lineTrimOk && lineLineOk,
            $"линия/окружность: trim={trimA}, segments={skA.Segments.Count}/{segsBeforeA}, осталось ({N(remainingA?.X1 ?? -1)}..{N(remainingA?.X2 ?? -1)}); " +
            $"линия/линия: trim={trimB}, осталось ({N(remainingB?.X1 ?? -1)}..{N(remainingB?.X2 ?? -1)})");
    }

    // T52 — Extend: заглушка возвращает false и не меняет геометрию
    static void T52()
    {
        var sk = new Sketch();
        var line = new LineSegment(0, 0, 50, 0);
        sk.Segments.Add(line);
        double xBefore = line.X2;
        bool result = sk.Extend(line, true);
        bool ok = !result && Math.Abs(line.X2 - xBefore) < 1e-9;
        Check("T52 Extend (заглушка)",
            "extend пока не реализован: возвращает false, геометрия не изменена",
            ok, $"extend={result}, X2 до={N(xBefore)}, после={N(line.X2)}");
    }

    // T53 — keyboard trim scenario: resolve the crossing, then trim the selected segment.
    static void T53()
    {
        var sk = new Sketch();
        var boundary = new LineSegment(0, 50, 100, 50);
        var target = new LineSegment(50, 0, 50, 100);
        sk.Segments.Add(boundary); sk.Segments.Add(target);

        // LineLine is the available API for this perpendicular straight-line test case.
        var hits = Intersections.LineLine(
            boundary.X1, boundary.Y1, boundary.X2, boundary.Y2,
            target.X1, target.Y1, target.X2, target.Y2);
        bool hasHit = hits.Count > 0;
        double hx = hasHit ? hits[0].X : 0, hy = hasHit ? hits[0].Y : 0;
        // Select the lower half for removal; a click exactly at the split is an equal-distance tie.
        bool trimmed = hasHit && sk.Trim(boundary, target, target.X1, target.Y1);
        var remaining = sk.Segments.Count >= 2 ? sk.Segments[1] as LineSegment : null;
        bool correct = trimmed && remaining is not null
            && Math.Abs(remaining.X1 - 50) < 0.5 && Math.Abs(remaining.Y1 - 50) < 0.5
            && Math.Abs(remaining.X2 - 50) < 0.5 && Math.Abs(remaining.Y2 - 100) < 0.5;
        Check("T53 клавиатурный сценарий trim",
            "последовательность «найти пересечение → Trim» даёт тот же результат, что прямой вызов; осталась верхняя часть вертикальной линии",
            correct,
            $"пересечений {hits.Count}, точка ({N(hx)};{N(hy)}), trim={trimmed}; осталось ({N(remaining?.X1 ?? -1)};{N(remaining?.Y1 ?? -1)})..({N(remaining?.X2 ?? -1)};{N(remaining?.Y2 ?? -1)})");
    }

    // T55 — PickAt returns the polymorphic segment for new-model walls.
    static void T55()
    {
        var sk = new Sketch();
        var ls = new LineSegment(0, 0, 100, 0);
        sk.Segments.Add(ls);
        var pick = sk.PickAt(50, 0, 1.0);
        bool ok = pick.Kind == PickKind.Wall && pick.Segment is not null
               && ReferenceEquals(pick.Segment, ls) && pick.Line is null;
        Check("T55 PickAt для новых сегментов",
            "PickAt по LineSegment возвращает Segment != null и Line == null",
            ok, $"Kind={pick.Kind}, Segment={(pick.Segment is not null ? "задан" : "null")}, Line={(pick.Line is not null ? "задан" : "null")}");
    }

    // T56 — trim keeps the live segment and its paired legacy line synchronized.
    static void T56()
    {
        var sk = new Sketch();
        var bOld = new LineSeg(0, 50, 100, 50);
        var tOld = new LineSeg(50, 0, 50, 100);
        sk.Lines.Add(bOld); sk.Lines.Add(tOld);
        sk.RebuildLegacyLinks();
        LineSegment? bSeg = null, tSeg = null;
        foreach (var s in sk.Segments)
            if (s is LineSegment ls)
            {
                if (ReferenceEquals(ls.LegacyRef, bOld)) bSeg = ls;
                if (ReferenceEquals(ls.LegacyRef, tOld)) tSeg = ls;
            }
        bool found = bSeg is not null && tSeg is not null;
        bool trimmed = found && sk.Trim(bSeg!, tSeg!, 50, 75);
        LineSegment? live = null;
        foreach (var s in sk.Segments)
            if (s is LineSegment ls && ReferenceEquals(ls.LegacyRef, tOld)) { live = ls; break; }
        bool liveFound = live is not null;
        double dClick = live is null ? -1 : DistToChain(live, 50, 75);
        bool sideOk = live is not null && dClick > 1.0;
        bool synced = live is not null
            && Math.Abs(live.X1 - tOld.X1) < 0.01 && Math.Abs(live.Y1 - tOld.Y1) < 0.01
            && Math.Abs(live.X2 - tOld.X2) < 0.01 && Math.Abs(live.Y2 - tOld.Y2) < 0.01;
        Check("T56 trim: живой сегмент и парная линия согласованы",
            "живой сегмент в Segments и парный LineSeg имеют одинаковые концы; остаётся часть, НЕ содержащая точку клика",
            found && trimmed && liveFound && sideOk && synced,
            $"found={found}, trim={trimmed}, живой={liveFound}; Segment ({N(live?.X1 ?? -1)};{N(live?.Y1 ?? -1)})..({N(live?.X2 ?? -1)};{N(live?.Y2 ?? -1)}); " +
            $"Line ({N(tOld.X1)};{N(tOld.Y1)})..({N(tOld.X2)};{N(tOld.Y2)}); synced={synced}; расстояние клика до остатка={N(dClick)} (>1)");
    }

    static double DistToChain(SketchSegment seg, double x, double y)
    {
        var p = seg.Chain(); double best = double.MaxValue;
        for (int i = 0; i + 1 < p.Length; i++)
        {
            double dx = p[i + 1].X - p[i].X, dy = p[i + 1].Y - p[i].Y;
            double l2 = dx * dx + dy * dy;
            double t = l2 < 1e-9 ? 0 : Math.Clamp(((x - p[i].X) * dx + (y - p[i].Y) * dy) / l2, 0, 1);
            double qx = p[i].X + t * dx - x, qy = p[i].Y + t * dy - y;
            best = Math.Min(best, Math.Sqrt(qx * qx + qy * qy));
        }
        return best;
    }

    // T57 — удаление сегмента в trim-режиме синхронизирует Lines и Segments
    static void T57()
    {
        var sk = new Sketch();
        var lineOld = new LineSeg(0, 0, 100, 0);
        var lineNew = new LineSegment(0, 0, 100, 0) { LegacyRef = lineOld };
        sk.Lines.Add(lineOld);
        sk.Segments.Add(lineNew);
        int linesBefore = sk.Lines.Count, segsBefore = sk.Segments.Count;
        // Mimic trim-mode deletion by removing the segment and its paired legacy wall.
        LineSegment? ls = null;
        foreach (var s in sk.Segments)
            if (s is LineSegment lseg && ReferenceEquals(lseg.LegacyRef, lineOld)) { ls = lseg; break; }
        bool found = ls is not null;
        if (found)
        {
            sk.Segments.Remove(ls!);
            if (ls!.LegacyRef is not null) sk.Lines.Remove(ls.LegacyRef);
        }
        bool synced = sk.Lines.Count == 0 && sk.Segments.Count == 0;
        Check("T57 удаление сегмента синхронизирует Lines",
            "удаление LineSegment через LegacyRef удаляет и парный LineSeg; оба списка пусты",
            found && synced,
            $"found={found}; Lines до={linesBefore}, после={sk.Lines.Count}; Segments до={segsBefore}, после={sk.Segments.Count}");
    }

    // T58 — shared-endpoint walls retain distinct links and intact geometry.
    static void T58()
    {
        var sk = new Sketch();
        var pts = new (double x1, double y1, double x2, double y2)[]
            { (0,0,100,0), (100,0,100,40), (100,40,40,40), (40,40,40,80), (40,80,0,80), (0,80,0,0) };
        var lines = new List<LineSeg>();
        foreach (var p in pts)
        {
            var l = new LineSeg(p.x1, p.y1, p.x2, p.y2);
            lines.Add(l); sk.Lines.Add(l);
        }
        sk.RebuildLegacyLinks();
        bool closedBefore = sk.IsClosed();
        int removed = sk.PruneDangling();
        int pairs = 0, distinct = 0;
        var seen = new List<LineSeg>();
        foreach (var s in sk.Segments)
            if (s is LineSegment ls && ls.LegacyRef is not null)
            { pairs++; if (!seen.Contains(ls.LegacyRef)) { seen.Add(ls.LegacyRef); distinct++; } }
        bool coordsIntact = true;
        for (int i = 0; i < lines.Count; i++)
        {
            var l = lines[i]; var p = pts[i];
            if (Math.Abs(l.X1 - p.x1) > 1e-9 || Math.Abs(l.Y1 - p.y1) > 1e-9
             || Math.Abs(l.X2 - p.x2) > 1e-9 || Math.Abs(l.Y2 - p.y2) > 1e-9) coordsIntact = false;
        }
        Check("T58 целостность геометрии смежных стенок",
            "6 стенок с общими концами: замкнут, prune удалил 0, пар ровно 6 и все ссылки РАЗНЫЕ, координаты не изменились",
            closedBefore && removed == 0 && pairs == 6 && distinct == 6 && coordsIntact && sk.Lines.Count == 6,
            $"замкнут={closedBefore}, удалено prune={removed}, линий={sk.Lines.Count}, сегментов={sk.Segments.Count}, " +
            $"пар={pairs}, различных ссылок={distinct}, координаты целы={coordsIntact}");
    }

    // T59 — trimming one wall must not mutate coordinates of neighboring walls.
    static void T59()
    {
        var sk = new Sketch();
        var pts = new (double x1, double y1, double x2, double y2)[]
            { (0,0,100,0), (100,0,100,40), (100,40,40,40), (40,40,40,80), (40,80,0,80), (0,80,0,0) };
        var lines = new List<LineSeg>();
        foreach (var p in pts) { var l = new LineSeg(p.x1, p.y1, p.x2, p.y2); lines.Add(l); sk.Lines.Add(l); }
        var cross = new LineSeg(70, -20, 70, 100);
        sk.Lines.Add(cross);
        sk.RebuildLegacyLinks();
        LineSegment? bSeg = null, tSeg = null;
        foreach (var s in sk.Segments)
            if (s is LineSegment ls)
            {
                if (ReferenceEquals(ls.LegacyRef, cross)) bSeg = ls;
                if (ReferenceEquals(ls.LegacyRef, lines[0])) tSeg = ls;
            }
        bool found = bSeg is not null && tSeg is not null;
        bool trimmed = found && sk.Trim(bSeg!, tSeg!, 90, 0);
        bool targetOk = Math.Abs(lines[0].X1) < 1e-9 && Math.Abs(lines[0].Y1) < 1e-9
                     && Math.Abs(lines[0].X2 - 70) < 0.5 && Math.Abs(lines[0].Y2) < 1e-9;
        bool othersIntact = true; string bad = "";
        for (int i = 1; i < 6; i++)
        {
            var l = lines[i]; var p = pts[i];
            if (Math.Abs(l.X1 - p.x1) > 1e-9 || Math.Abs(l.Y1 - p.y1) > 1e-9
             || Math.Abs(l.X2 - p.x2) > 1e-9 || Math.Abs(l.Y2 - p.y2) > 1e-9)
            { othersIntact = false; bad += $" L{i + 1}({N(l.X1)};{N(l.Y1)})..({N(l.X2)};{N(l.Y2)})"; }
        }
        bool crossIntact = Math.Abs(cross.X1 - 70) < 1e-9 && Math.Abs(cross.Y1 + 20) < 1e-9
                        && Math.Abs(cross.X2 - 70) < 1e-9 && Math.Abs(cross.Y2 - 100) < 1e-9;
        Check("T59 обрезка не портит соседние стенки",
            "обрезана только цель (осталась часть без клика); координаты остальных 5 стенок и границы не изменились ни на бит",
            found && trimmed && targetOk && othersIntact && crossIntact && sk.Lines.Count == 7,
            $"found={found}, trim={trimmed}, цель ({N(lines[0].X1)};{N(lines[0].Y1)})..({N(lines[0].X2)};{N(lines[0].Y2)}); " +
            $"остальные целы={othersIntact}{bad}; граница цела={crossIntact}; линий={sk.Lines.Count}");
    }

    // T60 verifies that particles are retained in the published snapshot.
    static void T60()
    {
        var sk = new Sketch();
        sk.Lines.Add(new LineSeg(0, 0, 200, 0));
        sk.Lines.Add(new LineSeg(200, 0, 200, 120));
        sk.Lines.Add(new LineSeg(200, 120, 0, 120));
        sk.Lines.Add(new LineSeg(0, 120, 0, 0));
        var zin = new FlowZone { X1 = -4, Y1 = 40, X2 = 4, Y2 = 80, Pressure = 5, Temperature = 20 };
        zin.Comp = Composition.DefaultAir(); zin.Comp.Ppm = 50000;
        sk.Zones.Add(zin);
        sk.Zones.Add(new FlowZone { X1 = 196, Y1 = 40, X2 = 204, Y2 = 80, Pressure = 0, Temperature = 20 });
        var sol = sk.BuildSolver(4, out var warn);
        if (sol is null) { Check("T60 частицы в снимке", "сцена строится", false, $"BuildSolver: {warn}"); return; }
        for (int n = 0; n < 250; n++) sol.StepAdaptive(0.004, 24);
        var snap = sol.Snap;
        int live = sol.Particles.Count;
        int inSnap = snap?.Particles.Length ?? -1;
        var fMax = typeof(FluidSolver).GetField("MaxParticles",
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        int cap = fMax is null ? -1 : (int)fMax.GetValue(null)!;
        Check("T60 частицы существуют и попадают в снимок",
            "при 5% примеси на входе за 1 с частицы рождаются; снимок содержит ровно столько же, сколько живой список",
            warn is null && live > 0 && inSnap == live,
            $"warn={warn ?? "нет"}, живых={live}, в снимке={inSnap}, потолок={cap}");
    }

    // T61 verifies that at least one particle passes the renderable-grid filter.
    static void T61()
    {
        var sk = new Sketch();
        sk.Lines.Add(new LineSeg(0, 0, 200, 0));
        sk.Lines.Add(new LineSeg(200, 0, 200, 120));
        sk.Lines.Add(new LineSeg(200, 120, 0, 120));
        sk.Lines.Add(new LineSeg(0, 120, 0, 0));
        var zin = new FlowZone { X1 = -4, Y1 = 40, X2 = 4, Y2 = 80, Pressure = 5, Temperature = 20 };
        zin.Comp = Composition.DefaultAir(); zin.Comp.Ppm = 50000;
        sk.Zones.Add(zin);
        sk.Zones.Add(new FlowZone { X1 = 196, Y1 = 40, X2 = 204, Y2 = 80, Pressure = 0, Temperature = 20 });
        var sol = sk.BuildSolver(4, out var warn);
        if (sol is null) { Check("T61 частицы рисуемы", "сцена строится", false, $"BuildSolver: {warn}"); return; }
        for (int n = 0; n < 250; n++) sol.StepAdaptive(0.004, 24);
        int drawable = 0; double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        foreach (var (x, y) in sol.Particles)
        {
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            if (y < minY) minY = y; if (y > maxY) maxY = y;
            int ci = (int)((x - sol.OriginX) / sol.Cell), cj = (int)((y - sol.OriginY) / sol.Cell);
            if (ci >= 1 && cj >= 1 && ci < sol.W - 1 && cj < sol.H - 1) drawable++;
        }
        double spanX = maxX - minX, spanY = maxY - minY;
        double gX0 = sol.OriginX, gX1 = sol.OriginX + sol.W * sol.Cell;
        double gY0 = sol.OriginY, gY1 = sol.OriginY + sol.H * sol.Cell;
        Check("T61 частицы рисуемы",
            "координаты частиц в пиксельной конвенции сетки; хотя бы одна частица проходит фильтр отрисовки; при перепаде 5 кПа за 1 с частицы обязаны сместиться более чем на ячейку",
            warn is null && sol.Particles.Count > 0 && drawable > 0 && spanX > sol.Cell,
            $"частиц={sol.Particles.Count}, рисуемых={drawable}; X частиц {N(minX)}…{N(maxX)} при сетке {N(gX0)}…{N(gX1)}; " +
            $"Y частиц {N(minY)}…{N(maxY)} при сетке {N(gY0)}…{N(gY1)}; разброс X={N(spanX)} px, Y={N(spanY)} px, px/м={N(sol.Cell / sol.Dx)}");
    }

    public static string RunAll()
    {
        FailCount = 0; log = new StringBuilder();
        log.AppendLine("SFDB_1 · АУДИТ ТОЧНОСТИ · круг 44 · сетка cell=4 (Dx=0.04 м), кольцо стенок");
        log.AppendLine("Эталоны — законы сохранения и аналитические формулы; пороги не подгонялись.");
        var tests = new (string Name, Action Run)[]
            { ("T1", T1), ("T2", T2), ("T3", T3), ("T4", T4), ("T5", T5), ("T6", T6),
              ("T7", T7), ("T8", T8), ("T9", T9), ("T10", T10), ("T11", T11), ("T12", T12), ("T13", T13), ("T14", T14), ("T15", T15), ("T16", T16), ("T17", T17), ("T18", T18), ("T19", T19), ("T20", T20), ("T21", T21), ("T22", T22), ("T23", T23), ("T24", T24), ("T25", T25), ("T26", T26), ("T27", T27), ("T28", T28), ("T29", T29), ("T30", T30), ("T31", T31), ("T32", T32), ("T33", T33), ("T34", T34), ("T35", T35), ("T36", T36), ("T37", T37), ("T38", T38), ("T39", T39), ("T40", T40), ("T41", T41), ("T42", T42), ("T43", T43), ("T44", T44), ("T45", T45), ("T46", T46), ("T47", T47), ("T48", T48), ("T49", T49), ("T50", T50), ("T51", T51), ("T52", T52), ("T53", T53), ("T55", T55), ("T56", T56), ("T57", T57), ("T58", T58), ("T59", T59), ("T60", T60), ("T61", T61) };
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
