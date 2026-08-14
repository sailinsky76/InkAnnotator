using System.Windows;
using System.Windows.Threading;

namespace InkAnnotator.App;

public partial class App : Application
{
    /// <summary>命令行传入的待打开文件（支持"用本程序打开"/拖到 exe 上）。</summary>
    public static string? StartupFile { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length > 0 && System.IO.File.Exists(e.Args[0]))
            StartupFile = e.Args[0];

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogFatal(ex);
        };

        base.OnStartup(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogFatal(e.Exception);
        MessageBox.Show(
            $"发生未处理的异常：\n\n{e.Exception.Message}\n\n详细日志已写入 %LOCALAPPDATA%\\InkAnnotator\\error.log",
            "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;   // 尽量不让整个应用直接崩掉
    }

    private static void LogFatal(Exception ex)
    {
        try
        {
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InkAnnotator");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(dir, "error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { /* ignore */ }
    }
}
