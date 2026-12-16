using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using HongguoClient.Api;
using HongguoClient.Diagnostics;
using HongguoClient.Mvvm;

namespace HongguoClient.ViewModels;

public enum DownloadStatus
{
    Queued,
    Downloading,
    Completed,
    Failed,
    Cancelled,
}

/// <summary>一条下载任务。文件落在数据目录的 downloads\ 下。</summary>
public sealed class DownloadItemViewModel : ObservableObject
{
    private DownloadStatus _status = DownloadStatus.Queued;
    private double _progress;
    private string _sizeText = string.Empty;
    private string? _errorText;

    public DownloadItemViewModel(string seriesId, string seriesTitle, int episodeIndex, string vid, string filePath)
    {
        SeriesId = seriesId;
        SeriesTitle = seriesTitle;
        EpisodeIndex = episodeIndex;
        Vid = vid;
        FilePath = filePath;
    }

    public string SeriesId { get; }

    public string SeriesTitle { get; }

    public int EpisodeIndex { get; }

    public string Vid { get; }

    public string FilePath { get; }

    public CancellationTokenSource? Cancellation { get; set; }

    public string Title => $"{SeriesTitle} · 第 {EpisodeIndex} 集";

    public DownloadStatus Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(IsActive));
                OnPropertyChanged(nameof(IsCompleted));
            }
        }
    }

    public double Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, value);
    }

    public string SizeText
    {
        get => _sizeText;
        set => SetProperty(ref _sizeText, value);
    }

    public string? ErrorText
    {
        get => _errorText;
        set => SetProperty(ref _errorText, value);
    }

    public bool IsActive => Status is DownloadStatus.Queued or DownloadStatus.Downloading;

    public bool IsCompleted => Status == DownloadStatus.Completed;

    public string StatusText => Status switch
    {
        DownloadStatus.Queued => "排队中",
        DownloadStatus.Downloading => string.IsNullOrEmpty(SizeText) ? "下载中…" : $"下载中 {SizeText}",
        DownloadStatus.Completed => string.IsNullOrEmpty(SizeText) ? "已完成" : $"已完成 · {SizeText}",
        DownloadStatus.Failed => $"失败：{ErrorText}",
        DownloadStatus.Cancelled => "已取消",
        _ => string.Empty,
    };
}

/// <summary>下载队列与本地文件清单。</summary>
public sealed class DownloadsViewModel : ObservableObject, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _directory;
    private readonly string _dataDirectory;
    private readonly Func<HongguoApi?> _api;
    private readonly SemaphoreSlim _slots = new(2, 2);
    private readonly string _indexPath;
    private bool _disposed;

    public DownloadsViewModel(string dataDirectory, Func<HongguoApi?> api)
    {
        _api = api;
        _dataDirectory = dataDirectory;
        _directory = Path.Combine(dataDirectory, "downloads");
        _indexPath = Path.Combine(_directory, "index.json");
        Directory.CreateDirectory(_directory);

        PlayCommand = new RelayCommand(Play, _ => true);
        CancelCommand = new RelayCommand(Cancel, _ => true);
        DeleteCommand = new RelayCommand(Delete, _ => true);

        Items.CollectionChanged += OnItemsChanged;
        Load();
    }

    public ObservableCollection<DownloadItemViewModel> Items { get; } = new();

    public RelayCommand PlayCommand { get; }

    public RelayCommand CancelCommand { get; }

    public RelayCommand DeleteCommand { get; }

    /// <summary>请求打开播放器播放本地文件。</summary>
    public event Action<DownloadItemViewModel>? PlayRequested;

    public bool HasItems => Items.Count > 0;

    /// <summary>下载文件所在目录。</summary>
    public string Folder => _directory;

    /// <summary>加入下载队列。同一集已在队列或已完成时直接忽略。</summary>
    public void Enqueue(string seriesId, string seriesTitle, int episodeIndex, string vid)
    {
        if (Items.Any(item => item.Vid == vid && item.Status is not (DownloadStatus.Failed or DownloadStatus.Cancelled)))
        {
            ClientLog.Write($"[download] 已在队列或已完成, 忽略: {seriesId} 第 {episodeIndex} 集");
            return;
        }

        // 上次失败/取消留下的条目先清掉, 免得同一集在列表里出现两条
        foreach (var stale in Items
                     .Where(item => item.Vid == vid &&
                                    item.Status is DownloadStatus.Failed or DownloadStatus.Cancelled)
                     .ToList())
        {
            Items.Remove(stale);
        }

        var file = Path.Combine(_directory, $"{seriesId}_{episodeIndex:D4}_{vid}.mp4");
        var item = new DownloadItemViewModel(seriesId, seriesTitle, episodeIndex, vid, file)
        {
            Cancellation = new CancellationTokenSource(),
        };

        Items.Add(item);
        ClientLog.Write($"[download] 入队: {seriesId} 第 {episodeIndex} 集 vid={vid}");
        _ = RunAsync(item);
    }

    private async Task RunAsync(DownloadItemViewModel item)
    {
        var acquired = false;
        try
        {
            await _slots.WaitAsync(item.Cancellation!.Token);
            acquired = true;
            item.Status = DownloadStatus.Downloading;
            var api = _api();
            if (api is null)
            {
                Fail(item, "后端尚未就绪");
                return;
            }

            var partial = item.FilePath + ".part";
            long resumeOffset = 0;
            try
            {
                if (File.Exists(partial))
                {
                    resumeOffset = new FileInfo(partial).Length;
                }
            }
            catch (Exception error)
            {
                ClientLog.Error("读取续传文件", error);
            }

            var progress = new Progress<(long Received, long? Total)>(report =>
            {
                item.SizeText = report.Total is > 0
                    ? $"{ToMegabytes(report.Received):0.0} / {ToMegabytes(report.Total.Value):0.0} MB"
                    : $"{ToMegabytes(report.Received):0.0} MB";
                item.Progress = report.Total is > 0 ? report.Received * 100.0 / report.Total.Value : 0;
            });

            await api.DownloadAsync(item.Vid, partial, progress, item.Cancellation!.Token, resumeOffset);
            File.Move(partial, item.FilePath, overwrite: true);

            item.Progress = 100;
            item.Status = DownloadStatus.Completed;
            ClientLog.Write($"[download] 完成: {item.SeriesId} 第 {item.EpisodeIndex} 集 → {item.FilePath}");
            Save();
        }
        catch (OperationCanceledException)
        {
            item.Status = DownloadStatus.Cancelled;
            // 保留 .part 供下次续传
            ClientLog.Write($"[download] 已取消: {item.SeriesId} 第 {item.EpisodeIndex} 集");
        }
        catch (ApiException error)
        {
            if (error.StatusCode == 416)
            {
                // 本地残留分片和远端对不上, 丢掉后下次重下
                TryDelete(item.FilePath + ".part");
            }

            Fail(item, PlaybackErrors.Describe(error, _dataDirectory));
        }
        catch (Exception error)
        {
            Fail(item, error.Message);
            ClientLog.Error("下载", error);
        }
        finally
        {
            item.Cancellation?.Dispose();
            item.Cancellation = null;
            if (acquired)
            {
                _slots.Release();
            }
        }
    }

    private void Fail(DownloadItemViewModel item, string reason)
    {
        item.ErrorText = reason;
        item.Status = DownloadStatus.Failed;
        // 保留 .part 供下次续传
        ClientLog.Write($"[download] 失败: {item.SeriesId} 第 {item.EpisodeIndex} 集 → {reason}");
    }

    private void Play(object? parameter)
    {
        if (parameter is DownloadItemViewModel item && item.Status == DownloadStatus.Completed)
        {
            PlayRequested?.Invoke(item);
        }
    }

    private void Cancel(object? parameter)
    {
        if (parameter is DownloadItemViewModel item && item.IsActive)
        {
            item.Cancellation?.Cancel();
        }
    }

    private void Delete(object? parameter)
    {
        if (parameter is not DownloadItemViewModel item)
        {
            return;
        }

        if (item.IsActive)
        {
            item.Cancellation?.Cancel();
        }

        TryDelete(item.FilePath);
        TryDelete(item.FilePath + ".part");
        Items.Remove(item);
        Save();
        ClientLog.Write($"[download] 已删除: {item.SeriesId} 第 {item.EpisodeIndex} 集");
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => OnPropertyChanged(nameof(HasItems));

    private void Load()
    {
        if (!File.Exists(_indexPath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(_indexPath);
            var index = JsonSerializer.Deserialize<DownloadIndex>(json, JsonOptions);
            if (index is null)
            {
                return;
            }

            foreach (var row in index.Items)
            {
                var file = Path.Combine(_directory, row.File);
                if (!File.Exists(file))
                {
                    continue; // 文件被手工删掉了, 清单里也就不留
                }

                var item = new DownloadItemViewModel(row.SeriesId, row.SeriesTitle, row.EpisodeIndex, row.Vid, file)
                {
                    Status = DownloadStatus.Completed,
                    Progress = 100,
                    SizeText = $"{ToMegabytes(new FileInfo(file).Length):0.0} MB",
                };
                Items.Add(item);
            }

            ClientLog.Write($"[download] 恢复清单 {Items.Count} 条");
            CleanupPartialFiles();
        }
        catch (Exception error)
        {
            ClientLog.Error("下载清单", error);
        }
    }

    /// <summary>启动时清掉已完成条目的残留分片, 以及超过 7 天没人续传的孤儿分片。</summary>
    private void CleanupPartialFiles()
    {
        try
        {
            var completedParts = new HashSet<string>(
                Items.Select(item => item.FilePath + ".part"),
                StringComparer.OrdinalIgnoreCase);
            foreach (var part in Directory.EnumerateFiles(_directory, "*.part"))
            {
                var stale = completedParts.Contains(part)
                    || DateTime.UtcNow - File.GetLastWriteTimeUtc(part) > TimeSpan.FromDays(7);
                if (stale)
                {
                    TryDelete(part);
                }
            }
        }
        catch (Exception error)
        {
            ClientLog.Error("清理下载分片", error);
        }
    }

    private void Save()
    {
        try
        {
            var index = new DownloadIndex
            {
                Items = Items
                    .Where(item => item.Status == DownloadStatus.Completed)
                    .Select(item => new DownloadIndexRow
                    {
                        SeriesId = item.SeriesId,
                        SeriesTitle = item.SeriesTitle,
                        EpisodeIndex = item.EpisodeIndex,
                        Vid = item.Vid,
                        File = Path.GetFileName(item.FilePath),
                    })
                    .ToList(),
            };

            var temporary = _indexPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(index, JsonOptions));
            File.Move(temporary, _indexPath, overwrite: true);
        }
        catch (Exception error)
        {
            ClientLog.Error("保存下载清单", error);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception error)
        {
            ClientLog.Error("删除文件", error);
        }
    }

    private static double ToMegabytes(long bytes) => bytes / 1024.0 / 1024.0;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var item in Items.Where(item => item.IsActive))
        {
            item.Cancellation?.Cancel();
        }

        // 不 Dispose 信号量: 在途下载的 finally 里还要 Release, 否则会抛 ObjectDisposedException
    }
}

public sealed class DownloadIndex
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("items")] public List<DownloadIndexRow> Items { get; set; } = new();
}

public sealed class DownloadIndexRow
{
    [JsonPropertyName("seriesId")] public string SeriesId { get; set; } = string.Empty;
    [JsonPropertyName("seriesTitle")] public string SeriesTitle { get; set; } = string.Empty;
    [JsonPropertyName("episodeIndex")] public int EpisodeIndex { get; set; }
    [JsonPropertyName("vid")] public string Vid { get; set; } = string.Empty;
    [JsonPropertyName("file")] public string File { get; set; } = string.Empty;
}
