using System.Windows;
using System.IO;
using WeldPointChecker.Core;

namespace WeldPointChecker.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        LaunchOptions options = LaunchOptions.Parse(e.Args);
        var window = new MainWindow(options);
        MainWindow = window;
        window.Show();
        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                string logDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WeldPointChecker", "logs");
                Directory.CreateDirectory(logDir);
                File.AppendAllText(
                    Path.Combine(logDir, "error.log"),
                    $"[{DateTimeOffset.Now:O}] {AppInfo.Version}\r\n{args.Exception}\r\n\r\n");
            }
            catch { /* diagnostics must never mask the original error */ }
            MessageBox.Show(
                "程序遇到未处理的错误：\n\n" + args.Exception.Message,
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
    }
}
