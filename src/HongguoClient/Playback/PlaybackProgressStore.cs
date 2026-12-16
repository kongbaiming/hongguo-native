using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using HongguoClient.Diagnostics;

namespace HongguoClient.Playback;

/// <summary>记住看到哪、音量和倍速。写坏了就当没有，不影响这次播放。</summary>
internal sealed class PlaybackProgressStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private const int MaxSeries = 200;
    private const int MaxEpisodeRows = 2000;

    private readonly string _path;
    private readonly Dictionary<string, Dictionary<string, double>> _episodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _seriesAccess = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private long _accessClock;
    private double _volume = 0.9;
    private bool _muted;
    private double _rate = 1;
    private string? _qualityId;
    private bool _autoNext = true;
    private bool _dirty;

    // 落盘走后台线程并合并连续写入: 音量拖动/每 2 秒进度保存都在 UI 线程触发,
    // 同步 WriteAllText + File.Move 会卡界面, 也会把小文件写放大成高频磁盘 IO。
    private readonly object _ioGate = new();
    private string? _pendingJson;
    private bool _writerRunning;
    private Task _writerTask = Task.CompletedTask;

    public PlaybackProgressStore(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            _path = string.Empty;
            return;
        }

        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "playback-progress.json");
        Load();
    }

    public double Volume
    {
        get
        {
            lock (_gate)
            {
                return _volume;
            }
        }
        set
        {
            lock (_gate)
            {
                _volume = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0.9;
                _dirty = true;
            }
        }
    }

    public bool Muted
    {
        get
        {
            lock (_gate)
            {
                return _muted;
            }
        }
        set
        {
            lock (_gate)
            {
                _muted = value;
                _dirty = true;
            }
        }
    }

    public double Rate
    {
        get
        {
            lock (_gate)
            {
                return _rate;
            }
        }
        set
        {
            lock (_gate)
            {
                _rate = double.IsFinite(value) && value is >= 0.25 and <= 4 ? value : 1;
                _dirty = true;
            }
        }
    }

    public string? QualityId
    {
        get
        {
            lock (_gate)
            {
                return _qualityId;
            }
        }
        set
        {
            lock (_gate)
            {
                _qualityId = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                _dirty = true;
            }
        }
    }

    public bool AutoNext
    {
        get
        {
            lock (_gate)
            {
                return _autoNext;
            }
        }
        set
        {
            lock (_gate)
            {
                _autoNext = value;
                _dirty = true;
            }
        }
    }

    public double? Position(string? seriesId, int episode)
    {
        if (string.IsNullOrEmpty(seriesId))
        {
            return null;
        }

        lock (_gate)
        {
            if (!_episodes.TryGetValue(seriesId, out var rows))
            {
                return null;
            }

            return rows.TryGetValue(Key(episode), out var seconds) ? seconds : null;
        }
    }

    public void Remember(string? seriesId, int episode, double seconds)
    {
        if (string.IsNullOrEmpty(seriesId) || !double.IsFinite(seconds))
        {
            return;
        }

        lock (_gate)
        {
            if (!_episodes.TryGetValue(seriesId, out var rows))
            {
                rows = new Dictionary<string, double>(StringComparer.Ordinal);
                _episodes[seriesId] = rows;
            }

            _seriesAccess[seriesId] = ++_accessClock;
            var key = Key(episode);
            if (seconds < 1)
            {
                rows.Remove(key);
                if (rows.Count == 0)
                {
                    _episodes.Remove(seriesId);
                    _seriesAccess.Remove(seriesId);
                }
            }
            else
            {
                rows[key] = Math.Round(seconds, 1);
            }

            TrimLocked();
            _dirty = true;
        }
    }

    public void Forget(string? seriesId, int episode) => Remember(seriesId, episode, 0);

    public void Save()
    {
        if (_path.Length == 0)
        {
            return;
        }

        string json;
        lock (_gate)
        {
            if (!_dirty)
            {
                return;
            }

            TrimLocked();
            var snapshot = new ProgressFile
            {
                Volume = _volume,
                Muted = _muted,
                Rate = _rate,
                QualityId = _qualityId,
                AutoNext = _autoNext,
                Episodes = _episodes.ToDictionary(
                    pair => pair.Key,
                    pair => new Dictionary<string, double>(pair.Value),
                    StringComparer.Ordinal),
            };
            json = JsonSerializer.Serialize(snapshot, JsonOptions);
            _dirty = false;
        }

        lock (_ioGate)
        {
            _pendingJson = json;
            if (_writerRunning)
            {
                return;
            }

            _writerRunning = true;
            _writerTask = Task.Run(WriteLoopAsync);
        }
    }

    /// <summary>退出前尽量把挂起的快照写完。</summary>
    public void Flush(TimeSpan timeout)
    {
        if (_path.Length == 0)
        {
            return;
        }

        Save();
        Task writer;
        lock (_ioGate)
        {
            writer = _writerTask;
        }

        try
        {
            writer.Wait(timeout);
        }
        catch
        {
            // 退出路径不抛
        }
    }

    private async Task WriteLoopAsync()
    {
        while (true)
        {
            // 合并 200ms 内的连续变化; 进度每 2 秒记一次, 这里不会丢数据
            await Task.Delay(200).ConfigureAwait(false);
            string? json;
            lock (_ioGate)
            {
                json = _pendingJson;
                _pendingJson = null;
                if (json is null)
                {
                    _writerRunning = false;
                    return;
                }
            }

            try
            {
                var temporary = _path + ".tmp";
                File.WriteAllText(temporary, json);
                File.Move(temporary, _path, overwrite: true);
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    _dirty = true;
                }

                ClientLog.Error("保存播放进度", error);
            }
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }

            var file = JsonSerializer.Deserialize<ProgressFile>(File.ReadAllText(_path), JsonOptions);
            if (file is null)
            {
                return;
            }

            _volume = file.Volume is >= 0 and <= 1 ? file.Volume.Value : 0.9;
            _muted = file.Muted;
            _rate = file.Rate is >= 0.25 and <= 4 ? file.Rate.Value : 1;
            _qualityId = string.IsNullOrWhiteSpace(file.QualityId) ? null : file.QualityId.Trim();
            _autoNext = file.AutoNext ?? true;

            if (file.Episodes is null)
            {
                return;
            }

            foreach (var (seriesId, rows) in file.Episodes)
            {
                if (string.IsNullOrEmpty(seriesId) || rows is null)
                {
                    continue;
                }

                var kept = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (var (episode, seconds) in rows)
                {
                    if (double.IsFinite(seconds) && seconds >= 1)
                    {
                        kept[episode] = seconds;
                    }
                }

                if (kept.Count > 0)
                {
                    _episodes[seriesId] = kept;
                    _seriesAccess[seriesId] = ++_accessClock;
                }
            }

            TrimLocked();
        }
        catch (Exception error)
        {
            ClientLog.Write($"[player] 进度记录读不了，从空白开始: {error.Message}");
        }
    }

    private static string Key(int episode) => episode.ToString(CultureInfo.InvariantCulture);

    private void TrimLocked()
    {
        while (_episodes.Count > MaxSeries)
        {
            var oldest = _seriesAccess.MinBy(pair => pair.Value);
            if (oldest.Key is null)
            {
                break;
            }

            _episodes.Remove(oldest.Key);
            _seriesAccess.Remove(oldest.Key);
        }

        var total = _episodes.Values.Sum(rows => rows.Count);
        while (total > MaxEpisodeRows && _episodes.Count > 0)
        {
            var oldest = _seriesAccess.MinBy(pair => pair.Value);
            if (oldest.Key is null)
            {
                break;
            }

            if (_episodes.Remove(oldest.Key, out var removed))
            {
                total -= removed.Count;
            }

            _seriesAccess.Remove(oldest.Key);
        }
    }

    private sealed class ProgressFile
    {
        [JsonPropertyName("volume")] public double? Volume { get; set; }
        [JsonPropertyName("muted")] public bool Muted { get; set; }
        [JsonPropertyName("rate")] public double? Rate { get; set; }
        [JsonPropertyName("qualityId")] public string? QualityId { get; set; }
        [JsonPropertyName("autoNext")] public bool? AutoNext { get; set; }
        [JsonPropertyName("episodes")] public Dictionary<string, Dictionary<string, double>>? Episodes { get; set; }
    }
}
