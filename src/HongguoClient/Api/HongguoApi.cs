using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HongguoClient.Api;

public sealed class ApiException : Exception
{
    public ApiException(int statusCode, string body, string message)
        : base(message)
    {
        StatusCode = statusCode;
        Body = body;
    }

    public int StatusCode { get; }

    public string Body { get; }
}

public sealed class HongguoApi : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;

    /// <summary>下载用: 不设超时, 大文件慢速下载不能被 120 秒砍掉。</summary>
    private readonly HttpClient _downloadHttp;

    private readonly string _apiKey;

    public HongguoApi(int port, string apiKey)
    {
        Port = port;
        _apiKey = apiKey;
        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(120),
        };
        _http.DefaultRequestHeaders.Add("x-api-key", apiKey);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        _downloadHttp = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _downloadHttp.DefaultRequestHeaders.Add("x-api-key", apiKey);
    }

    public int Port { get; }

    /// <summary>封面走本机代理: 红果封面常是 HEIC, 且图床按 Referer 防盗链。</summary>
    public string? ProxyImage(string? url)
        => string.IsNullOrWhiteSpace(url)
            ? null
            : $"http://127.0.0.1:{Port}/img?url={Uri.EscapeDataString(url)}";

    public Task<RankResponse> GetRankAsync(string board, int limit = 30, CancellationToken ct = default)
        => GetAsync<RankResponse>($"rank?board={Uri.EscapeDataString(board)}&limit={limit}", ct);

    public Task<EpisodesResponse> GetEpisodesAsync(string seriesId, CancellationToken ct = default)
        => GetAsync<EpisodesResponse>($"episodes?series_id={Uri.EscapeDataString(seriesId)}", ct);

    public Task<WatchlistResponse> GetWatchlistAsync(CancellationToken ct = default)
        => GetAsync<WatchlistResponse>("desktop/watchlist", ct);

    /// <summary>
    /// 取某一集的媒体信息。取源失败时后端抛 500 PLAY_FAILED, 这里以 ApiException 带出原始响应体。
    /// </summary>
    public Task<PlayResponse> PlayAsync(string seriesId, int episode, CancellationToken ct = default)
        => GetAsync<PlayResponse>(
            $"play?series_id={Uri.EscapeDataString(seriesId)}&ep={episode}", ct);

    /// <summary>
    /// 可播直链(后端已离线解密, 返回 mp4)。
    /// MediaElement 带不了请求头, 所以密钥只能走 query。
    /// </summary>
    public string BuildStreamUrl(string vid, string quality = "best")
        => $"http://127.0.0.1:{Port}/stream?vid={Uri.EscapeDataString(vid)}" +
           $"&quality={Uri.EscapeDataString(quality)}&api_key={_apiKey}";

    /// <summary>系统播放器播整集时用。显式清晰度要带 player- 前缀, 后端才按这个档位选轨。</summary>
    public string BuildEpisodeStreamUrl(string? vid, string? seriesId, int episode, string? qualityId)
    {
        var quality = string.IsNullOrEmpty(qualityId) ? "best" : "player-" + qualityId;
        if (!string.IsNullOrEmpty(vid))
        {
            return BuildStreamUrl(vid, quality);
        }

        return $"http://127.0.0.1:{Port}/stream?series_id={Uri.EscapeDataString(seriesId ?? string.Empty)}" +
               $"&ep={episode.ToString(CultureInfo.InvariantCulture)}" +
               $"&quality={Uri.EscapeDataString(quality)}&api_key={_apiKey}";
    }

    /// <summary>整集串流的相对路径, 不含密钥。给本机播放代理去加请求头。</summary>
    public string BuildEpisodeStreamPath(string? vid, string? seriesId, int episode, string? qualityId)
    {
        var quality = string.IsNullOrEmpty(qualityId) ? "best" : "player-" + qualityId;
        if (!string.IsNullOrEmpty(vid))
        {
            return $"stream?vid={Uri.EscapeDataString(vid)}&quality={Uri.EscapeDataString(quality)}";
        }

        return $"stream?series_id={Uri.EscapeDataString(seriesId ?? string.Empty)}" +
               $"&ep={episode.ToString(CultureInfo.InvariantCulture)}&quality={Uri.EscapeDataString(quality)}";
    }

    internal string ApiKey => _apiKey;

    /// <summary>开一个分片播放会话。startSeconds 是这一集里的秒数, 不是窗口内的相对时间。</summary>
    public async Task<string> CreateHlsSessionAsync(
        string seriesId,
        int episode,
        double startSeconds,
        string? quality,
        string? seekFrom,
        CancellationToken ct = default)
    {
        if (!double.IsFinite(startSeconds) || startSeconds < 0 || startSeconds > 86400)
        {
            throw new ArgumentOutOfRangeException(nameof(startSeconds));
        }

        var parts = new List<string>
        {
            $"series_id={Uri.EscapeDataString(seriesId)}",
            $"ep={episode.ToString(CultureInfo.InvariantCulture)}",
            "start_seconds=" + startSeconds.ToString("0.###", CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrEmpty(quality))
        {
            if (!Regex.IsMatch(quality, "^[a-z0-9_-]{1,32}$"))
            {
                throw new ArgumentException("清晰度标识不合法", nameof(quality));
            }

            parts.Add("quality=" + Uri.EscapeDataString(quality));
        }

        if (!string.IsNullOrEmpty(seekFrom))
        {
            if (startSeconds <= 0 || !Regex.IsMatch(seekFrom, "^[0-9a-f]{32}$"))
            {
                seekFrom = null;
            }
            else
            {
                parts.Add("seek_from=" + Uri.EscapeDataString(seekFrom));
            }
        }

        var body = await SendAsync(HttpMethod.Post, "desktop/hls?" + string.Join('&', parts), null, ct);
        using var document = JsonDocument.Parse(body);
        var id = document.RootElement.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
        if (string.IsNullOrEmpty(id))
        {
            throw new InvalidOperationException("播放会话没有返回编号");
        }

        return id;
    }

    public Task<HlsStatus> GetHlsStatusAsync(string id, CancellationToken ct = default)
        => GetAsync<HlsStatus>(
            $"desktop/hls/{Uri.EscapeDataString(id)}/status?wait_ms=1500", ct);

    public Task ReleaseHlsAsync(string id, bool forSeek, CancellationToken ct = default)
        => SendAsync(
            HttpMethod.Delete,
            $"desktop/hls/{Uri.EscapeDataString(id)}?for_seek={(forSeek ? "1" : "0")}",
            null,
            ct);

    public async Task<IReadOnlyList<QualityOption>> GetQualitiesAsync(
        string seriesId, int episode, CancellationToken ct = default)
    {
        var response = await GetAsync<QualityListResponse>(
            $"desktop/player/qualities?series_id={Uri.EscapeDataString(seriesId)}" +
            $"&ep={episode.ToString(CultureInfo.InvariantCulture)}",
            ct);
        return response.Qualities;
    }

    /// <summary>把一集下载到本地文件。进度回报 (已收字节, 总字节或 null)。</summary>
    public async Task DownloadAsync(
        string vid,
        string destinationPath,
        IProgress<(long Received, long? Total)>? progress,
        CancellationToken ct,
        long resumeOffset = 0)
    {
        var existing = resumeOffset > 0 && File.Exists(destinationPath) ? resumeOffset : 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildStreamUrl(vid));
        if (existing > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existing, null);
        }

        using var response = await _downloadHttp.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, ct);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0)
        {
            // 已下载完但 .part 还没改名时重试会遇到 416: 总长度和本地一致就按完成处理。
            var complete = response.Content.Headers.ContentRange?.Length;
            if (complete is long totalLength && totalLength == existing)
            {
                progress?.Report((existing, totalLength));
                return;
            }

            var rangeBody = await response.Content.ReadAsStringAsync(ct);
            throw new ApiException(416, rangeBody, ExtractMessage(416, rangeBody));
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new ApiException(
                (int)response.StatusCode, body, ExtractMessage((int)response.StatusCode, body));
        }

        // 后端忽略 Range 返回 200 时必须从头写, 否则会把整段拼到旧的 .part 后面。
        var append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        if (!append)
        {
            existing = 0;
        }

        long? total = response.Content.Headers.ContentLength is long length ? length + existing : null;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(
            destinationPath,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            useAsync: true);

        var buffer = new byte[64 * 1024];
        long received = existing;
        long lastReport = existing;
        var lastReportAt = DateTime.UtcNow;
        if (existing > 0)
        {
            progress?.Report((received, total));
        }

        while (true)
        {
            var read = await input.ReadAsync(buffer.AsMemory(), ct);
            if (read == 0)
            {
                break;
            }

            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            received += read;

            // 进度回调会往 UI 线程投递, 64KB 一次太密; 250ms 或 1MB 一报
            var now = DateTime.UtcNow;
            if (received - lastReport >= 1024 * 1024 || now - lastReportAt >= TimeSpan.FromMilliseconds(250))
            {
                lastReport = received;
                lastReportAt = now;
                progress?.Report((received, total));
            }
        }

        if (received != lastReport)
        {
            progress?.Report((received, total));
        }

        await output.FlushAsync(ct);
    }

    public async Task AddWatchlistAsync(string seriesId, int? fromEpisode = null, CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["seriesId"] = seriesId,
        };
        if (fromEpisode is not null)
        {
            payload["fromEpisode"] = fromEpisode.Value;
        }

        await SendAsync(HttpMethod.Post, "desktop/watchlist", payload, ct);
    }

    public Task RemoveWatchlistAsync(string seriesId, CancellationToken ct = default)
        => SendAsync(HttpMethod.Delete, $"desktop/watchlist/{Uri.EscapeDataString(seriesId)}", null, ct);

    public Task CheckWatchlistAsync(CancellationToken ct = default)
        => SendAsync(HttpMethod.Post, "desktop/watchlist/check", null, ct);

    public Task MarkWatchlistReadAsync(string? seriesId = null, CancellationToken ct = default)
        => SendAsync(HttpMethod.Post, "desktop/watchlist/read",
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["seriesId"] = seriesId }, ct);

    /// <summary>
    /// 搜索: 后端可能返回 {"results": [...]} 或 {"items": [...]}, 字段也可能是 snake_case 或 camelCase,
    /// 这里做宽松解析, 避免两条链路任一变化都要改客户端。
    /// </summary>
    public async Task<List<SearchResultItem>> SearchAsync(string query, int limit = 20, CancellationToken ct = default)
    {
        var body = await GetStringAsync($"search?q={Uri.EscapeDataString(query)}&limit={limit}", ct);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;

        if (!TryGetArray(root, out var rows, "results", "items"))
        {
            return new List<SearchResultItem>();
        }

        var results = new List<SearchResultItem>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var item = new SearchResultItem
            {
                SeriesId = FirstString(row, "series_id", "seriesId") ?? string.Empty,
                Title = FirstString(row, "title", "series_title") ?? string.Empty,
                Cover = FirstString(row, "cover", "series_cover"),
                Intro = FirstString(row, "intro", "series_intro"),
                EpisodeCount = FirstInt(row, "episode_cnt", "episodeCount"),
                HotText = FirstString(row, "hot", "hotText", "hot_text"),
            };

            if (TryGetArray(row, out var tags, "category", "tags", "category_list"))
            {
                foreach (var tag in tags.EnumerateArray())
                {
                    var text = tag.ValueKind == JsonValueKind.String
                        ? tag.GetString()
                        : FirstString(tag, "name", "text");
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        item.Tags.Add(text);
                    }
                }
            }

            if (!string.IsNullOrEmpty(item.SeriesId) && !string.IsNullOrEmpty(item.Title))
            {
                results.Add(item);
            }
        }

        return results;
    }

    private static bool TryGetArray(JsonElement element, out JsonElement array, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.Array)
            {
                array = value;
                return true;
            }
        }

        array = default;
        return false;
    }

    private static string? FirstString(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }

        return null;
    }

    private static int FirstInt(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed))
            {
                return parsed;
            }
        }

        return 0;
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken ct)
    {
        var body = await GetStringAsync(path, ct);
        return JsonSerializer.Deserialize<T>(body, JsonOptions)
            ?? throw new InvalidOperationException($"接口返回了无法解析的 JSON: {path}");
    }

    private async Task<string> GetStringAsync(string path, CancellationToken ct)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await _http.GetAsync(path, ct);
                var body = await response.Content.ReadAsStringAsync(ct);
                if (response.IsSuccessStatusCode)
                {
                    return body;
                }

                var status = (int)response.StatusCode;
                if (attempt < maxAttempts && IsTransient(status))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
                    continue;
                }

                throw new ApiException(status, body, ExtractMessage(status, body));
            }
            catch (HttpRequestException) when (attempt < maxAttempts && !ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt < maxAttempts)
            {
                // HttpClient.Timeout 触发时外部 ct 并未取消; 给抖动一次重试机会。
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), CancellationToken.None);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"接口请求超时: {path}");
            }
        }
    }

    private static bool IsTransient(int status) => status is 429 or 502 or 503 or 504;

    private async Task<string> SendAsync(HttpMethod method, string path, object? payload, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (payload is not null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        }

        using var response = await _http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new ApiException((int)response.StatusCode, body, ExtractMessage((int)response.StatusCode, body));
        }

        return body;
    }

    /// <summary>把 FastAPI 的 {"detail": ...} 压成一句可读的话, 不把整坨 JSON 甩给用户。</summary>
    private static string ExtractMessage(int statusCode, string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("detail", out var detail))
            {
                switch (detail.ValueKind)
                {
                    case JsonValueKind.String:
                        return $"HTTP {statusCode}: {detail.GetString()}";
                    case JsonValueKind.Object:
                        var parts = new List<string>();
                        foreach (var name in new[] { "code", "error_type", "message", "stage" })
                        {
                            if (detail.TryGetProperty(name, out var value) &&
                                value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                            {
                                parts.Add($"{name}={value}");
                            }
                        }

                        if (detail.TryGetProperty("safe_response", out var safe) &&
                            safe.ValueKind == JsonValueKind.Object &&
                            safe.TryGetProperty("message", out var safeMessage) &&
                            safeMessage.ValueKind == JsonValueKind.String)
                        {
                            parts.Add($"上游={safeMessage.GetString()}");
                        }

                        if (parts.Count > 0)
                        {
                            return $"HTTP {statusCode}: {string.Join(" ", parts)}";
                        }

                        break;
                }
            }
        }
        catch (JsonException)
        {
            // 响应不是 JSON, 落到下面
        }

        var trimmed = body.Length > 300 ? body[..300] + "…" : body;
        return $"HTTP {statusCode}: {trimmed}";
    }

    public void Dispose()
    {
        _http.Dispose();
        _downloadHttp.Dispose();
    }
}
