using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using HongguoClient.Diagnostics;

namespace HongguoClient.Backend;

/// <summary>
/// 拉起随客户端一起分发的 Python 后端, 并复刻官方外壳的父子握手:
/// 写 "START\n" → 读 "HONGGUO_PORT_V1 &lt;port&gt;"。
/// 鉴权密钥由客户端生成(64 位小写十六进制), 后端据此进入 ephemeral 模式。
/// </summary>
public sealed class BackendHost : IDisposable
{
    private readonly JobObject _job = new();
    private Process? _process;
    private bool _disposed;

    public int Port { get; private set; }

    public string ApiKey { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public string BackendDirectory { get; }

    public string DataDirectory { get; }

    public string LogPath { get; }

    public bool IsRunning => _process is { HasExited: false };

    public BackendHost()
    {
        BackendDirectory = ResolveBackendDirectory();
        DataDirectory = ResolveDataDirectory();
        LogPath = Path.Combine(DataDirectory, "backend-stderr.log");
    }

    private static string ResolveBackendDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("HONGGUO_BACKEND_DIR");
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
        {
            return Path.GetFullPath(configured);
        }

        // 安装态: 后端与 exe 同目录
        var bundled = Path.Combine(AppContext.BaseDirectory, "backend");
        if (Directory.Exists(bundled))
        {
            return bundled;
        }

        throw new DirectoryNotFoundException(
            "找不到后端目录。请确认安装完整, 或设置环境变量 HONGGUO_BACKEND_DIR。");
    }

    private static string ResolveDataDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("HONGGUO_DATA_DIR");
        var root = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "HongguoNative",
                "data")
            : configured;

        var data = Path.GetFullPath(root);
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(Path.Combine(data, "hls"));
        Directory.CreateDirectory(Path.Combine(data, "diagnostics"));
        return data;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_process is not null)
        {
            throw new InvalidOperationException("后端已经启动");
        }

        var python = Path.Combine(BackendDirectory, "python", "python.exe");
        if (!File.Exists(python))
        {
            throw new FileNotFoundException($"后端运行时缺失: {python}", python);
        }

        var config = Path.Combine(BackendDirectory, "config.json");
        if (!File.Exists(config))
        {
            throw new FileNotFoundException($"后端内容配置缺失: {config}", config);
        }

        // 搜索身份走独立文件 + 后端 extra_query, base_query 始终保持官方 9 键。
        // 实测: 往 base_query 加 iid/device_id 会让 desktop_public_player.install()
        // 因键数校验静默返回 False, 连带账号/游客播放适配器与下载模型一起不安装。
        // HONGGUO_IDENTITY=off 可跳过身份准备(搜索不可用, 其余照常)。
        var prepareIdentity = !string.Equals(
            Environment.GetEnvironmentVariable("HONGGUO_IDENTITY"), "off", StringComparison.OrdinalIgnoreCase);

        var searchIdentity = prepareIdentity
            ? await PrepareSearchIdentityAsync(python, cancellationToken)
            : null;

        var startInfo = new ProcessStartInfo(python)
        {
            WorkingDirectory = BackendDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = Encoding.UTF8,
        };

        // 不直接跑 desktop_bootstrap.py: 它只在 desktop_public_player.install() 成功时
        // 才把 phone-account-protocol 放进 sys.path, 而注入身份会让 install() 静默失效,
        // 导致 phone_account_device 导入失败 → 追剧加入/检查更新抛 ModuleNotFoundError → HTTP 503。
        // PYTHONPATH 也救不了: 后端自带的 python 运行时忽略它(实测)。
        // 所以用随客户端分发的包装脚本在 Python 内部补上搜索路径。
        var launcher = Path.Combine(AppContext.BaseDirectory, "Assets", "backend_launch.py");
        if (!File.Exists(launcher))
        {
            throw new FileNotFoundException($"后端启动脚本缺失: {launcher}", launcher);
        }

        startInfo.ArgumentList.Add("-B");
        startInfo.ArgumentList.Add("-X");
        startInfo.ArgumentList.Add("utf8");
        startInfo.ArgumentList.Add(launcher);
        startInfo.ArgumentList.Add(BackendDirectory);

        // 与 dev/host.py 的桌面同构环境保持一致
        startInfo.Environment["PYTHONUTF8"] = "1";
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["PYTHONPATH"] = BackendDirectory;
        startInfo.Environment["HONGGUO_SESSION_API_KEY"] = ApiKey;
        startInfo.Environment["HONGGUO_BACKEND_DATA_DIR"] = DataDirectory;
        startInfo.Environment["HONGGUO_CONTENT_CONFIG"] = config;
        if (searchIdentity is not null)
        {
            startInfo.Environment["HONGGUO_SEARCH_IDENTITY"] = searchIdentity;
        }
        startInfo.Environment["HONGGUO_HLS_WORK_DIR"] = Path.Combine(DataDirectory, "hls");
        startInfo.Environment["HONGGUO_STARTUP_DIAGNOSTIC_DIR"] = Path.Combine(DataDirectory, "diagnostics");
        startInfo.Environment["BIND_HOST"] = "127.0.0.1";
        startInfo.Environment["NO_PROXY"] = "127.0.0.1,localhost,::1";
        startInfo.Environment["no_proxy"] = "127.0.0.1,localhost,::1";

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动后端进程");
        _process = process;

        try
        {
            // 握手前就入 Job: 后端任何时刻崩溃都不会留下签名器孤儿进程
            _job.Assign(process);

            _ = PumpStandardErrorAsync(process);

            // stdout 只能有一个读取者: 握手和后续排水共用同一个循环,
            // 并发读同一个 StreamReader 会抛 "stream is currently in use"。
            var portSource = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = ReadStandardOutputAsync(process, portSource);

            await process.StandardInput.WriteAsync("START\n".AsMemory(), cancellationToken);
            await process.StandardInput.FlushAsync(cancellationToken);

            // WaitAsync 能区分超时(TimeoutException)和调用方取消(OperationCanceledException);
            // 之前把取消也映射成“未在 90 秒内上报端口”, 排障时具有误导性。
            Port = await portSource.Task.WaitAsync(TimeSpan.FromSeconds(90), cancellationToken);
        }
        catch (TimeoutException)
        {
            KillCurrentProcess();
            throw new TimeoutException("后端未在 90 秒内上报端口");
        }
        catch
        {
            // 启动失败/超时/取消都要立刻结束子进程树, 不能等到 Dispose 甚至进程退出。
            KillCurrentProcess();
            throw;
        }
    }

    private void KillCurrentProcess()
    {
        var process = _process;
        _process = null;
        if (process is null)
        {
            return;
        }

        TryKill(process);
        try
        {
            process.WaitForExit(3000);
            process.Dispose();
        }
        catch
        {
            // 进程已退出或句柄已失效
        }
    }

    /// <summary>
    /// 用随客户端分发的脚本确保匿名设备已注册, 并把它的 iid/device_id 写成独立身份文件。
    /// 实测(2026-12-08): 不带已注册设备身份时 /search 被上游回空体; 带上后转通,
    /// 且 /rank、/episodes 不受影响。
    /// 身份只给后端 search() 放进 extra_query, base_query 保持官方 9 键, 播放适配器照常安装。
    /// 失败时返回 null —— 榜单/剧集/播放适配器照常, 只是搜索不可用。
    /// </summary>
    private async Task<string?> PrepareSearchIdentityAsync(string python, CancellationToken cancellationToken)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Assets", "prepare_identity.py");
        if (!File.Exists(script))
        {
            ClientLog.Write($"[identity] 缺少 {script}, 搜索不可用");
            return null;
        }

        var output = Path.Combine(DataDirectory, "search-identity.json");

        var startInfo = new ProcessStartInfo(python)
        {
            WorkingDirectory = BackendDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = Encoding.UTF8,
        };

        startInfo.ArgumentList.Add("-B");
        startInfo.ArgumentList.Add("-X");
        startInfo.ArgumentList.Add("utf8");
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add(BackendDirectory);
        startInfo.ArgumentList.Add(DataDirectory);
        startInfo.ArgumentList.Add(output);

        startInfo.Environment["PYTHONPATH"] = BackendDirectory;
        startInfo.Environment["PYTHONUTF8"] = "1";
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["NO_PROXY"] = "127.0.0.1,localhost,::1";
        startInfo.Environment["no_proxy"] = "127.0.0.1,localhost,::1";

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                ClientLog.Write("[identity] 无法启动身份准备进程, 搜索不可用");
                return null;
            }

            try
            {
                // 入同一个 Job: 客户端异常退出或主后端释放时, 正在探测的身份进程也一起结束
                _job.Assign(process);
            }
            catch (Exception error)
            {
                ClientLog.Error("identity-job", error);
            }

            // 先把两个管道读完再等退出: 只等退出会让子进程卡在写满的缓冲区上。
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));

            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                throw;
            }
            catch (OperationCanceledException)
            {
                ClientLog.Write("[identity] 身份准备超时, 搜索不可用");
                TryKill(process);
                try
                {
                    process.WaitForExit(3000);
                }
                catch
                {
                    // 已退出
                }

                return null;
            }

            var stdout = (await stdoutTask).Trim();
            var stderr = (await stderrTask).Trim();

            if (process.ExitCode != 0 || !File.Exists(output))
            {
                ClientLog.Write($"[identity] 失败 exit={process.ExitCode} out={stdout} err={Tail(stderr)}");
                return null;
            }

            ClientLog.Write($"[identity] 已就绪 {stdout}");
            return output;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            throw;
        }
        catch (Exception error)
        {
            ClientLog.Error("prepare-identity", error);
            TryKill(process);
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static string Tail(string text)
        => text.Length <= 300 ? text : text[^300..];

    private static void TryKill(Process? process)
    {
        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 进程可能已经退出
        }
    }

    private async Task ReadStandardOutputAsync(Process process, TaskCompletionSource<int> portSource)
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (portSource.Task.IsCompleted ||
                    !line.StartsWith("HONGGUO_PORT_V1", StringComparison.Ordinal))
                {
                    continue;
                }

                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 &&
                    int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
                {
                    portSource.TrySetResult(port);
                }
                else
                {
                    portSource.TrySetException(new InvalidOperationException($"无法解析后端端口: {line}"));
                }
            }

            // 后端上报端口后会把 stdout 重定向到 devnull, 读到 EOF 属正常;
            // 只有握手还没完成就 EOF 才是错误。
            portSource.TrySetException(
                new InvalidOperationException($"后端在握手完成前退出, 详见 {LogPath}"));
        }
        catch (Exception error)
        {
            portSource.TrySetException(error);
        }
    }

    private async Task PumpStandardErrorAsync(Process process)
    {
        try
        {
            await using var writer = new StreamWriter(LogPath, append: true, Encoding.UTF8);
            await writer.WriteLineAsync($"--- {DateTimeOffset.Now:O} backend start ---");
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                await writer.WriteLineAsync(line);
            }
        }
        catch
        {
            // 日志失败不能影响主流程
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            if (_process is { HasExited: false } process)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch
        {
            // 进程可能已经退出
        }
        finally
        {
            _process?.Dispose();
            _process = null;
            _job.Dispose();
        }
    }
}
