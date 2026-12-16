using System.IO;
using System.Text.Json;
using HongguoClient.Api;

namespace HongguoClient.ViewModels;

/// <summary>
/// 把播放/下载取源的失败翻译成用户看得懂的一句话。
/// 实测(2026-12-09): 游客与已登录账号取源都被上游回 HTTP 200 + 0 字节,
/// 所以「上游空体」要单独说清楚, 免得用户以为是本机网络或账号的问题。
/// </summary>
internal static class PlaybackErrors
{
    public static string Describe(ApiException error, string? dataDirectory = null)
    {
        var upstreamEmpty = false;
        string? stage = null;
        string? errorType = null;

        try
        {
            using var document = JsonDocument.Parse(error.Body);
            if (document.RootElement.TryGetProperty("detail", out var detail) &&
                detail.ValueKind == JsonValueKind.Object)
            {
                stage = TryGetString(detail, "stage");
                errorType = TryGetString(detail, "error_type");

                if (detail.TryGetProperty("response", out var response) &&
                    response.ValueKind == JsonValueKind.Object &&
                    response.TryGetProperty("http_status", out var status) &&
                    status.ValueKind == JsonValueKind.Number &&
                    status.GetInt32() == 200 &&
                    response.TryGetProperty("body_bytes", out var bytes) &&
                    bytes.ValueKind == JsonValueKind.Number &&
                    bytes.GetInt64() == 0)
                {
                    upstreamEmpty = true;
                }
            }
        }
        catch (JsonException)
        {
            // 响应不是 JSON, 按通用失败处理
        }

        // /play 的 500 里 response 常为 null(后端只对 UpstreamResponseError 带诊断),
        // 真正的原因记在后端写的 player-route-state.json 里, 以它为准。
        if (!upstreamEmpty && dataDirectory is not null)
        {
            upstreamEmpty = RouteStateShowsUpstreamEmpty(dataDirectory);
        }

        if (upstreamEmpty)
        {
            return "取源失败：上游对播放地址请求返回了 HTTP 200 + 0 字节（风控放行、请求到达源站，源站主动回空体）。" +
                   "这是上游业务层的拒绝，与本机网络、账号状态、签名都无关。" +
                   BuildSuffix(stage, errorType);
        }

        if (error.Body.Contains("PLAY_FAILED", StringComparison.Ordinal))
        {
            return $"取源失败：后端播放链路在 {stage ?? "未知阶段"} 出错。" + BuildSuffix(stage, errorType);
        }

        if (error.Body.Contains("stream失败", StringComparison.Ordinal))
        {
            return "取源失败：后端没能拿到这一集的媒体地址（播放地址请求被上游拒绝）。";
        }

        return error.Message;
    }

    private static bool RouteStateShowsUpstreamEmpty(string dataDirectory)
    {
        try
        {
            var path = Path.Combine(dataDirectory, "player-route-state.json");
            if (!File.Exists(path))
            {
                return false;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty("failure", out var failure) &&
                   failure.ValueKind == JsonValueKind.Object &&
                   failure.TryGetProperty("reason", out var reason) &&
                   reason.ValueKind == JsonValueKind.String &&
                   reason.GetString() == "upstream-empty";
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string BuildSuffix(string? stage, string? errorType)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(stage))
        {
            parts.Add($"阶段 {stage}");
        }

        if (!string.IsNullOrEmpty(errorType))
        {
            parts.Add(errorType!);
        }

        return parts.Count == 0 ? string.Empty : $"（{string.Join(" · ", parts)}）";
    }

    private static string? TryGetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
