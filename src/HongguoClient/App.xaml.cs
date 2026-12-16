using System.IO;
using System.Windows;
using HongguoClient.Diagnostics;

namespace HongguoClient;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 异常一律落盘: 弹窗可能被抓不到或被别的窗口挡住, 日志才能事后查。
        DispatcherUnhandledException += (_, args) =>
        {
            LogException("dispatcher", args.Exception);
            MessageBox.Show(args.Exception.Message, "红果短剧客户端 · 未处理异常",
                MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogException("appdomain", args.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogException("unobserved-task", args.Exception);
            args.SetObserved();
        };

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ClientLog.Flush(TimeSpan.FromSeconds(2));
        base.OnExit(e);
    }

    private static void LogException(string source, Exception? error)
    {
        if (error is null)
        {
            return;
        }

        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "HongguoNative", "data");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "client-errors.log");
            if (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024)
            {
                var backup = path + ".1";
                File.Delete(backup);
                File.Move(path, backup);
            }

            File.AppendAllText(
                path,
                $"=== {DateTimeOffset.Now:O} [{source}] ==={Environment.NewLine}{error}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不能盖掉原始异常
        }
    }
}
