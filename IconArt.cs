using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SFDB_1;

/// <summary>
/// Иконка приложения: колено канала с узлами и янтарным направлением потока на синей плитке.
/// Геометрия задана данными в единицах мастера 256, рендер — WPF, сборка ICO — вручную.
/// Светлое = канал, янтарное = поток, тёмно-синие квадраты = узлы. Текста нет.
/// </summary>
public static class IconArt
{
    public static readonly int[] Sizes = { 16, 24, 32, 48, 64, 128, 256 };
    const double Tile0 = 16, Tile1 = 240, Radius = 44, DuctW = 68, NodeSize = 40;
    static readonly Point[] Axis = { new(64, 184), new(176, 184), new(176, 72) };
    public static readonly Color TileTop = Color.FromRgb(0x1E, 0x4F, 0xA8);
    public static readonly Color TileBot = Color.FromRgb(0x3B, 0x82, 0xF6);
    public static readonly Color Light = Color.FromRgb(0xDC, 0xE3, 0xF0);
    public static readonly Color Amber = Color.FromRgb(0xFF, 0xD4, 0x79);
    public static readonly Color NodeFill = Color.FromRgb(0x14, 0x35, 0x6F);

    static void Draw(DrawingContext g, int size)
    {
        double k = size / 256.0;
        Point P(double x, double y) => new(x * k, y * k);
        var tile = new LinearGradientBrush(TileTop, TileBot, new Point(0, 0), new Point(0, 1));
        g.DrawRoundedRectangle(tile, null, new Rect(P(Tile0, Tile0), P(Tile1, Tile1)), Radius * k, Radius * k);
        double w = DuctW * k;
        var penLight = new Pen(new SolidColorBrush(Light), w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        var penAmber = new Pen(new SolidColorBrush(Amber), w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        if (size <= 16)
        {
            // на 16 px стрелка нечитаема: направление показывает янтарная вертикальная нога
            g.DrawLine(penLight, P(Axis[0].X, Axis[0].Y), P(Axis[1].X, Axis[1].Y));
            g.DrawLine(penAmber, P(Axis[1].X, Axis[1].Y), P(Axis[2].X, Axis[2].Y));
            return;
        }
        var fig = new PathFigure { StartPoint = P(Axis[0].X, Axis[0].Y), IsClosed = false, IsFilled = false };
        fig.Segments.Add(new PolyLineSegment(new[] { P(Axis[1].X, Axis[1].Y), P(Axis[2].X, Axis[2].Y) }, true));
        var geo = new PathGeometry(); geo.Figures.Add(fig);
        g.DrawGeometry(null, penLight, geo);
        var arrow = new StreamGeometry();
        using (var a = arrow.Open())
        {
            a.BeginFigure(P(176, 56), true, true);
            a.LineTo(P(156, 92), true, false);
            a.LineTo(P(196, 92), true, false);
        }
        g.DrawGeometry(new SolidColorBrush(Amber), null, arrow);
        if (size >= 32)
        {
            var fill = new SolidColorBrush(NodeFill);
            var edge = new Pen(new SolidColorBrush(Light), Math.Max(1.0, 3 * k));
            void Node(Point c)
            {
                double s = NodeSize * k;
                g.DrawRectangle(fill, edge, new Rect(c.X - s / 2, c.Y - s / 2, s, s));
            }
            Node(P(Axis[0].X, Axis[0].Y));
            Node(P(Axis[2].X, Axis[2].Y));
            if (size >= 48) Node(P(Axis[1].X, Axis[1].Y));
        }
    }

    /// <summary>Рендер размера в BGRA32 (stride = 4*size).</summary>
    public static byte[] RenderBgra(int size)
    {
        var dv = new DrawingVisual();
        using (var g = dv.RenderOpen()) Draw(g, size);
        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var buf = new byte[size * size * 4];
        rtb.CopyPixels(buf, size * 4, 0);
        for (int i = 0; i < buf.Length; i += 4)   // Pbgra32 -> прямой BGRA
        {
            byte a = buf[i + 3];
            if (a == 0) continue;
            for (int c = 0; c < 3; c++) buf[i + c] = (byte)Math.Min(255, buf[i + c] * 255 / a);
        }
        return buf;
    }

    public static byte[] PngFromBgra(byte[] bgra, int size)
    {
        var src = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, bgra, size * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    static byte[] Dib(byte[] bgra, int size)
    {
        int andRow = ((size + 31) / 32) * 4;
        using var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(40); w.Write(size); w.Write(size * 2); w.Write((short)1); w.Write((short)32);
        w.Write(0); w.Write(size * size * 4 + andRow * size); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
        for (int y = size - 1; y >= 0; y--) w.Write(bgra, y * size * 4, size * 4);
        w.Write(new byte[andRow * size]);
        return ms.ToArray();
    }

    /// <summary>Сборка ICO: 16/24/32/48 — BMP DIB, 64/128/256 — PNG.</summary>
    public static byte[] BuildIco()
    {
        var data = new byte[Sizes.Length][];
        for (int i = 0; i < Sizes.Length; i++)
        {
            int s = Sizes[i];
            var bgra = RenderBgra(s);
            data[i] = s <= 48 ? Dib(bgra, s) : PngFromBgra(bgra, s);
        }
        using var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write((short)0); w.Write((short)1); w.Write((short)Sizes.Length);
        int offset = 6 + 16 * Sizes.Length;
        for (int i = 0; i < Sizes.Length; i++)
        {
            int s = Sizes[i];
            w.Write((byte)(s >= 256 ? 0 : s)); w.Write((byte)(s >= 256 ? 0 : s));
            w.Write((byte)0); w.Write((byte)0);
            w.Write((short)1); w.Write((short)32);
            w.Write(data[i].Length); w.Write(offset);
            offset += data[i].Length;
        }
        for (int i = 0; i < Sizes.Length; i++) w.Write(data[i]);
        return ms.ToArray();
    }

    static double Lum(Color c)
    {
        double F(double v) { v /= 255.0; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
        return 0.2126 * F(c.R) + 0.7152 * F(c.G) + 0.0722 * F(c.B);
    }
    public static double Contrast(Color a, Color b)
    {
        double la = Lum(a), lb = Lum(b), hi = Math.Max(la, lb), lo = Math.Min(la, lb);
        return (hi + 0.05) / (lo + 0.05);
    }
    static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));
    static double D(Color a, Color b)
    {
        double dr = a.R - b.R, dg = a.G - b.G, db = a.B - b.B;
        return Math.Sqrt(dr * dr + dg * dg + db * db);
    }

    /// <summary>Доля глифа: пиксели внутри плитки, ближайший цвет — канал/янтарь/узел, а не плитка.</summary>
    public static double GlyphFraction(int size)
    {
        var bgra = RenderBgra(size);
        double k = size / 256.0;
        int inside = 0, glyph = 0;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int o = (y * size + x) * 4;
                if (bgra[o + 3] < 128) continue;
                inside++;
                var px = Color.FromRgb(bgra[o + 2], bgra[o + 1], bgra[o]);
                double t = Math.Clamp((y / k - Tile0) / (Tile1 - Tile0), 0, 1);
                var expect = Mix(TileTop, TileBot, t);
                double dTile = D(px, expect);
                double dGlyph = Math.Min(D(px, Light), Math.Min(D(px, Amber), D(px, NodeFill)));
                if (dGlyph < dTile) glyph++;
            }
        return inside == 0 ? 0 : (double)glyph / inside;
    }

    public static string Metrics()
    {
        var mean = Mix(TileTop, TileBot, 0.5);
        var sb = new StringBuilder();
        var ic = CultureInfo.InvariantCulture;
        sb.AppendLine($"  плитка средняя #{mean.R:X2}{mean.G:X2}{mean.B:X2}");
        sb.AppendLine($"  контраст плитка/тёмная панель #111111: {Contrast(mean, Color.FromRgb(0x11, 0x11, 0x11)).ToString("F2", ic)}:1");
        sb.AppendLine($"  контраст плитка/белая панель #FFFFFF: {Contrast(mean, Colors.White).ToString("F2", ic)}:1");
        sb.AppendLine($"  контраст янтарь/плитка: {Contrast(Amber, mean).ToString("F2", ic)}:1");
        sb.AppendLine($"  контраст канал/плитка: {Contrast(Light, mean).ToString("F2", ic)}:1");
        sb.AppendLine($"  контраст узел/канал: {Contrast(NodeFill, Light).ToString("F2", ic)}:1");
        foreach (int s in Sizes) sb.AppendLine($"  доля глифа {s}px: {GlyphFraction(s).ToString("F4", ic)}");
        return sb.ToString();
    }

    /// <summary>Пишет Assets/app.ico, Assets/icon/icon_&lt;size&gt;.png и мастер 1024. Возвращает отчёт.</summary>
    public static string Generate(string outDir)
    {
        var sb = new StringBuilder();
        sb.AppendLine("SFDB_1 · ГЕНЕРАЦИЯ ИКОНКИ · колено канала с узлами, янтарный поток");
        Directory.CreateDirectory(outDir);
        string iconDir = Path.Combine(outDir, "icon");
        Directory.CreateDirectory(iconDir);
        byte[] ico = BuildIco();
        string icoPath = Path.Combine(outDir, "app.ico");
        File.WriteAllBytes(icoPath, ico);
        sb.AppendLine($"app.ico: {ico.Length} байт, записей {Sizes.Length}");
        int off = 6 + 16 * Sizes.Length;
        foreach (int s in Sizes)
        {
            byte[] png = PngFromBgra(RenderBgra(s), s);
            string p = Path.Combine(iconDir, $"icon_{s}.png");
            File.WriteAllBytes(p, png);
            sb.AppendLine($"  {s,3}px: png {png.Length,7} байт -> {Path.GetFileName(p)}");
        }
        byte[] master = PngFromBgra(RenderBgra(1024), 1024);
        File.WriteAllBytes(Path.Combine(iconDir, "icon_1024.png"), master);
        sb.AppendLine($"мастер 1024px: {master.Length} байт");
        sb.AppendLine("МЕТРИКИ:");
        sb.Append(Metrics());
        return sb.ToString();
    }
}
