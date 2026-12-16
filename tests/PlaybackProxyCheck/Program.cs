using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using HongguoClient.Playback;

var failures = new List<string>();

void Check(bool condition, string name)
{
    if (condition)
    {
        Console.WriteLine("ok  " + name);
        return;
    }

    failures.Add(name);
    Console.WriteLine("FAIL " + name);
}

Check(PlaybackPlan.CanSeekInPlace(8, 0, 10), "窗口内可以拖");
Check(!PlaybackPlan.CanSeekInPlace(20, 0, 10), "超出已生成片段要新开一段");
Check(PlaybackPlan.CanSeekInPlace(50, 40, 15), "续播窗口内可以拖");
Check(!PlaybackPlan.CanSeekInPlace(30, 40, 15), "续播窗口之前要新开一段");
Check(!PlaybackPlan.CanSeekInPlace(41, 40, 0), "还不知道能拖到哪就不在原地跳");
Check(!PlaybackPlan.CanSeekInPlace(-1, 0, 10), "负数时间无效");
Check(PlaybackPlan.StartSeconds(null, 80) == 0, "没有记录就从头播");
Check(PlaybackPlan.StartSeconds(2, 80) == 0, "刚开头的记录忽略");
Check(PlaybackPlan.StartSeconds(40, 80) == 40, "中间的记录接着播");
Check(PlaybackPlan.StartSeconds(78, 80) == 0, "快结尾就从头播");
Check(PlaybackPlan.IsTerminal("upstream-empty"), "上游空体不再改走整集");
Check(!PlaybackPlan.IsTerminal("processing"), "转码失败可以改走整集");

var progressDir = Path.Combine(Path.GetTempPath(), "hongguo-progress-" + Guid.NewGuid().ToString("N"));
var store = new PlaybackProgressStore(progressDir);
store.Volume = 0.4;
store.Muted = true;
store.Rate = 1.25;
store.QualityId = "720p";
store.AutoNext = false;
store.Remember("12345678", 3, 12.24);
store.Save();
store.Flush(TimeSpan.FromSeconds(2));
var loaded = new PlaybackProgressStore(progressDir);
Check(Math.Abs(loaded.Volume - 0.4) < 0.001, "音量记住了");
Check(loaded.Muted, "静音记住了");
Check(Math.Abs(loaded.Rate - 1.25) < 0.001, "倍速记住了");
Check(loaded.QualityId == "720p", "清晰度记住了");
Check(!loaded.AutoNext, "连播开关记住了");
Check(loaded.Position("12345678", 3) is >= 12.2 and < 12.3, "进度记住了");
loaded.Forget("12345678", 3);
loaded.Save();
loaded.Flush(TimeSpan.FromSeconds(2));
Check(new PlaybackProgressStore(progressDir).Position("12345678", 3) is null, "看完就不再续播");

var root = Path.Combine(Path.GetTempPath(), "hongguo-proxy-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
await File.WriteAllTextAsync(Path.Combine(root, "player.html"), "<p>player</p>");
var media = Path.Combine(root, "clip.bin");
await File.WriteAllBytesAsync(media, "0123456789"u8.ToArray());

var keySeen = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
var backend = new HttpListener();
var backendPort = FreePort();
backend.Prefixes.Add($"http://127.0.0.1:{backendPort}/");
backend.Start();
var backendLoop = Task.Run(async () =>
{
    while (backend.IsListening)
    {
        HttpListenerContext context;
        try
        {
            context = await backend.GetContextAsync();
        }
        catch (Exception) when (!backend.IsListening)
        {
            break;
        }

        var key = context.Request.Headers["x-api-key"];
        keySeen.TrySetResult(key);
        var path = context.Request.Url?.AbsolutePath ?? "";
        var query = context.Request.Url?.Query ?? "";
        if (query.Contains("redirect", StringComparison.Ordinal))
        {
            context.Response.StatusCode = 302;
            context.Response.RedirectLocation = "http://127.0.0.1:1/evil";
            context.Response.Close();
            continue;
        }

        var body = Encoding.UTF8.GetBytes(path.Contains("/desktop/hls/", StringComparison.Ordinal) ? "PLAYLIST" : "VIDEO");
        context.Response.StatusCode = key == "secret-key" ? 200 : 401;
        context.Response.ContentType = "text/plain";
        context.Response.ContentLength64 = body.Length;
        if (context.Request.HttpMethod != "HEAD")
        {
            await context.Response.OutputStream.WriteAsync(body);
        }

        context.Response.Close();
    }
});

using var proxy = new PlaybackProxy($"http://127.0.0.1:{backendPort}", "secret-key", root);
proxy.Start();
using var http = new HttpClient();

var page = await http.GetStringAsync(proxy.Root + "player/player.html");
Check(page.Contains("player", StringComparison.Ordinal), "播放页能取到");
var unprefixed = await http.GetAsync($"http://127.0.0.1:{proxy.Port}/player/player.html");
Check((int)unprefixed.StatusCode == 404, "没有会话前缀的播放页不可访问");

var playlist = await http.GetStringAsync(proxy.Root + "hls/0123456789abcdef0123456789abcdef/index.m3u8");
Check(playlist == "PLAYLIST", "分片清单被原样转发");
Check(await keySeen.Task == "secret-key", "密钥加在转发请求上，不出现在页面地址里");

var missing = await http.GetAsync(proxy.Root + "hls/not-a-token/index.m3u8");
Check((int)missing.StatusCode == 404, "不合法的分片地址拒绝");

var token = proxy.RegisterFile(media);
var ranged = new HttpRequestMessage(HttpMethod.Get, proxy.Root + "file/" + token);
ranged.Headers.TryAddWithoutValidation("Range", "bytes=2-5");
var rangeResponse = await http.SendAsync(ranged);
var rangeBody = await rangeResponse.Content.ReadAsStringAsync();
Check((int)rangeResponse.StatusCode == 206, "本地文件支持分段");
Check(rangeBody == "2345", "分段内容是请求的那一段");
Check(rangeResponse.Content.Headers.ContentRange?.ToString() == "bytes 2-5/10", "分段响应标明范围");

var streamToken = proxy.RegisterStream("stream?vid=1&quality=best");
var video = await http.GetStringAsync(proxy.Root + "direct/" + streamToken);
Check(video == "VIDEO", "整集串流走代理");

var redirectToken = proxy.RegisterStream("stream?redirect");
var redirected = await http.GetAsync(proxy.Root + "direct/" + redirectToken);
Check((int)redirected.StatusCode == 502, "跳转到别的主机时拒绝跟随");

backend.Close();
try
{
    await backendLoop;
}
catch (Exception)
{
    // 监听关掉时接受循环会退出
}

if (failures.Count > 0)
{
    Console.WriteLine(failures.Count + " failed");
    return 1;
}

Console.WriteLine("all passed");
return 0;

static int FreePort()
{
    var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    probe.Start();
    var port = ((IPEndPoint)probe.LocalEndpoint).Port;
    probe.Stop();
    return port;
}
