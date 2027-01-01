namespace SFDB_1.Fluid;

/// <summary>
/// Термодинамика смеси по компонентам (индексы — как в Components.All):
/// EOS Пенга–Робинсона для газовой части, сжимаемость жидкостей и твёрдых фаз,
/// Cp(T), удельная энтальпия h(T), показатель адиабаты γ, скорость звука (правило Вуда),
/// число Маха, вязкость Сазерленда.
/// Область применимости — низкий Мах (Ma ≤ 0.3): перенос без волн давления.
/// </summary>
public static class Thermo
{
    public const double T0C = 20.0;           // опорная температура, °C
    public const double MachWarn = 0.3;       // порог «сжимаемость существенна»

    // критические параметры газов: Tc [K], Pc [Па], ацентриситет ω, константа Сазерленда S [K]
    static readonly double[] Tc = { 132.5, 647.1, 190.56, 126.2, 33.19, 700, 800, 1200 };
    static readonly double[] Pc = { 3.77e6, 22.06e6, 4.60e6, 3.39e6, 1.30e6, 1.0e6, 1.0e6, 1.0e6 };
    static readonly double[] Omega = { 0.035, 0.344, 0.0115, 0.0372, -0.216, 0.45, 0.5, 0.0 };
    static readonly double[] Sue = { 110.0, 800.0, 164.0, 107.0, 72.0, 0, 0, 0 };

    // теплоёмкость: cp(T) = A + B·T + C·T² [Дж/(кг·К)], T в кельвинах (для воды/топлив — const)
    static readonly double[] Ap = { 990.0, 4182.0, 2110.0, 1010.0, 14200.0, 2100.0, 2000.0, 800.0 };
    static readonly double[] Bp = { 0.005, 0.0, 0.5, 0.005, 0.5, 0.0, 0.0, 0.0 };
    static readonly double[] Cp2 = { 1.5e-4, 0.0, 1.6e-4, 1.4e-4, 0.0, 0.0, 0.0, 0.0 };

    // объёмный модуль упругости [Па] и тепловое расширение [1/К] (жидкости/твёрдые; у газов не используются)
    static readonly double[] Bulk = { 1.4e5, 2.2e9, 2.0e6, 1.4e5, 2.0e6, 1.4e9, 1.4e9, 3.0e10 };
    static readonly double[] Beta = { 0.0, 2.1e-4, 0.0, 0.0, 0.0, 8.0e-4, 7.0e-4, 5.0e-5 };

    public static bool IsGas(int i) => Components.All[i].Phase == ComponentPhase.Gas;

    /// <summary>Массовая теплоёмкость компонента при tC [°C].</summary>
    public static double CpI(int i, double tC)
    {
        double T = tC + Components.Kelvin0;
        return Math.Max(100.0, Ap[i] + Bp[i] * T + Cp2[i] * T * T);
    }

    public static double Cp(double[] y, double tC)
    {
        double cp = 0;
        for (int i = 0; i < Components.Count; i++) cp += Math.Max(0, y[i]) * CpI(i, tC);
        return Math.Max(300.0, cp);
    }

    /// <summary>Удельная энтальпия смеси [Дж/кг] относительно 0 °C.</summary>
    public static double Enthalpy(double[] y, double tC)
    {
        double h = 0, ta = Components.Kelvin0, tb = tC + Components.Kelvin0;
        for (int i = 0; i < Components.Count; i++)
        {
            double yi = Math.Max(0, y[i]);
            if (yi < 1e-12) continue;
            double A = Ap[i], B = Bp[i], C = Cp2[i];
            h += yi * (A * (tb - ta) + 0.5 * B * (tb * tb - ta * ta) + C / 3.0 * (tb * tb * tb - ta * ta * ta));
        }
        return h;
    }

    public static double Temperature(double[] y, double hSpec) => Temperature(y, hSpec, 20.0, 8);

    /// <summary>Восстановление T по удельной энтальпии. Ньютон с защитой скобки: h(T) выпукла,
    /// поэтому шаг слева от корня забрасывает вправо; при вылете за локализованный интервал
    /// берётся его середина. iters — ПРЕДЕЛ итераций, выход по достижении tolT [K].
    /// Диапазон [-200;3000] — область применимости корреляций cp(T), не физический ограничитель.</summary>
    public static double Temperature(double[] y, double hSpec, double tGuess, int iters, double tolT = 0.01)
    {
        const double TLo = -200.0, THi = 3000.0;
        double tC = Math.Clamp(tGuess, TLo, THi);
        double lo = TLo, hi = THi;
        for (int it = 0; it < Math.Max(1, iters); it++)
        {
            double f = Enthalpy(y, tC) - hSpec;
            if (f > 0) hi = tC; else if (f < 0) lo = tC; else return tC;
            double tNext = tC - f / Math.Max(100.0, Cp(y, tC));
            if (!(tNext > lo && tNext < hi)) tNext = 0.5 * (lo + hi);
            tNext = Math.Clamp(tNext, TLo, THi);
            if (Math.Abs(tNext - tC) < tolT) return tNext;
            tC = tNext;
        }
        return tC;
    }

    /// <summary>Мольные доли газовой части; возвращает число молей газа на 1 кг смеси.</summary>
    static double GasMoles(double[] y, double[] z)
    {
        double n = 0;
        for (int i = 0; i < Components.Count; i++)
        {
            z[i] = IsGas(i) && y[i] > 0 ? y[i] / Components.All[i].MolarMass : 0;
            n += z[i];
        }
        if (n > 1e-15) for (int i = 0; i < Components.Count; i++) z[i] /= n;
        return n;
    }

    /// <summary>Коэффициент сжимаемости по Пенгу–Робинсону для газовой смеси (z — мольные доли).</summary>
    static double ZOf(double[] z, double p, double tK)
    {
        double R = Components.RUniversal;
        double sa = 0, bm = 0;
        for (int i = 0; i < Components.Count; i++)
        {
            if (z[i] <= 0) continue;
            double m = 0.37464 + 1.54226 * Omega[i] - 0.26992 * Omega[i] * Omega[i];
            double tr = Math.Max(0.05, tK / Tc[i]);
            double al = Math.Pow(1 + m * (1 - Math.Sqrt(tr)), 2);
            sa += z[i] * Math.Sqrt(0.45724 * R * R * Tc[i] * Tc[i] / Pc[i] * al);
            bm += z[i] * 0.07780 * R * Tc[i] / Pc[i];
        }
        double A = sa * sa * p / (R * R * tK * tK), B = bm * p / (R * tK);
        double c1 = A - 3 * B * B - 2 * B;
        double c0 = A * B - B * B - B * B * B;
        double F(double Z) => ((Z - (1 - B)) * Z + c1) * Z - c0;
        double D(double Z) => 3 * Z * Z - 2 * (1 - B) * Z + c1;
        double zz = 1.0;
        for (int it = 0; it < 14; it++)
        {
            double d = D(zz);
            if (Math.Abs(d) < 1e-14) break;
            double zn = zz - F(zz) / d;
            if (zn < 0.05 || zn > 3.0) zn = 0.5 * (zz + 1.0);
            if (Math.Abs(zn - zz) < 1e-10) { zz = zn; break; }
            zz = zn;
        }
        return Math.Clamp(zz, 0.05, 3.0);
    }

    /// <summary>Плотность жидкой/твёрдой фазы при давлении и температуре (сжимаемость + расширение).</summary>
    public static double LiquidDensity(int i, double pAbs, double tC)
    {
        double r0 = Components.All[i].Density;
        return r0 * (1.0 + (pAbs - Components.Atmosphere) / Bulk[i] - Beta[i] * (tC - T0C));
    }

    /// <summary>Плотность смеси [кг/м³]: газовая часть по EOS PR, остальные — сжимаемость, объёмная аддитивность.</summary>
    public static double Density(double[] y, double pAbs, double tC)
    {
        double tK = Math.Max(100.0, tC + Components.Kelvin0);
        double p = Math.Max(1000.0, pAbs);
        double R = Components.RUniversal;
        double yg = 0, nMol = 0, vOther = 0;
        for (int i = 0; i < Components.Count; i++)
        {
            double yi = Math.Max(0, y[i]);
            if (yi <= 0) continue;
            if (IsGas(i)) { yg += yi; nMol += yi / Components.All[i].MolarMass; }
            else vOther += yi / Math.Max(50.0, LiquidDensity(i, p, tC));
        }
        double v = vOther;
        if (yg > 1e-12 && nMol > 1e-15)
        {
            double mbar = yg / nMol;
            GasMoles(y, zScratch);
            double zf = ZOf(zScratch, p, tK);
            double rhoG = p * mbar / (zf * R * tK);
            v += yg / Math.Max(1e-6, rhoG);
        }
        return v > 1e-12 ? 1.0 / v : 1000.0;
    }

    [ThreadStatic] static double[]? zBuf;
    static double[] zScratch => zBuf ??= new double[Components.Count];

    /// <summary>Показатель адиабаты газовой части смеси (мольные теплоёмкости).</summary>
    public static double Gamma(double[] y, double tC)
    {
        double nMol = 0, cpMol = 0;
        for (int i = 0; i < Components.Count; i++)
        {
            if (!IsGas(i) || y[i] <= 0) continue;
            double ni = y[i] / Components.All[i].MolarMass;
            nMol += ni;
            cpMol += ni * CpI(i, tC) * Components.All[i].MolarMass;
        }
        if (nMol < 1e-15) return 1.4;
        double cpM = cpMol / nMol, cvM = cpM - Components.RUniversal;
        return cvM > 1e-6 ? cpM / cvM : 1.4;
    }

    /// <summary>Скорость звука [м/с]: газ по EOS, жидкости √(K/ρ), смесь — правило Вуда.</summary>
    public static double SoundSpeed(double[] y, double pAbs, double tC)
    {
        double tK = Math.Max(100.0, tC + Components.Kelvin0);
        double p = Math.Max(1000.0, pAbs);
        double R = Components.RUniversal;
        double yg = 0, nMol = 0;
        for (int i = 0; i < Components.Count; i++)
            if (IsGas(i) && y[i] > 0) { yg += y[i]; nMol += y[i] / Components.All[i].MolarMass; }
        double rho = Density(y, pAbs, tC);
        double wood = 0;                                 // Σ φ_i / (ρ_i c_i²)
        if (yg > 1e-12 && nMol > 1e-15)
        {
            double mbar = yg / nMol;
            GasMoles(y, zScratch);
            double zf = ZOf(zScratch, p, tK);
            double cg2 = Gamma(y, tC) * zf * R / mbar * tK;
            // правило Вуда: 1/(ρ c²) = Σ φ_i/(ρ_i c_i²), φ_g = (y_g/ρ)·ρ_g
            wood += yg / (rho * cg2);
        }
        for (int i = 0; i < Components.Count; i++)
        {
            if (IsGas(i) || y[i] <= 0) continue;
            double rhoI = Math.Max(50.0, LiquidDensity(i, p, tC));
            // φ_i = (y_i/ρ)·ρ_i, ρ_i c_i² = K_i (объёмный модуль упругости)
            wood += y[i] * rhoI / (rho * Bulk[i]);
        }
        return wood > 1e-30 ? Math.Sqrt(1.0 / (rho * wood)) : 340.0;
    }

    /// <summary>Число Маха по локальной скорости и локальной скорости звука.</summary>
    public static double Mach(double speed, double[] y, double pAbs, double tC)
        => speed / Math.Max(1.0, SoundSpeed(y, pAbs, tC));

    /// <summary>Динамическая вязкость смеси [Па·с]: газы по Сазерленду, вязкость смеси по объёмным долям.</summary>
    public static double Viscosity(double[] y, double pAbs, double tC)
    {
        double tK = Math.Max(100.0, tC + Components.Kelvin0);
        double T0 = 293.15;
        double suthT = Math.Pow(tK / T0, 1.5);   // одинаков для всех газов: считаем один раз
        double num = 0, den = 0;
        for (int i = 0; i < Components.Count; i++)
        {
            double yi = Math.Max(0, y[i]);
            if (yi <= 1e-12) continue;
            var c = Components.All[i];
            double rho, mu;
            if (c.Phase == ComponentPhase.Gas)
            {
                rho = pAbs / (Components.RUniversal / c.MolarMass * tK);
                mu = c.Mu * suthT * (T0 + Sue[i]) / (tK + Sue[i]);
            }
            else
            {
                rho = Math.Max(50.0, LiquidDensity(i, pAbs, tC));
                mu = c.Mu;
            }
            double vol = yi / Math.Max(1e-6, rho);
            num += vol * mu; den += vol;
        }
        return den > 1e-15 ? Math.Max(1e-6, num / den) : 1.8e-5;
    }
}
