using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HongguoClient.Diagnostics;

namespace HongguoClient.Playback;

/// <summary>
/// 本机播放代理。网页播放器不能给每一段媒体加请求头，而后端分片接口只认 x-api-key。
/// 页面和媒体都走这个只监听 127.0.0.1 的端口，密钥留在进程里，也不会把请求跟到别的主机。
/// </summary>
internal sealed class PlaybackProxy : IDisposable
{
    private static readonly Regex TokenPattern = new("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);
    private static readonly Regex SegmentPattern = new("^seg[0-9]{6}\\.m4s$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Pages = new(StringComparer.Ordinal)
    {
        "player.html",
        "player.js",
        "hls.min.js",
    };

    private readonly string _backendOrigin;
    private readonly string _apiKey;
    private readonly string _assets;
    // 每个代理实例一条随机入口路径: 本机其它进程/网页即使扫到端口, 没有这个前缀也取不到页面或媒体。
    private readonly string _session = NewToken();
    private readonly HttpClient _forward;
    private readonly ConcurrentDictionary<string, string> _files = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _streams = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _handlers = new();
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _shutdown = new();
    private int _port;
    private bool _started;
    private bool _disposed;

    public PlaybackProxy(string backendOrigin, string apiKey, string assetsDirectory)
    {
        if (!Uri.TryCreate(backendOrigin, UriKind.Absolute, out var origin)
            || origin.Scheme != Uri.UriSchemeHttp
            || origin.Host is not ("127.0.0.1" or "localhost")
            || !string.IsNullOrEmpty(origin.UserInfo)
            || !string.IsNullOrEmpty(origin.Query)
            || origin.AbsolutePath is not "/" and not "")
        {
            throw new ArgumentException("播放代理只转发本机后端", nameof(backendOrigin));
        }

        _backendOrigin = origin.GetLeftPart(UriPartial.Authority);
        _apiKey = apiKey;
        _assets = assetsDirectory;
        _forward = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public int Port => _port;

    public string Root => $"http://127.0.0.1:{_port}/{_session}/";

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started)
        {
            return;
        }

        Bind();
        _started = true;
        _listener.IgnoreWriteExceptions = true;
        _ = AcceptLoop();
    }

    public string RegisterFile(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            throw new FileNotFoundException("要播放的本地文件不在了", full);
        }

        var token = NewToken();
        _files[token] = full;
        return token;
    }

    /// <summary>relative 只能是本机后端的 stream 查询，不能是完整网址。</summary>
    public string RegisterStream(string relative)
    {
        if (string.IsNullOrEmpty(relative)
            || !relative.StartsWith("stream?", StringComparison.Ordinal)
            || relative.Contains("://", StringComparison.Ordinal)
            || relative.Contains('\\')
            || relative.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("只代理整集串流", nameof(relative));
        }

        var token = NewToken();
        _streams[token] = relative;
        return token;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _shutdown.Cancel();
        try
        {
            _listener.Close();
        }
        catch (Exception error)
        {
            ClientLog.Error("关闭播放代理", error);
        }

        try
        {
            Task.WhenAll(_handlers.Keys).Wait(TimeSpan.FromMilliseconds(300));
        }
        catch
        {
            // 退出时不等未完成的连接
        }

        _forward.Dispose();
        _shutdown.Dispose();
    }

    private void Bind()
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            try
            {
                _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                _listener.Start();
                _port = port;
                return;
            }
            catch (HttpListenerException)
            {
                _listener.Prefixes.Clear();
            }
        }

        throw new InvalidOperationException("播放代理没有可用端口");
    }

    private async Task AcceptLoop()
    {
        var shutdown = _shutdown.Token;
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception) when (!_listener.IsListening)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (HttpListenerException)
            {
                break;
            }

            var task = HandleAsync(context, shutdown);
            _handlers[task] = 0;
            _ = task.ContinueWith(
                completed => _handlers.TryRemove(completed, out _),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken token)
    {
        try
        {
            var method = context.Request.HttpMethod;
            var path = context.Request.Url?.AbsolutePath ?? "/";
            // 页面取没取流、取了哪一段, 是判断"卡在准备"还是"卡在播放"的关键证据。
            ClientLog.Write($"[proxy] {method} {path}");
            if (method is not ("GET" or "HEAD"))
            {
                await WriteTextAsync(context, 405, "只接受 GET", token);
                return;
            }

            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || !string.Equals(parts[0], _session, StringComparison.Ordinal))
            {
                await WriteTextAsync(context, 404, "没有这个播放地址", token);
                return;
            }

            parts = parts[1..];
            if (parts.Length == 2 && parts[0] == "player" && Pages.Contains(parts[1]))
            {
                await ServeAssetAsync(context, parts[1], method == "HEAD", token);
                return;
            }

            if (parts.Length == 2 && parts[0] == "file" && TokenPattern.IsMatch(parts[1]))
            {
                if (!_files.TryGetValue(parts[1], out var file))
                {
                    await WriteTextAsync(context, 404, "文件不在播放列表里", token);
                    return;
                }

                await ServeFileAsync(context, file, method == "HEAD", token);
                return;
            }

            if (parts.Length == 2 && parts[0] == "direct" && TokenPattern.IsMatch(parts[1]))
            {
                if (!_streams.TryGetValue(parts[1], out var relative))
                {
                    await WriteTextAsync(context, 404, "串流不在播放列表里", token);
                    return;
                }

                await ForwardAsync(context, _backendOrigin + "/" + relative, method, token);
                return;
            }

            if (parts.Length == 3
                && parts[0] == "hls"
                && TokenPattern.IsMatch(parts[1])
                && (parts[2] == "index.m3u8" || parts[2] == "init.mp4" || parts[2] == "all.mp4"
                    || SegmentPattern.IsMatch(parts[2])))
            {
                await ForwardAsync(context, $"{_backendOrigin}/desktop/hls/{parts[1]}/{parts[2]}", method, token);
                return;
            }

            await WriteTextAsync(context, 404, "没有这个播放地址", token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 播放代理正在关闭
        }
        catch (Exception error) when (error is IOException or HttpListenerException)
        {
            // 播放器关掉或拖动时，连接会从半截断开
        }
        catch (Exception error) when (_disposed && error is ObjectDisposedException or HttpRequestException or OperationCanceledException)
        {
            // 退出播放时代理先于页面请求关闭，属于正常收尾
        }
        catch (Exception error)
        {
            ClientLog.Error("播放代理", error);
            try
            {
                await WriteTextAsync(context, 500, "播放代理出错", CancellationToken.None);
            }
            catch (Exception)
            {
                // 响应已经开始写了
            }
        }
        finally
        {
            try
            {
                context.Response.OutputStream.Close();
            }
            catch (Exception)
            {
                // 调用方已经断开
            }
        }
    }

    private async Task ServeAssetAsync(HttpListenerContext context, string name, bool head, CancellationToken token)
    {
        var full = Path.GetFullPath(Path.Combine(_assets, name));
        var root = Path.GetFullPath(_assets + Path.DirectorySeparatorChar);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
        {
            await WriteTextAsync(context, 404, "播放页资源缺失", token);
            return;
        }

        context.Response.StatusCode = 200;
        context.Response.ContentType = name.EndsWith(".html", StringComparison.Ordinal)
            ? "text/html; charset=utf-8"
            : "text/javascript; charset=utf-8";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        await WriteFileAsync(context, full, head, range: false, token);
    }

    private async Task ServeFileAsync(HttpListenerContext context, string path, bool head, CancellationToken token)
    {
        if (!File.Exists(path))
        {
            await WriteTextAsync(context, 404, "本地文件不在了", token);
            return;
        }

        context.Response.ContentType = "video/mp4";
        context.Response.Headers["Accept-Ranges"] = "bytes";
        context.Response.Headers["Cache-Control"] = "no-store";
        await WriteFileAsync(context, path, head, range: true, token);
    }

    private static async Task WriteFileAsync(
        HttpListenerContext context,
        string path,
        bool head,
        bool range,
        CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        var length = input.Length;
        long start = 0;
        var end = length == 0 ? 0 : length - 1;
        var partial = false;

        if (range && context.Request.Headers["Range"] is string header)
        {
            switch (ParseRange(header, length, out start, out end))
            {
                case RangeRead.Invalid:
                    context.Response.StatusCode = 416;
                    context.Response.Headers["Content-Range"] = $"bytes */{length}";
                    context.Response.ContentLength64 = 0;
                    return;
                case RangeRead.Partial:
                    partial = true;
                    context.Response.StatusCode = 206;
                    context.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{length}";
                    break;
            }
        }

        if (!partial)
        {
            context.Response.StatusCode = 200;
        }

        var count = length == 0 ? 0 : end - start + 1;
        context.Response.ContentLength64 = count;
        if (head || count == 0)
        {
            return;
        }

        input.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        var left = count;
        while (left > 0)
        {
            var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), token);
            if (read == 0)
            {
                break;
            }

            await context.Response.OutputStream.WriteAsync(buffer.AsMemory(0, read), token);
            left -= read;
        }
    }

    private async Task ForwardAsync(HttpListenerContext context, string url, string method, CancellationToken token)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (!string.IsNullOrEmpty(_apiKey))
        {
            request.Headers.TryAddWithoutValidation("x-api-key", _apiKey);
        }

        if (context.Request.Headers["Range"] is string range && range.Length <= 200)
        {
            request.Headers.TryAddWithoutValidation("Range", range);
        }

        using var upstream = await _forward.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        var status = (int)upstream.StatusCode;
        if (status is not 200 and not 206)
        {
            ClientLog.Write($"[proxy] 上游返回 {status} {url.Split('?')[0]}");
        }

        if (status is >= 300 and < 400)
        {
            // 不跟随跳转: 跳走之后密钥可能被送到别的主机, 页面也会离开本机代理。
            await WriteTextAsync(context, 502, "播放地址发生了跳转，已拒绝跟随", token);
            return;
        }

        context.Response.StatusCode = status;
        CopyHeader(upstream.Content.Headers.ContentType?.ToString(), "Content-Type", context.Response);
        if (upstream.Content.Headers.ContentLength is long contentLength)
        {
            context.Response.ContentLength64 = contentLength;
        }

        foreach (var name in new[] { "Content-Range", "Accept-Ranges", "Cache-Control" })
        {
            if (upstream.Headers.TryGetValues(name, out var values)
                || upstream.Content.Headers.TryGetValues(name, out values))
            {
                context.Response.Headers[name] = string.Join(", ", values);
            }
        }

        if (method == "HEAD")
        {
            return;
        }

        await upstream.Content.CopyToAsync(context.Response.OutputStream, token);
    }

    private static void CopyHeader(string? value, string name, HttpListenerResponse response)
    {
        if (!string.IsNullOrEmpty(value))
        {
            response.Headers[name] = value;
        }
    }

    private static async Task WriteTextAsync(
        HttpListenerContext context,
        int status,
        string text,
        CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        if (context.Request.HttpMethod != "HEAD")
        {
            await context.Response.OutputStream.WriteAsync(bytes, token);
        }
    }

    private static RangeRead ParseRange(string header, long length, out long start, out long end)
    {
        start = 0;
        end = length == 0 ? 0 : length - 1;
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || header.Contains(','))
        {
            return RangeRead.Invalid;
        }

        var spec = header["bytes=".Length..];
        var dash = spec.IndexOf('-');
        if (dash <= 0 && (dash != 0 || spec.Length < 2))
        {
            return RangeRead.Invalid;
        }

        var left = spec[..dash];
        var right = spec[(dash + 1)..];
        if (left.Length == 0)
        {
            if (!long.TryParse(right, out var suffix) || suffix <= 0)
            {
                return RangeRead.Invalid;
            }

            if (length == 0)
            {
                return RangeRead.Invalid;
            }

            start = Math.Max(0, length - suffix);
            end = length - 1;
            return RangeRead.Partial;
        }

        if (!long.TryParse(left, out start) || start < 0)
        {
            return RangeRead.Invalid;
        }

        if (length == 0 || start >= length)
        {
            return RangeRead.Invalid;
        }

        if (right.Length == 0)
        {
            end = length - 1;
        }
        else if (!long.TryParse(right, out end) || end < start)
        {
            return RangeRead.Invalid;
        }

        end = Math.Min(end, length - 1);
        return RangeRead.Partial;
    }

    private static string NewToken()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private enum RangeRead
    {
        Invalid,
        Partial,
    }
}
