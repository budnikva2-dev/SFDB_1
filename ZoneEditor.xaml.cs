using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using SFDB_1.Fluid;

namespace SFDB_1;

/// <summary>Редактор точки ввода (давление, температура, состав) / вывода (давление).</summary>
public partial class ZoneEditor : Window
{
    readonly FlowZone zone;
    readonly Sketch sketch;
    readonly TextBox[] compBoxes = new TextBox[Components.Count - 1];

    public ZoneEditor(FlowZone z, Sketch sk)
    {
        InitializeComponent();
        zone = z;
        sketch = sk;
        Title = Head.Text = "Порт (краевое условие)";
        PBox.Text = Components.KPaToAti(z.Pressure).ToString("F4", CultureInfo.InvariantCulture);
        TBox.Text = z.Temperature.ToString("F1", CultureInfo.InvariantCulture);
        PpmBox.Text = z.Comp.Ppm.ToString("F0", CultureInfo.InvariantCulture);
        for (int i = 0; i < compBoxes.Length; i++)
        {
            CompGrid.Children.Add(new TextBlock
            {
                Text = Components.All[i].Name + ":",
                Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA6)),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 4, 8, 0),
            });
            var tb = new TextBox
            {
                Text = z.Comp.Percents[i].ToString("F2", CultureInfo.InvariantCulture),
                Background = new SolidColorBrush(Color.FromRgb(0x10, 0x13, 0x1A)),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x41, 0x52)),
                Margin = new Thickness(0, 2, 0, 2),
                Padding = new Thickness(4, 1, 4, 1),
            };
            AutomationProperties.SetAutomationId(tb, $"CBox{i}");
            compBoxes[i] = tb;
            CompGrid.Children.Add(tb);
        }
    }

    static double Parse(TextBox tb, string name)
    {
        if (!double.TryParse(tb.Text.Trim().Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out var v))
            throw new Exception($"Неверное число: {name}");
        return v;
    }

    void Ok_Click(object s, RoutedEventArgs e)
    {
        try
        {
            double pAti = Parse(PBox, "давление");
            if (pAti is < -1 or > 500) throw new Exception("Давление — от −1 до 500 ати (атмосфер избыточных)");
            double p = Components.AtiToKPa(pAti);   // внутреннее хранение в кПа
            zone.Pressure = p;

            zone.Temperature = Parse(TBox, "температура");
            if (zone.Temperature is < -100 or > 800) throw new Exception("Температура — от −100 до 800 °C");
            for (int i = 0; i < compBoxes.Length; i++)
            {
                double v = Parse(compBoxes[i], Components.All[i].Name);
                if (v is < 0 or > 100) throw new Exception($"{Components.All[i].Name}: от 0 до 100 %");
                zone.Comp.Percents[i] = v;
            }
            zone.Comp.Ppm = Math.Max(0, Parse(PpmBox, "мехпримеси"));
            double sum = zone.Comp.Percents.Sum();
            if (sum <= 0) throw new Exception("Сумма состава должна быть больше 0 %");
            if (Math.Abs(sum - 100) > 0.5)
            {
                var r = MessageBox.Show(this,
                    $"Сумма состава {sum:F1} % — нормализовать до 100 %?", "Состав",
                    MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (r != MessageBoxResult.Yes) return;
                for (int i = 0; i < zone.Comp.Percents.Length; i++)
                    zone.Comp.Percents[i] *= 100.0 / sum;
            }
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
