namespace HongguoClient.Playback;

/// <summary>播放决策里不碰界面的部分，方便单独核对。</summary>
internal static class PlaybackPlan
{
    /// <summary>
    /// 目标时间落在当前分片窗口里时，直接拖播放器时间轴。
    /// 窗口以外要新开一段，否则会停在还没转出来的位置上干等。
    /// </summary>
    public static bool CanSeekInPlace(double target, double origin, double seekableEnd)
    {
        if (!double.IsFinite(target) || target < 0)
        {
            return false;
        }

        if (!double.IsFinite(origin) || origin < 0)
        {
            origin = 0;
        }

        if (target < origin - 0.35)
        {
            return false;
        }

        if (!double.IsFinite(seekableEnd) || seekableEnd <= 0.5)
        {
            return false;
        }

        return target <= origin + seekableEnd + 1.5;
    }

    /// <summary>离结尾太近就从头播，避免一打开就结束。</summary>
    public static double StartSeconds(double? saved, int catalogDuration)
    {
        if (saved is not > 3 || !double.IsFinite(saved.Value))
        {
            return 0;
        }

        if (catalogDuration > 0 && saved.Value >= catalogDuration - 3)
        {
            return 0;
        }

        return saved.Value;
    }

    public static bool IsTerminal(string? code)
        => code is "upstream-empty" or "upstream-rejected" or "upstream-http"
            or "metadata-unavailable" or "output-budget";

    public static string DescribeFailure(string? code) => code switch
    {
        "upstream-empty" =>
            "取源失败：上游对播放地址请求返回了 HTTP 200 + 0 字节（风控放行、请求到达源站，源站主动回空体）。这是上游业务层的拒绝，与本机网络无关。",
        "upstream-rejected" => "取源失败：上游拒绝了这一集的播放地址请求。",
        "upstream-http" => "取源失败：上游返回了错误状态。",
        "metadata-unavailable" => "取源失败：没有拿到这一集的媒体信息。",
        "proxy-unavailable" => "播放通道暂时不可用，请稍后再试。",
        "output-budget" => "这一集转出来的体积超过了单集上限，播放停了。",
        "hardware-decoder" => "硬件解码失败。",
        "progressive-input" => "这一集的封装或音轨，当前这条播放链路解不了。",
        "source-expired" => "播放地址过期了，请再点一次播放。",
        "start-position" => "续播位置超出了这一集的时长。",
        "processing" => "转码失败，没能生成可播片段。",
        "cancelled" => "播放已取消。",
        _ => string.IsNullOrEmpty(code) ? "播放准备失败。" : $"播放准备失败（{code}）。",
    };
}
