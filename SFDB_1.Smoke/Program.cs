using SFDB_1.Fluid;

int fail = 0;
void Check(bool cond, string msg)
{
    if (!cond) { Console.WriteLine($"  FAIL: {msg}"); fail++; }
}
void Run(FluidSolver s, double seconds, int stepLimit = 2000)
{
    for (int it = 0; it < stepLimit && s.SimTime < seconds; it++)
        s.StepAdaptive(0.004, 24);
}
bool HasNaN(FluidSolver s) =>
    s.U.Any(float.IsNaN) || s.V.Any(float.IsNaN) || s.P.Any(float.IsNaN)
    || s.T.Any(float.IsNaN) || s.Rho.Any(float.IsNaN)
    || s.F.Any(f => f.Any(float.IsNaN));

const int CELL = 4;

// ============ ЭКЗАМЕН 1: сопло (регресс) + валидация контура ============
Console.WriteLine("== ЭКЗАМЕН 1: сопло, валидация ==");
var nozzle = new List<(double x1, double y1, double x2, double y2)>
{
    (100, 100, 400, 160), (400, 160, 500, 160), (500, 160, 500, 240),
    (500, 240, 400, 240), (400, 240, 100, 300), (100, 300, 100, 100),
};
Sketch Nozzle(bool closed)
{
    var sk = new Sketch();
    for (int i = 0; i < (closed ? nozzle.Count : nozzle.Count - 1); i++)
        sk.Lines.Add(new LineSeg(nozzle[i].x1, nozzle[i].y1, nozzle[i].x2, nozzle[i].y2));
    sk.Zones.Add(new FlowZone { X1 = 85, Y1 = 100, X2 = 115, Y2 = 300, Pressure = 2.25 });
    sk.Zones.Add(new FlowZone { X1 = 485, Y1 = 160, X2 = 515, Y2 = 240, Pressure = 0.1 });
    return sk;
}
var skOpen = Nozzle(false);
var s1 = skOpen.BuildSolver(CELL, out var warn1);
Check(!skOpen.IsClosed() && s1 is null && warn1 is not null, "незамкнутый контур не отловлен");
var solN = Nozzle(true).BuildSolver(CELL, out var warnN)!;
Run(solN, 0.4);
Console.WriteLine($"[сопло] t={solN.SimTime:F3}с Umax={solN.MaxSpeed:F2}м/с p=[{solN.P.Min()/1000:F3}..{solN.P.Max()/1000:F3}]кПа imb={solN.MassImbalance:E2} div={solN.MaxDivergence:E2} NaN={HasNaN(solN)}");
Check(!HasNaN(solN) && solN.MaxSpeed > 5, "сопло: нет устойчивого течения");
Check(solN.MassIn > 1e-5 && Math.Abs(solN.MassImbalance) < 0.05 * solN.MassIn + 1e-4, "сопло: баланс массы нарушен");

// ============ ЭКЗАМЕН 2: змеевик, все виды отображения ============
Console.WriteLine("== ЭКЗАМЕН 2: змеевик, все виды отображения ==");
var serpLines = new List<(double x1, double y1, double x2, double y2)>
{
    (100, 120, 600, 120), (600, 120, 600, 400), (600, 400, 100, 400), (100, 400, 100, 120),
    (100, 160, 560, 160), (560, 160, 560, 240), (560, 240, 100, 240),
    (140, 280, 600, 280), (140, 280, 140, 360), (140, 360, 600, 360),
};
Sketch Serp()
{
    var sk = new Sketch();
    foreach (var (x1, y1, x2, y2) in serpLines) sk.Lines.Add(new LineSeg(x1, y1, x2, y2));
    var zin = new FlowZone { X1 = 85, Y1 = 125, X2 = 110, Y2 = 155, Pressure = 2.25, Temperature = 60 };
    zin.Comp.Percents[0] = 0; zin.Comp.Percents[2] = 100; zin.Comp.Ppm = 500;   // метан 100% + мехпримеси
    sk.Zones.Add(zin);
    sk.Zones.Add(new FlowZone { X1 = 590, Y1 = 365, X2 = 615, Y2 = 395, Pressure = 0.1 });
    return sk;
}
var skS = Serp();
Check(skS.IsClosed(), "змеевик не замкнут");
var solS = skS.BuildSolver(CELL, out var warnS)!;
Check(solS.ZoneSpecs.Count == 2 && solS.ZoneSpecs[0].Cells.Count > 0 && solS.ZoneSpecs[1].Cells.Count > 0,
    $"порты змейки не открыты: {warnS}");
Run(solS, 0.6);
double Pm(int y0, int y1)
{
    double sum = 0; int n = 0;
    for (int j = (int)((y0 - solS.OriginY) / CELL); j < (int)((y1 - solS.OriginY) / CELL); j++)
        for (int i = 0; i < solS.W; i++)
        { int k = j * solS.W + i; if (solS.Solid[k] == 0) { sum += solS.P[k]; n++; } }
    return sum / Math.Max(1, n) / 1000;
}
double pIn = Pm(125, 155), pMid = Pm(245, 275), pOut = Pm(365, 395);
float ch4Far = 0;
for (int j = 0; j < solS.H; j++)
    for (int i = solS.W / 2; i < solS.W; i++) ch4Far = Math.Max(ch4Far, solS.F[2][j * solS.W + i]);
float tMin = float.MaxValue, tMax = float.MinValue;
for (int k = 0; k < solS.W * solS.H; k++) if (solS.Solid[k] == 0) { tMin = Math.Min(tMin, solS.T[k]); tMax = Math.Max(tMax, solS.T[k]); }
Console.WriteLine($"[змеевик] t={solS.SimTime:F3}с Umax={solS.MaxSpeed:F2}м/с p: {pIn:F3} → {pMid:F3} → {pOut:F3} кПа");
Console.WriteLine($"[змеевик] CH4(прав.половина)={ch4Far:F3} T=[{tMin:F1}..{tMax:F1}]°C imb={solS.MassImbalance:E2} div={solS.MaxDivergence:E2} частиц={solS.Particles.Count} NaN={HasNaN(solS)}");
Check(!HasNaN(solS), "NaN в полях");
Check(pIn > pMid + 0.1 && pMid > pOut + 0.1, "давление не падает монотонно вдоль змеевика");
Check(ch4Far > 0.5, "метан не доходит до правой половины");
Check(tMin > 15 && tMax < 65, "температура вне физичных пределов");
Check(solS.MassIn > 1e-5 && Math.Abs(solS.MassImbalance) < 0.06 * solS.MassIn + 1e-4, "баланс массы змеевика нарушен");
Check(solS.MaxDivergence < 1e-3, "дивергенция скорости велика");
Check(solS.Particles.Count > 0, "частицы мехпримесей не генерируются из ppm");

// ============ ЭКЗАМЕН 3: смешение, теплоёмкости, теплопотери, правило давлений ============
Console.WriteLine("== ЭКЗАМЕН 3: смешение, теплопотери, валидация ==");
var mixLines = new List<(double x1, double y1, double x2, double y2)>
{
    (100, 100, 500, 100), (500, 100, 500, 180), (500, 180, 100, 180), (100, 180, 100, 100),
};
Sketch Mix()
{
    var sk = new Sketch();
    foreach (var (x1, y1, x2, y2) in mixLines) sk.Lines.Add(new LineSeg(x1, y1, x2, y2));
    // однофазная газовая смесь (гомогенная модель): горячий воздух + холодный метан
    var hot = new FlowZone { X1 = 85, Y1 = 105, X2 = 110, Y2 = 135, Pressure = 2.25, Temperature = 80 };
    hot.Comp.Percents[0] = 100;                             // воздух
    var cold = new FlowZone { X1 = 85, Y1 = 145, X2 = 110, Y2 = 175, Pressure = 2.25, Temperature = 20 };
    cold.Comp.Percents[0] = 0; cold.Comp.Percents[2] = 100; // метан
    sk.Zones.Add(hot); sk.Zones.Add(cold);
    sk.Zones.Add(new FlowZone { X1 = 485, Y1 = 105, X2 = 515, Y2 = 175, Pressure = 0.1 });
    return sk;
}
// «вход/выход» больше не различаются: порт сам становится источником/стоком по знаку перепада.
// Правило «вывод ниже ввода» снято: контур без портов отклоняется, равные давления — лишь примечание.
var skNoPort = Mix(); skNoPort.Zones.Clear();
Check(skNoPort.BuildSolver(CELL, out var warnNoPort) is null && warnNoPort is not null, "контур без портов не отловлен");
var skEqP = Mix();
foreach (var z in skEqP.Zones) z.Pressure = 1.0;
var solEqP = skEqP.BuildSolver(CELL, out var warnEqP);
Check(solEqP is not null && skEqP.LastNote is not null, $"равные давления портов не отмечены примечанием: {warnEqP}");
var sM = Mix().BuildSolver(CELL, out _)!;
Run(sM, 0.6);
int mi = (int)((400 - sM.OriginX) / CELL), mj = (int)((140 - sM.OriginY) / CELL), mk = mj * sM.W + mi;
double tMix = sM.T[mk], ch4Mix = sM.F[2][mk];
// Cp_воздуха=1005, Cp_метана=2220 → T_mix = Σṁ·Cp·T / Σṁ·Cp ≈ 45 °C, доля метана ≈ 0.5
Console.WriteLine($"[смешение] T={tMix:F1}°C, метан={ch4Mix:F2}, imb={sM.MassImbalance:E2}");
Check(!HasNaN(sM), "NaN в смешении");
Check(tMix > 30 && tMix < 72, $"температура смешения вне диапазона: {tMix:F1}");
Check(ch4Mix > 0.1 && ch4Mix < 0.9, $"доля метана вне диапазона: {ch4Mix:F2}");

double WallMeanT(FluidSolver s)
{
    double sum = 0; int n = 0;
    for (int j = 1; j < s.H - 1; j++)
        for (int i = 1; i < s.W - 1; i++)
        {
            int k = j * s.W + i;
            if (s.Solid[k] != 0) continue;
            int walls = (s.Solid[k - 1] != 0 ? 1 : 0) + (s.Solid[k + 1] != 0 ? 1 : 0)
                      + (s.Solid[k - s.W] != 0 ? 1 : 0) + (s.Solid[k + s.W] != 0 ? 1 : 0);
            if (walls > 0) { sum += s.T[k]; n++; }
        }
    return sum / Math.Max(1, n);
}
// теплообмен через стенки: по умолчанию h = 0,1 Вт/(м²·К) и T = 20 °C (почти адиабата),
// пользователь задаёт параметры у конкретной линии (HWall/TWall)
var skH = Mix();
foreach (var l in skH.Lines) { l.HWall = 50; l.TWall = 20; }
var sH = skH.BuildSolver(CELL, out _)!;
Run(sH, 0.6);
double wbBase = WallMeanT(sM), wbLoss = WallMeanT(sH);
Console.WriteLine($"[теплообмен] у стенок: база(h=0,1)={wbBase:F1}°C → h=50={wbLoss:F1}°C, поток={sH.WallHeatWatts:F1} Вт (база {sM.WallHeatWatts:F1} Вт)");
Check(!HasNaN(sH), "NaN при теплообмене через стенку");
Check(wbLoss < wbBase - 0.5 && sH.WallHeatWatts > 0, "теплообмен через стенку не работает");
Check(sM.WallHeatWatts < sH.WallHeatWatts, "стенка по умолчанию (h=0,1) должна быть почти адиабатической");

// ============ ЭКЗАМЕН 4: эталонные тесты (закон Пуазейля/Дарси, сходимость) ============
Console.WriteLine("== ЭКЗАМЕН 4: эталонная гидродинамика ==");
FluidSolver Channel(double inletP, int cell)
{
    var sk = new Sketch();
    sk.Lines.Add(new LineSeg(100, 100, 500, 100));
    sk.Lines.Add(new LineSeg(500, 100, 500, 180));
    sk.Lines.Add(new LineSeg(500, 180, 100, 180));
    sk.Lines.Add(new LineSeg(100, 180, 100, 100));
    sk.Zones.Add(new FlowZone { X1 = 85, Y1 = 105, X2 = 110, Y2 = 175, Pressure = inletP });
    sk.Zones.Add(new FlowZone { X1 = 490, Y1 = 105, X2 = 515, Y2 = 175, Pressure = 0.1 });
    return sk.BuildSolver(cell, out _)!;
}
double MeanU(FluidSolver s)
{
    double sum = 0; int n = 0;
    for (int k = 0; k < s.W * s.H; k++) if (s.Solid[k] == 0) { sum += s.CU[k]; n++; }
    return sum / Math.Max(1, n);
}
var chLow = Channel(0.6, CELL); Run(chLow, 0.5);
var chHi = Channel(2.25, CELL); Run(chHi, 0.5);
double uLow = MeanU(chLow), uHi = MeanU(chHi);
double ratio = uHi / Math.Max(1e-6, uLow);
Console.WriteLine($"[Дарси] |U|(0.6кПа)={uLow:F2} → |U|(2.25кПа)={uHi:F2} м/с, отношение={ratio:F2} (√3,75≈1.94)");
Check(ratio > 1.5 && ratio < 2.4, $"скорость не масштабируется как √ΔP: {ratio:F2}");
Check(!HasNaN(chHi) && chHi.MaxDivergence < 1e-3, "канал: дивергенция/NaN");
Check(Math.Abs(chHi.MassImbalance) < 0.05 * chHi.MassIn + 1e-4, "канал: баланс массы");
// сходимость по сетке: 4 px против 8 px
var chCoarse = Channel(2.25, 8); Run(chCoarse, 0.5);
double uCoarse = MeanU(chCoarse);
Console.WriteLine($"[сходимость] сетка 4px={uHi:F2}, 8px={uCoarse:F2} м/с, разница={Math.Abs(uHi-uCoarse)/Math.Max(1,uHi)*100:F1}%");
Check(Math.Abs(uHi - uCoarse) / Math.Max(1, uHi) < 0.3, "нет сходимости по сетке");

// ============ ЭКЗАМЕН 5: арматура (задвижка) и warm-start переключения ============
Console.WriteLine("== ЭКЗАМЕН 5: арматура и warm-start ==");
Sketch GateSketch(double inletP, bool open)
{
    var sk = new Sketch();
    sk.Lines.Add(new LineSeg(100, 100, 500, 100));
    sk.Lines.Add(new LineSeg(500, 100, 500, 180));
    sk.Lines.Add(new LineSeg(500, 180, 100, 180));
    sk.Lines.Add(new LineSeg(100, 180, 100, 100));
    sk.Zones.Add(new FlowZone { X1 = 85, Y1 = 105, X2 = 110, Y2 = 175, Pressure = inletP });
    sk.Zones.Add(new FlowZone { X1 = 490, Y1 = 105, X2 = 515, Y2 = 175, Pressure = 0.1 });
    sk.Gates.Add(new Gate { X1 = 300, Y1 = 100, X2 = 300, Y2 = 180, IsOpen = open });
    return sk;
}
var skG = GateSketch(2.25, open: false);
var gClosed = skG.BuildSolver(CELL, out _)!;
Run(gClosed, 0.5);
double uClosedGate = MeanU(gClosed);
Console.WriteLine($"[арматура] закрыта: |U|={uClosedGate:F2} м/с");
Check(uClosedGate < 0.2, $"закрытая арматура не перекрывает канал: {uClosedGate:F2}");
Check(!HasNaN(gClosed), "арматура: NaN в полях");
// открываем задвижку на ходу (warm-start, поля не сбрасываются)
skG.Gates[0].IsOpen = true;
bool applied = skG.TryApplyBoundary(gClosed, out var wGate);
Check(applied, "warm-start: TryApplyBoundary не применился: " + wGate);
Run(gClosed, gClosed.SimTime + 0.5);   // Run сравнивает SimTime с абсолютным временем
double uOpenGate = MeanU(gClosed);
Console.WriteLine($"[арматура] открыта (warm-start): |U|={uOpenGate:F2} м/с");
Check(uOpenGate > 1.0, $"открытая арматура не пропускает поток: {uOpenGate:F2}");
Check(!HasNaN(gClosed) && Math.Abs(gClosed.MassImbalance) < 0.05 * Math.Max(1e-6, gClosed.MassIn) + 1e-4,
    "арматура: баланс массы после переключения");
// заглушка порта на ходу
skG.Zones[1].IsOpen = false;
bool plugOk = skG.TryApplyBoundary(gClosed, out var wPlug);
Check(plugOk, "заглушка порта: переключение не применилось: " + wPlug);
double mPlug = gClosed.ZoneSignedMassFlow(gClosed.ZoneSpecs[1]);
Check(Math.Abs(mPlug) < 1e-9, $"заглушённый порт пропускает массу: {mPlug:E2}");
// все порты закрыты — тумблер должен отказать (задача Неймана вырождена)
skG.Zones[0].IsOpen = false;
bool plugAll = skG.TryApplyBoundary(gClosed, out var wAll);
Check(!plugAll && wAll is not null, "все порты закрыты — нужно сообщение, а не расчёт");
Console.WriteLine($"[порт] заглушка: применено={plugOk}; все закрыты → отказ: {wAll}");

// ============ ЭКЗАМЕН 6: термодинамика (EOS Пенга–Робинсона, c, γ, h↔T) ============
Console.WriteLine("== ЭКЗАМЕН 6: термодинамика ==");
double[] airY = Composition.DefaultAir().MassFractions();
double rhoAir = Thermo.Density(airY, Components.Atmosphere, 20);
Console.WriteLine($"[EOS] воздух 20 °C, 1 атм: ρ={rhoAir:F4} кг/м³ (идеальный газ 1,2041)");
Check(Math.Abs(rhoAir - 1.2041) < 0.02, $"плотность воздуха по EOS: {rhoAir:F4}");
double[] ch4Y = new double[Components.Count]; ch4Y[2] = 1;
double rhoMeth = Thermo.Density(ch4Y, 5.0e6, 26.85);
double rhoMethId = 5.0e6 / (Components.RUniversal / 0.01604 * 300.0);
Console.WriteLine($"[EOS] метан 50 бар, 300 K: ρ={rhoMeth:F2} кг/м³, идеальный газ {rhoMethId:F2}, Z={rhoMethId / rhoMeth:F3}");
Check(rhoMeth > 1.03 * rhoMethId && rhoMeth < 1.20 * rhoMethId,
    $"PR-сжимаемость метана (Z<1 → плотность выше идеальной): {rhoMeth:F2}");
double cAir = Thermo.SoundSpeed(airY, Components.Atmosphere, 20);
double gAir = Thermo.Gamma(airY, 20);
Console.WriteLine($"[звук] воздух 20 °C: c={cAir:F1} м/с, γ={gAir:F3}");
Check(Math.Abs(cAir - 343) < 7, $"скорость звука в воздухе: {cAir:F1}");
Check(Math.Abs(gAir - 1.4) < 0.02, $"показатель адиабаты воздуха: {gAir:F3}");
double tBack = Thermo.Temperature(airY, Thermo.Enthalpy(airY, 137.5));
Check(Math.Abs(tBack - 137.5) < 0.3, $"обратный переход h→T: {tBack:F2}");
double c500 = Thermo.SoundSpeed(airY, Components.Atmosphere + 500 * Components.KPaPerAti * 1000, 20);
Console.WriteLine($"[500 ати] воздух: c={c500:F1} м/с (давление не делает поток трансзвуковым)");
Check(c500 > 200 && c500 < 700, $"скорость звука при 500 ати: {c500:F1}");

// ============ ЭКЗАМЕН 7: теплообмен через внутреннюю стенку (4 мм стали) ============
Console.WriteLine("== ЭКЗАМЕН 7: внутренняя стенка ==");
Sketch Twin()
{
    var sk = new Sketch();
    sk.Lines.Add(new LineSeg(100, 100, 500, 100));
    sk.Lines.Add(new LineSeg(500, 100, 500, 360));
    sk.Lines.Add(new LineSeg(500, 360, 100, 360));
    sk.Lines.Add(new LineSeg(100, 360, 100, 100));
    sk.Lines.Add(new LineSeg(100, 230, 500, 230));   // общая стенка двух каналов
    sk.Zones.Add(new FlowZone { X1 = 85, Y1 = 105, X2 = 110, Y2 = 225, Pressure = 2.25, Temperature = 200 });
    sk.Zones.Add(new FlowZone { X1 = 490, Y1 = 105, X2 = 515, Y2 = 225, Pressure = 0.1 });
    sk.Zones.Add(new FlowZone { X1 = 85, Y1 = 235, X2 = 110, Y2 = 355, Pressure = 2.25, Temperature = 20 });
    sk.Zones.Add(new FlowZone { X1 = 490, Y1 = 235, X2 = 515, Y2 = 355, Pressure = 0.1 });
    return sk;
}
var skT = Twin();
var sT = skT.BuildSolver(CELL, out var wT)!;
Run(sT, 0.6);
double tColdMax = 0, tHotMin = 999;
for (int j = 0; j < sT.H; j++)
    for (int i = 0; i < sT.W; i++)
    {
        int k = j * sT.W + i;
        if (sT.Solid[k] != 0) continue;
        double wy = sT.OriginY + (j + 0.5) * CELL;
        if (wy > 236 && wy < 356) tColdMax = Math.Max(tColdMax, sT.T[k]);
        else if (wy > 104 && wy < 224) tHotMin = Math.Min(tHotMin, sT.T[k]);
    }
Console.WriteLine($"[внутренняя стенка] холодный канал: max T={tColdMax:F2}°C (вход 20); горячий: min T={tHotMin:F1}°C (вход 200); поток через стенки={sT.WallHeatWatts:F0} Вт, замечание={wT}");
Check(!HasNaN(sT), "NaN при теплообмене через внутреннюю стенку");
Check(sT.WallHeatWatts > 0, "внутренняя стенка не передаёт тепло");
Check(tColdMax > 20.05, $"холодный канал не нагрелся через стенку: {tColdMax:F2}°C");
Check(tHotMin > 150 && tHotMin < 199.5, $"температура горячего канала ушла из ожидаемого диапазона: {tHotMin:F1}°C");

Console.WriteLine(fail == 0 ? "EXAM 1+2+3+4+5+6+7 OK" : $"EXAMS FAILED: {fail}");
return fail == 0 ? 0 : 1;
