using System.Text.Json;
using System.Text.Json.Serialization;

namespace HongguoClient.Api;

public sealed class RankResponse
{
    [JsonPropertyName("board")] public string Board { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("items")] public List<RankItem> Items { get; set; } = new();
}

public sealed class RankItem
{
    [JsonPropertyName("rank")] public int Rank { get; set; }
    [JsonPropertyName("series_id")] public string SeriesId { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("episode_cnt")] public int EpisodeCount { get; set; }
    [JsonPropertyName("score")] public string? Score { get; set; }
    [JsonPropertyName("play_cnt")] public long PlayCount { get; set; }
    [JsonPropertyName("hot")] public string? Hot { get; set; }
    [JsonPropertyName("copyright")] public string? Copyright { get; set; }
    [JsonPropertyName("cover")] public string? Cover { get; set; }
    [JsonPropertyName("intro")] public string? Intro { get; set; }
}

public sealed class EpisodesResponse
{
    [JsonPropertyName("meta")] public SeriesMeta Meta { get; set; } = new();
    [JsonPropertyName("episodes")] public List<EpisodeItem> Episodes { get; set; } = new();
}

public sealed class SeriesMeta
{
    [JsonPropertyName("series_id")] public string SeriesId { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("intro")] public string? Intro { get; set; }
    [JsonPropertyName("episode_cnt")] public int EpisodeCount { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("play_cnt")] public long PlayCount { get; set; }
    [JsonPropertyName("followed_cnt")] public long FollowedCount { get; set; }
    [JsonPropertyName("create_time")] public long CreateTime { get; set; }
    [JsonPropertyName("cover")] public string? Cover { get; set; }
    [JsonPropertyName("category")] public List<string> Category { get; set; } = new();
    [JsonPropertyName("celebrities")] public List<JsonElement> Celebrities { get; set; } = new();
}

public sealed class EpisodeItem
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("vid")] public string Vid { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("duration")] public int Duration { get; set; }
    [JsonPropertyName("cover")] public string? Cover { get; set; }
    [JsonPropertyName("comment_count")] public long CommentCount { get; set; }
    [JsonPropertyName("digged_count")] public long DiggedCount { get; set; }
}

public sealed class WatchlistResponse
{
    [JsonPropertyName("items")] public List<WatchlistRow> Items { get; set; } = new();
    [JsonPropertyName("recent")] public List<RecentRow> Recent { get; set; } = new();
    [JsonPropertyName("notifications")] public List<NotificationRow> Notifications { get; set; } = new();
    [JsonPropertyName("unread")] public int Unread { get; set; }
    [JsonPropertyName("updatedAt")] public long UpdatedAt { get; set; }
}

public sealed class WatchlistRow
{
    [JsonPropertyName("seriesId")] public string SeriesId { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("addedAt")] public long AddedAt { get; set; }
    [JsonPropertyName("baseline")] public int Baseline { get; set; }
    [JsonPropertyName("episodeCount")] public int EpisodeCount { get; set; }
    [JsonPropertyName("fromEpisode")] public int FromEpisode { get; set; }
    [JsonPropertyName("lastCheckedAt")] public long LastCheckedAt { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("newEpisodes")] public int NewEpisodes { get; set; }
    [JsonPropertyName("lastEpisode")] public int LastEpisode { get; set; }
    [JsonPropertyName("unwatched")] public int Unwatched { get; set; }
    [JsonPropertyName("inFavorites")] public bool InFavorites { get; set; }
}

public sealed class RecentRow
{
    [JsonPropertyName("seriesId")] public string SeriesId { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("lastEpisode")] public int LastEpisode { get; set; }
    [JsonPropertyName("updatedAt")] public long UpdatedAt { get; set; }
}

public sealed class NotificationRow
{
    [JsonPropertyName("seriesId")] public string? SeriesId { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("newEpisodes")] public int NewEpisodes { get; set; }
    [JsonPropertyName("read")] public bool Read { get; set; }
}

/// <summary>搜索结果: 后端有两条链路(旧签名 /search 与 guest worker), 字段名不同, 这里统一成一份。</summary>
public sealed class SearchResultItem
{
    public string SeriesId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Cover { get; set; }
    public string? Intro { get; set; }
    public int EpisodeCount { get; set; }
    public string? HotText { get; set; }
    public List<string> Tags { get; set; } = new();
}

/// <summary>
/// /play 的返回。取源失败时后端抛 500 PLAY_FAILED, 不会走到这里。
/// encrypted_url 是 CENC 密文直链(直接播是花屏), 可播要用 stream_url(后端已离线解密)。
/// </summary>
public sealed class PlayResponse
{
    [JsonPropertyName("series_id")] public string SeriesId { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("note")] public string? Note { get; set; }
    [JsonPropertyName("episodes")] public List<PlayEpisodeMedia> Episodes { get; set; } = new();
}

public sealed class PlayEpisodeMedia
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("vid")] public string Vid { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("duration")] public int Duration { get; set; }
    [JsonPropertyName("encrypted_url")] public string? EncryptedUrl { get; set; }
    [JsonPropertyName("backup")] public string? Backup { get; set; }
    [JsonPropertyName("size")] public long? Size { get; set; }
    [JsonPropertyName("definition")] public string? Definition { get; set; }
    [JsonPropertyName("shape")] public string? Shape { get; set; }
    [JsonPropertyName("url_is_http")] public bool? UrlIsHttp { get; set; }
    [JsonPropertyName("stream_url")] public string? StreamUrl { get; set; }
}

public sealed class HlsStatus
{
    [JsonPropertyName("state")] public string? State { get; set; }
    [JsonPropertyName("duration")] public double? Duration { get; set; }
    [JsonPropertyName("failureCode")] public string? FailureCode { get; set; }
    [JsonPropertyName("playlistReady")] public bool PlaylistReady { get; set; }
    [JsonPropertyName("startSeconds")] public double StartSeconds { get; set; }
    [JsonPropertyName("windowOrigin")] public double? WindowOrigin { get; set; }
    [JsonPropertyName("preparation")] public HlsPreparation? Preparation { get; set; }
}

public sealed class HlsPreparation
{
    [JsonPropertyName("stage")] public string? Stage { get; set; }
    [JsonPropertyName("downloadedBytes")] public long DownloadedBytes { get; set; }
    [JsonPropertyName("totalBytes")] public long TotalBytes { get; set; }
}

public sealed class QualityListResponse
{
    [JsonPropertyName("qualities")] public List<QualityOption> Qualities { get; set; } = new();
}

public sealed class QualityOption
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("bytes")] public long Bytes { get; set; }
}
