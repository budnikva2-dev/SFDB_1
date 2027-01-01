using System.Globalization;
using System.IO;
using System.Text;

namespace SFDB_1.Fluid;

/// <summary>
/// Минимальный писатель PDF 1.4: одна страница A4 (альбомная), JPEG-картинка
/// (XObject DCTDecode) слева + описание справа. Кириллица транслитерируется,
/// т.к. стандартный Helvetica не поддерживает Unicode.
/// </summary>
public static class PdfReport
{
    static readonly (string ru, string la)[] Map =
    {
        ("А","A"),("Б","B"),("В","V"),("Г","G"),("Д","D"),("Е","E"),("Ё","E"),("Ж","Zh"),("З","Z"),
        ("И","I"),("Й","Y"),("К","K"),("Л","L"),("М","M"),("Н","N"),("О","O"),("П","P"),("Р","R"),
        ("С","S"),("Т","T"),("У","U"),("Ф","F"),("Х","Kh"),("Ц","Ts"),("Ч","Ch"),("Ш","Sh"),("Щ","Shch"),
        ("Ъ",""),("Ы","Y"),("Ь",""),("Э","E"),("Ю","Yu"),("Я","Ya"),
        ("а","a"),("б","b"),("в","v"),("г","g"),("д","d"),("е","e"),("ё","e"),("ж","zh"),("з","z"),
        ("и","i"),("й","y"),("к","k"),("л","l"),("м","m"),("н","n"),("о","o"),("п","p"),("р","r"),
        ("с","s"),("т","t"),("у","u"),("ф","f"),("х","kh"),("ц","ts"),("ч","ch"),("ш","sh"),("щ","shch"),
        ("ъ",""),("ы","y"),("ь",""),("э","e"),("ю","yu"),("я","ya"),
    };

    public static string Translit(string s)
    {
        foreach (var (ru, la) in Map) s = s.Replace(ru, la);
        return s;
    }

    static string Esc(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
        {
            if (c is '\\' or '(' or ')') sb.Append('\\').Append(c);
            else if (c >= 32 && c < 127) sb.Append(c);
            else sb.Append('?');
        }
        return sb.ToString();
    }

    /// <param name="imgW">Ширина JPEG в пикселях (для пропорций).</param>
    /// <param name="imgH">Высота JPEG в пикселях.</param>
    public static void Write(string path, string title, IEnumerable<string> lines, byte[] jpeg, int imgW, int imgH)
    {
        const double PH = 595;                     // A4 альбомная, высота
        using var ms = new MemoryStream();
        void Wr(string s)
        {
            var b = Encoding.Latin1.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }
        string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

        // картинка слева, вписана в 520x470
        double scale = Math.Min(520.0 / imgW, 470.0 / imgH);
        double iw = imgW * scale, ih = imgH * scale, ix = 40, iy = 60;

        // текст справа: заголовок + строки, перенос по ~40 символов
        var cs = new StringBuilder();
        double ty = PH - 50;
        foreach (var part in Wrap(title, 36))
        {
            cs.Append($"BT /F1 14 Tf 580 {F(ty)} Td ({Esc(Translit(part))}) Tj ET\n");
            ty -= 20;
        }
        foreach (var line in lines)
            foreach (var part in Wrap(line, 38))
            {
                if (ty < 50) break;
                cs.Append($"BT /F1 9 Tf 580 {F(ty)} Td ({Esc(Translit(part))}) Tj ET\n");
                ty -= 13;
            }
        cs.Append($"q {F(iw)} 0 0 {F(ih)} {F(ix)} {F(iy)} cm /Im1 Do Q\n");
        byte[] content = Encoding.Latin1.GetBytes(cs.ToString());

        var offs = new long[7];
        Wr("%PDF-1.4\n");
        offs[1] = ms.Position; Wr("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        offs[2] = ms.Position; Wr("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
        offs[3] = ms.Position;
        Wr("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 842 595] /Resources << /XObject << /Im1 5 0 R >> /Font << /F1 6 0 R >> >> /Contents 4 0 R >>\nendobj\n");
        offs[4] = ms.Position; Wr($"4 0 obj\n<< /Length {content.Length} >>\nstream\n");
        ms.Write(content, 0, content.Length); Wr("\nendstream\nendobj\n");
        offs[5] = ms.Position;
        Wr($"5 0 obj\n<< /Type /XObject /Subtype /Image /Width {imgW} /Height {imgH} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {jpeg.Length} >>\nstream\n");
        ms.Write(jpeg, 0, jpeg.Length); Wr("\nendstream\nendobj\n");
        offs[6] = ms.Position; Wr("6 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");

        long xref = ms.Position;
        Wr("xref\n0 7\n0000000000 65535 f \n");
        for (int i = 1; i <= 6; i++) Wr(offs[i].ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        Wr($"trailer\n<< /Size 7 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF");
        File.WriteAllBytes(path, ms.ToArray());
    }

    /// <summary>Грубый перенос по ширине в символах.</summary>
    static List<string> Wrap(string s, int width)
    {
        var res = new List<string>();
        foreach (var word in s.Split(' '))
        {
            if (res.Count == 0 || res[^1].Length + word.Length + 1 > width)
                res.Add(word);
            else res[^1] += " " + word;
        }
        if (res.Count == 0) res.Add("");
        return res;
    }
}
