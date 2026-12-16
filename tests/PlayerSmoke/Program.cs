using System.IO;
using System.Windows;
using System.Windows.Threading;
using HongguoClient;
using HongguoClient.Playback;

internal static class Program
{
    [STAThread]
    private static int Main()
{
    var data = Path.Combine(Path.GetTempPath(), "hongguo-player-smoke-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(data);
    var clip = Path.Combine(data, "clip.txt");
    File.WriteAllText(clip, "not a video");

    var app = new Application();
    foreach (var theme in new[] { "Themes/Tokens.xaml", "Themes/Fluent.xaml", "Themes/DataTemplates.xaml" })
    {
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/HongguoClient;component/" + theme, UriKind.Relative),
        });
    }
    var player = new PlayerWindow
    {
        Width = 480,
        Height = 320,
    };
    var window = new Window
    {
        Width = 480,
        Height = 320,
        Left = 80,
        Top = 80,
        WindowStartupLocation = WindowStartupLocation.Manual,
        ShowInTaskbar = false,
        Content = player,
    };

    string? final = null;
    var started = DateTime.UtcNow;
    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
    timer.Tick += (_, _) =>
    {
        var status = player.StatusText.Text ?? string.Empty;
        var settled = status.Contains("解码", StringComparison.Ordinal)
                      || status.Contains("播放失败", StringComparison.Ordinal)
                      || status.Contains("播放出错", StringComparison.Ordinal)
                      || status.Contains("初始化失败", StringComparison.Ordinal)
                      || status.StartsWith("本地文件不在了", StringComparison.Ordinal);
        if (settled || (DateTime.UtcNow - started).TotalSeconds > 30)
        {
            final = status;
            timer.Stop();
            player.ShutdownForExit();
            window.Close();
        }
    };

    window.Loaded += (_, _) => timer.Start();
    player.Enqueue(new PlaybackRequest
    {
        Title = "检查",
        SeriesTitle = "检查",
        SeriesId = "12345678",
        EpisodeIndex = 1,
        DataDirectory = data,
        Episodes = new[]
        {
            new PlaybackEpisode(1, "1", "第 1 集", 1, clip),
        },
    });

    app.Run(window);
    Console.WriteLine(final ?? "(没有状态)");
    if (string.IsNullOrEmpty(final))
    {
        return 1;
    }

    if (final.Contains("初始化失败", StringComparison.Ordinal))
    {
        return 1;
    }

    // 文本文件解不了。能走到解码失败，说明网页播放器已经把文件接进来了。
    // 系统播放器兜底也会给出「播放失败」。两种都说明窗口能开、能播。
    return final.Contains("播放出错", StringComparison.Ordinal)
           || final.Contains("播放失败", StringComparison.Ordinal)
        ? 0
        : 1;
    }
}
