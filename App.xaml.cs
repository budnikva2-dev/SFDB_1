using System.IO;
using System.Windows;

namespace SFDB_1;

public partial class App : Application
{
    static DateTime lastErrorShown = DateTime.MinValue;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Диагностический режим: SFDB_1.exe --audit [путь] — прогон инвариантов без окна.
        if (e.Args.Length > 0 && e.Args[0] == "--bench")
        {
            string benchPath = e.Args.Length > 1 ? e.Args[1]
                : Path.Combine(AppContext.BaseDirectory, "bench_report.txt");
            string benchText;
            try { benchText = SFDB_1.Fluid.Audit.RunBench(); }
            catch (Exception ex) { benchText = "BENCH FAILED: " + ex; }
            try { File.WriteAllText(benchPath, benchText); } catch { }
            Environment.Exit(0);
            return;
        }
        if (e.Args.Length > 0 && e.Args[0] == "--icon")
        {
            if (e.Args.Length < 2) { Environment.Exit(2); return; }
            string iconOut = e.Args.Length > 2 ? e.Args[2]
                : Path.Combine(AppContext.BaseDirectory, "icon_report.txt");
            string iconText;
            int code = 0;
            try { iconText = SFDB_1.IconArt.Generate(e.Args[1]); }
            catch (Exception ex) { iconText = "ICON FAILED: " + ex; code = 1; }
            try { File.WriteAllText(iconOut, iconText); } catch { }
            Environment.Exit(code);
            return;
        }
        string? sketchPath = null;
        if (e.Args.Length > 0 && !e.Args[0].StartsWith("--"))
        {
            sketchPath = e.Args[0];
        }
        if (e.Args.Length > 0 && e.Args[0] == "--pick")
        {
            if (e.Args.Length < 2) { Environment.Exit(2); return; }
            string pickOut = e.Args.Length > 2 ? e.Args[2]
                : Path.Combine(AppContext.BaseDirectory, "pick_report.txt");
            string pickText;
            try { pickText = SFDB_1.Fluid.Audit.RunPick(e.Args[1]); }
            catch (Exception ex) { pickText = "PICK FAILED: " + ex; SFDB_1.Fluid.Audit.FailCount = 1; }
            try { File.WriteAllText(pickOut, pickText); } catch { }
            Environment.Exit(SFDB_1.Fluid.Audit.FailCount > 0 ? 1 : 0);
            return;
        }
        if (e.Args.Length > 0 && e.Args[0] == "--audit")
        {
            string outPath = e.Args.Length > 1 ? e.Args[1]
                : Path.Combine(AppContext.BaseDirectory, "audit_report.txt");
            string report;
            try { report = SFDB_1.Fluid.Audit.RunAll(); }
            catch (Exception ex) { report = "AUDIT FAILED: " + ex; SFDB_1.Fluid.Audit.FailCount = 1; }
            try { File.WriteAllText(outPath, report); } catch { }
            Environment.Exit(SFDB_1.Fluid.Audit.FailCount > 0 ? 1 : 0);
            return;
        }
        base.OnStartup(e);
        if (sketchPath is not null)
        {
            // Defer until StartupUri has created the main window, then load after its initialization.
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                try
                {
                    if (Current.MainWindow is not MainWindow win) return;
                    void OpenSketch(MainWindow window)
                    {
                        try
                        {
                            var method = typeof(MainWindow).GetMethod("OpenSketchFromFile",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                            method?.Invoke(window, new object[] { sketchPath });
                        }
                        catch { }
                    }
                    if (win.IsLoaded) OpenSketch(win);
                    else win.Loaded += (_, _) => OpenSketch(win);
                }
                catch { }
            }));
        }
        DispatcherUnhandledException += (_, args) =>
        {
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "sfdb1_error.log"),
                $"{DateTime.Now:HH:mm:ss} {args.Exception}\n"); } catch { }
            // B4: приложение живёт (эскиз можно спасти), но ошибка ВИДНА; не чаще раза в 5 с
            if ((DateTime.Now - lastErrorShown).TotalSeconds > 5)
            {
                lastErrorShown = DateTime.Now;
                MessageBox.Show(args.Exception.Message, "SFDB_1 — ошибка (расчёт мог быть прерван)",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "sfdb1_error.log"),
                $"{DateTime.Now:HH:mm:ss} UNOBSERVED {args.Exception}\n"); } catch { }
            args.SetObserved();
        };
    }
}
