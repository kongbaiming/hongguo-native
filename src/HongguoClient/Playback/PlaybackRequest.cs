namespace HongguoClient.Playback;

using HongguoClient.Api;

/// <summary>播放器一次要播的内容。在线集和已下载文件都可以放进同一份选集。</summary>
public sealed class PlaybackRequest
{
    public string Title { get; init; } = "播放";

    public string SeriesTitle { get; init; } = string.Empty;

    public string? SeriesId { get; init; }

    public int EpisodeIndex { get; init; }

    public IReadOnlyList<PlaybackEpisode> Episodes { get; init; } = Array.Empty<PlaybackEpisode>();

    /// <summary>播放台两侧模糊延展用的封面地址。</summary>
    public string? CoverUrl { get; init; }

    /// <summary>在线播放用。本地文件不依赖它。</summary>
    public HongguoApi? Api { get; init; }

    /// <summary>进度和网页播放器缓存写在这里。</summary>
    public string? DataDirectory { get; init; }
}

/// <summary>选集里的一集。有本地文件时优先播文件，否则向后端要在线源。</summary>
public sealed class PlaybackEpisode
{
    public PlaybackEpisode(int index, string vid, string label, int durationSeconds, string? localFile = null)
    {
        Index = index;
        Vid = vid;
        Label = label;
        DurationSeconds = durationSeconds;
        LocalFile = localFile;
    }

    public int Index { get; }

    public string Vid { get; }

    public string Label { get; }

    public int DurationSeconds { get; }

    public string? LocalFile { get; }

    public override string ToString() => Label;
}
