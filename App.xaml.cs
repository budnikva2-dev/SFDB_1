using System.IO;
using System.Windows;

namespace SFDB_1;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "sfdb1_error.log"),
                $"{DateTime.Now:HH:mm:ss} {args.Exception}\n"); } catch { }
            args.Handled = true;   // не ронять приложение — показать ошибку в статусе нельзя, но живём
        };
    }
}
