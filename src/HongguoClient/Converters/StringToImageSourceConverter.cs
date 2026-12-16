using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace HongguoClient.Converters;

/// <summary>
/// 把封面地址转成图片; 失败时返回 null 而不是抛异常, 列表里只是缺张图。
/// 按 URL 缓存并 Freeze: 同一张封面在列表/详情/榜单反复绑定时不再重复下载解码。
/// </summary>
public sealed class StringToImageSourceConverter : IValueConverter
{
    private const int MaxEntries = 300;
    private static readonly TimeSpan EntryLifetime = TimeSpan.FromMinutes(30);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, CacheEntry> Cache = new(StringComparer.Ordinal);

    private sealed class CacheEntry
    {
        public required ImageSource Image { get; init; }
        public DateTime LastAccessUtc { get; set; }
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string url || string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        var now = DateTime.UtcNow;
        lock (Gate)
        {
            if (Cache.TryGetValue(url, out var cached))
            {
                if (now - cached.LastAccessUtc <= EntryLifetime)
                {
                    cached.LastAccessUtc = now;
                    return cached.Image;
                }

                Cache.Remove(url);
            }
        }

        BitmapImage image;
        try
        {
            image = new BitmapImage();
            image.BeginInit();
            image.UriSource = uri;
            // 海报约 132 CSS px；1.5~2x 屏用 264 足够，比原先 320 略省解码
            image.DecodePixelWidth = 264;
            // 不要 DelayCreation + 立刻 Freeze：DelayCreation 时 EndInit 后尚未拉流，
            // IsDownloading=false，早期 Freeze 会把空 BitmapImage 冻死，封面永远空白。
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            // OnDemand：网络图异步下载；OnLoad 会在 UI 线程同步拉完，几十张封面会卡死
            image.CacheOption = BitmapCacheOption.OnDemand;
            image.DownloadCompleted += (_, _) =>
            {
                try
                {
                    if (image.CanFreeze)
                    {
                        image.Freeze();
                    }
                }
                catch
                {
                    // 冻结失败不影响显示
                }
            };
            // 下载失败（404/断网）不留在缓存里，下次绑定还能重新尝试
            image.DownloadFailed += (_, _) => RemoveIfSame(url, image);
            image.EndInit();
        }
        catch
        {
            return null;
        }

        lock (Gate)
        {
            if (Cache.Count >= MaxEntries)
            {
                string? oldestKey = null;
                var oldest = DateTime.MaxValue;
                foreach (var (key, entry) in Cache)
                {
                    if (entry.LastAccessUtc < oldest)
                    {
                        oldest = entry.LastAccessUtc;
                        oldestKey = key;
                    }
                }

                if (oldestKey is not null)
                {
                    Cache.Remove(oldestKey);
                }
            }

            Cache[url] = new CacheEntry { Image = image, LastAccessUtc = now };
        }

        return image;
    }

    private static void RemoveIfSame(string url, ImageSource image)
    {
        lock (Gate)
        {
            if (Cache.TryGetValue(url, out var entry) && ReferenceEquals(entry.Image, image))
            {
                Cache.Remove(url);
            }
        }
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>大于 0 才显示, 用于「新增 N 集」这类可能为 0 的角标。</summary>
public sealed class PositiveIntToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is int number && number > 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>布尔取反后转可见性, 用于「没有详情时显示空状态」。</summary>
public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>集合数量为 0（或空字符串）时显示，用于空状态文案。</summary>
public sealed class ZeroToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is int number)
        {
            return number == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        if (value is string text)
        {
            return string.IsNullOrWhiteSpace(text) ? Visibility.Visible : Visibility.Collapsed;
        }

        return Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>取标题首字，海报缺图时做巨型单字兜底。</summary>
public sealed class FirstCharConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string text || string.IsNullOrWhiteSpace(text))
        {
            return "剧";
        }

        var trimmed = text.Trim();
        return trimmed.Length > 0 ? trimmed[..1] : "剧";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
