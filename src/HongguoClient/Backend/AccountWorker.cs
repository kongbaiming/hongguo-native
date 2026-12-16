using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using HongguoClient.Diagnostics;

namespace HongguoClient.Backend;

/// <summary>账号 worker 返回的业务失败(已由 worker 翻译成中文)。</summary>
public sealed class AccountException : Exception
{
    public AccountException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// 账号 worker 宿主: 拉起后端自带的 phone_account_host.py 并用行协议通信。
///
/// 协议(见 phone_account_host.py):
///   启动后第一行写 {"devicePath": "..."} 初始化;
///   之后每个请求一行 JSON, 每个响应一行 JSON: {"ok":true,"value":...} 或 {"ok":false,"error":"..."}。
///
/// 凭据不会经过这里: worker 只回状态/昵称/二维码文本, UID/cookie/token 都不出进程。
/// </summary>
public sealed class AccountWorker : IDisposable
{
    private readonly JobObject _job = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private bool _disposed;

    public AccountWorker(string backendDirectory, string dataDirectory)
    {
        BackendDirectory = backendDirectory;
        DevicePath = Path.Combine(dataDirectory, "account-device.dpapi");
    }

    public string BackendDirectory { get; }

    /// <summary>账号设备文件路径, 登录成功后账号态存在这里。</summary>
    public string DevicePath { get; }

    public bool IsRunning => _process is { HasExited: false };

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_process is not null)
        {
            throw new InvalidOperationException("账号 worker 已经启动");
        }

        StartProcess();
    }

    private Process StartProcess()
    {
        var python = Path.Combine(BackendDirectory, "python", "python.exe");
        var worker = Path.Combine(BackendDirectory, "phone-account-protocol", "phone_account_host.py");
        if (!File.Exists(python) || !File.Exists(worker))
        {
            throw new FileNotFoundException($"账号组件缺失: {worker}", worker);
        }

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

        startInfo.ArgumentList.Add("-B");
        startInfo.ArgumentList.Add("-X");
        startInfo.ArgumentList.Add("utf8");
        startInfo.ArgumentList.Add(worker);
        startInfo.Environment["PYTHONUTF8"] = "1";
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["NO_PROXY"] = "127.0.0.1,localhost,::1";
        startInfo.Environment["no_proxy"] = "127.0.0.1,localhost,::1";

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动账号 worker");

        try
        {
            // 与后端一样入 Job: 客户端退出不留孤儿
            _job.Assign(process);
            _process = process;
            _ = PumpStandardErrorAsync(process);

            // 初始化行: 只给设备文件路径
            WriteLine(process, new { devicePath = DevicePath });
            return process;
        }
        catch
        {
            _process = null;
            TryKill(process);
            process.Dispose();
            throw;
        }
    }

    /// <summary>发一个请求并等响应。请求串行执行(worker 的 stdout 只能有一个读者)。</summary>
    public async Task<JsonElement> RequestAsync(object request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var process = EnsureProcess();
            try
            {
                WriteLine(process, request);
            }
            catch
            {
                KillCurrentProcess();
                throw;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));

            string? line;
            try
            {
                line = await process.StandardOutput.ReadLineAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                // stdout 行协议没有请求编号: 一旦放弃等待, worker 迟到的响应会错配给下一个请求。
                // 杀掉 worker, 下次请求会重新拉起一个干净的进程。
                var callerCanceled = cancellationToken.IsCancellationRequested;
                KillCurrentProcess();
                if (callerCanceled)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                throw new TimeoutException("账号 worker 响应超时");
            }
            catch
            {
                KillCurrentProcess();
                throw;
            }

            if (line is null)
            {
                KillCurrentProcess();
                throw new InvalidOperationException("账号 worker 意外退出");
            }

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;

            if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
            {
                return root.TryGetProperty("value", out var value) ? value.Clone() : default;
            }

            var message = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                ? error.GetString()
                : "账号操作未完成";
            throw new AccountException(message ?? "账号操作未完成");
        }
        finally
        {
            _gate.Release();
        }
    }

    private Process EnsureProcess()
    {
        if (_process is { HasExited: false } running)
        {
            return running;
        }

        _process?.Dispose();
        _process = null;
        ClientLog.Write("[account] worker 未运行, 重新启动");
        return StartProcess();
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
            process.Dispose();
        }
        catch
        {
            // 进程已退出
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 进程可能已经退出
        }
    }

    private static void WriteLine(Process process, object payload)
    {
        process.StandardInput.WriteLine(JsonSerializer.Serialize(payload));
        process.StandardInput.Flush();
    }

    private static async Task PumpStandardErrorAsync(Process process)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                // worker 的 stderr 只用于排查, 不进 UI
                ClientLog.Write($"[account-worker] {line}");
            }
        }
        catch
        {
            // 进程结束时的读取异常可以忽略
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        var process = _process;
        _process = null;
        try
        {
            if (process is { HasExited: false })
            {
                // 先关 stdin, 让 worker 走正常退出路径(它会清理扫码会话)
                try
                {
                    process.StandardInput.Close();
                    if (!process.WaitForExit(3000))
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    TryKill(process);
                }
            }
        }
        catch
        {
            // 进程可能已经退出
        }
        finally
        {
            // 不 Dispose _gate: 可能还有调用方在等待/在途, 它们进入临界区后会被 _disposed 拦下。
            process?.Dispose();
            _job.Dispose();
        }
    }
}
