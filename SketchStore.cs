using System;
using System.IO;

namespace SFDB_1;

/// <summary>
/// Атомарная запись эскиза и автосохранение. Сбой посреди записи не уничтожает существующий файл:
/// запись идёт во временный, затем заменяется, предыдущая версия уходит в .bak.
/// </summary>
public static class SketchStore
{
    public static string AutosaveDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SFDB_1");
    public static string AutosavePath => Path.Combine(AutosaveDir, "autosave.sfdb.json");

    public static void SaveAtomic(string path, string text)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        if (File.Exists(path)) File.Replace(tmp, path, path + ".bak");
        else File.Move(tmp, path);
    }

    public static bool TryWriteAutosave(string text, out string? error)
    {
        try { SaveAtomic(AutosavePath, text); error = null; return true; }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    public static string? ReadAutosave()
    {
        try
        {
            if (!File.Exists(AutosavePath)) return null;
            string t = File.ReadAllText(AutosavePath);
            return string.IsNullOrWhiteSpace(t) ? null : t;
        }
        catch { return null; }
    }

    public static DateTime? AutosaveTime()
    {
        try { return File.Exists(AutosavePath) ? File.GetLastWriteTime(AutosavePath) : (DateTime?)null; }
        catch { return null; }
    }

    public static void ClearAutosave()
    {
        try
        {
            if (File.Exists(AutosavePath)) File.Delete(AutosavePath);
            string bak = AutosavePath + ".bak"; if (File.Exists(bak)) File.Delete(bak);
            string tmp = AutosavePath + ".tmp"; if (File.Exists(tmp)) File.Delete(tmp);
        }
        catch { }
    }
}
