namespace SFDB_1.Fluid;

public enum ComponentPhase { Gas, Liquid, Solid }

/// <summary>
/// Физические свойства компонентов при ~20 °C, 1 атм.
/// Cp — массовая теплоёмкость [Дж/(кг·К)], Density — плотность [кг/м³],
/// MolarMass — молярная масса [кг/моль], Mu — динамическая вязкость [Па·с],
/// K — теплопроводность [Вт/(м·К)].
/// </summary>
public static class Components
{
    public static readonly (string Name, double Cp, double Density, double MolarMass,
                            double Mu, double K, ComponentPhase Phase)[] All =
    {
        ("Воздух",           1005.0,   1.225, 0.02896, 1.81e-5, 0.0257, ComponentPhase.Gas),
        ("Вода",             4182.0, 998.000, 0.01802, 1.00e-3, 0.6000, ComponentPhase.Liquid),
        ("Метан",            2220.0,   0.668, 0.01604, 1.10e-5, 0.0340, ComponentPhase.Gas),
        ("Азот",             1040.0,   1.165, 0.02801, 1.76e-5, 0.0260, ComponentPhase.Gas),
        ("Водород",         14300.0,   0.084, 0.00202, 8.80e-6, 0.1800, ComponentPhase.Gas),
        ("Дизельное топливо",2100.0, 830.000, 0.17000, 2.50e-3, 0.1200, ComponentPhase.Liquid),
        ("Мазут",            2000.0, 980.000, 0.30000, 5.00e-2, 0.1100, ComponentPhase.Liquid),
        ("Мехпримеси",        800.0,2500.000, 0.06000, 1.00e-2, 0.2000, ComponentPhase.Solid),
    };
    public const int Count = 8;
    public const int MechIndex = 7;   // мехпримеси задаются в ppm
    public const double Atmosphere = 101_325.0;  // Па
    public const double KPaPerAti = 98.0665;     // 1 техническая атмосфера = 98.0665 кПа избыточных
    public static double AtiToKPa(double ati) => ati * KPaPerAti;
    public static double KPaToAti(double kpa) => kpa / KPaPerAti;
    public const double RUniversal = 8.3144626;  // Дж/(моль·К)
    public const double Kelvin0 = 273.15;
}

/// <summary>Состав потока: % массовых (воздух..мазут) + мехпримеси в ppm.</summary>
public class Composition
{
    public double[] Percents = new double[Components.Count - 1];   // воздух..мазут
    public double Ppm;                                             // мехпримеси

    public static Composition DefaultAir()
    {
        var c = new Composition();
        c.Percents[0] = 100;
        return c;
    }

    /// <summary>Нормированные массовые доли всех 8 компонентов (сумма = 1).</summary>
    public double[] MassFractions()
    {
        var f = new double[Components.Count];
        double sum = 0;
        for (int i = 0; i < Percents.Length; i++) sum += Math.Max(0, Percents[i]);
        double wm = Math.Clamp(Math.Max(0, Ppm) * 1e-6, 0, 0.9);   // доля мехпримесей
        double k = sum > 1e-9 ? (1 - wm) / sum : 0;
        for (int i = 0; i < Percents.Length; i++) f[i] = Math.Max(0, Percents[i]) * k;
        f[Components.MechIndex] = wm;
        return f;
    }

    /// <summary>Массовая теплоёмкость смеси, Дж/(кг·К).</summary>
    public double CpMix()
    {
        var f = MassFractions();
        double cp = 0;
        for (int i = 0; i < Components.Count; i++) cp += f[i] * Components.All[i].Cp;
        return Math.Max(300, cp);
    }

    public override string ToString()
    {
        var parts = new List<string>();
        for (int i = 0; i < Percents.Length; i++)
            if (Percents[i] >= 0.05) parts.Add($"{Components.All[i].Name} {Percents[i]:F1}%");
        if (Ppm >= 1) parts.Add($"мехприм. {Ppm:F0} ppm");
        return parts.Count == 0 ? "—" : string.Join(", ", parts);
    }
}

/// <summary>Параметры порта (краевого условия), перенесённые в решатель при построении.
/// Порт не имеет направления: он и источник, и сток — знак перепада давления решает поток.</summary>
public class ZoneSpec
{
    public double P;                                   // избыточное давление, кПа
    public double T = 20;                              // температура, °C
    public Composition Comp = Composition.DefaultAir();
    public List<int> Cells = new();                    // только ячейки-порты этой зоны
}

/// <summary>Свойства гомогенной смеси по массовым долям, давлению и температуре.</summary>
public static class MixtureProps
{
    /// <summary>Плотность смеси [кг/м³] по EOS: газовая часть — Пенг–Робинсон (Thermo),
    /// жидкости и твёрдые — сжимаемость, объёмная аддитивность.</summary>
    public static double Density(double[] y, double pAbs, double tC)
        => Thermo.Density(y, pAbs, tC);

    public static double Cp(double[] y)
    {
        double cp = 0;
        for (int i = 0; i < Components.Count; i++) cp += Math.Max(0, y[i]) * Components.All[i].Cp;
        return Math.Max(300, cp);
    }

    /// <summary>Динамическая вязкость смеси [Па·с]: газы по Сазерленду, смесь по объёмным долям (Thermo).</summary>
    public static double Viscosity(double[] y, double pAbs, double tC)
        => Thermo.Viscosity(y, pAbs, tC);

    public static double Conductivity(double[] y)
    {
        double k = 0;
        for (int i = 0; i < Components.Count; i++) k += Math.Max(0, y[i]) * Components.All[i].K;
        return Math.Max(0.02, k);
    }

    public static double Prandtl(double[] y)
    {
        double mu = Viscosity(y, Components.Atmosphere, 20);
        return Math.Clamp(mu * Cp(y) / Conductivity(y), 0.3, 2000);
    }
}
