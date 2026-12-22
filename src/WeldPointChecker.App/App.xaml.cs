using System.Windows;
using System.IO;
using WeldPointChecker.Core;
using WeldPointChecker.Core.Workspace;

namespace WeldPointChecker.App;

public partial class App : Application
{
    internal static string LogDirectory { get; set; } = WorkspaceLocator.LegacyLogsDirectory;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        LaunchOptions options = LaunchOptions.Parse(e.Args);

        FactoryWorkspace? workspace = null;
        if (!string.IsNullOrWhiteSpace(options.WorkspacePath))
        {
            workspace = OpenWorkspace(options.WorkspacePath);
            if (workspace is null)
            {
                Shutdown();
                return;
            }
        }
        else if (string.IsNullOrWhiteSpace(options.StatePath))
        {
            // Portable factory mode: reopen the last factory directory. On first use the
            // main window opens without a workspace and the 文件 menu creates one.
            string? remembered = new WorkspaceLocator().Load();
            if (remembered is not null)
            {
                try { workspace = FactoryWorkspace.OpenOrCreate(remembered); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    workspace = null;
                }
            }
        }

        if (workspace is not null) LogDirectory = workspace.LogsDirectory;
        var window = new MainWindow(options, workspace);
        MainWindow = window;
        window.Show();
        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                File.AppendAllText(
                    Path.Combine(LogDirectory, "error.log"),
                    $"[{DateTimeOffset.Now:O}] {AppInfo.Version}\r\n{args.Exception}\r\n\r\n");
            }
            catch { /* diagnostics must never mask the original error */ }
            MessageBox.Show(
                "程序遇到未处理的错误：\n\n" + args.Exception.Message,
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
    }

    private static FactoryWorkspace? OpenWorkspace(string path)
    {
        try
        {
            FactoryWorkspace workspace = FactoryWorkspace.OpenOrCreate(path);
            new WorkspaceLocator().Remember(workspace);
            return workspace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(
                "无法使用工厂数据目录：\n" + path + "\n\n" + ex.Message,
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
    }
}
