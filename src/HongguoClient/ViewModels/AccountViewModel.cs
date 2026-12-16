using System.Text.Json;
using System.Windows.Media.Imaging;
using HongguoClient.Backend;
using HongguoClient.Diagnostics;
using HongguoClient.Mvvm;
using HongguoClient.Qr;

namespace HongguoClient.ViewModels;

/// <summary>
/// 账号登录(扫码)。
///
/// 流程: qr_start 拿二维码文本 → 本地渲染成二维码 → 轮询 qr_poll
/// (worker 内部会完成手机确认后的换凭据与身份核对) → identityVerified 后由用户点「确认登录」→ qr_commit。
///
/// 凭据不出 worker 进程: 这里只拿到状态、昵称和二维码文本。
/// </summary>
public sealed class AccountViewModel : ObservableObject, IDisposable
{
    private readonly string _backendDirectory;
    private readonly string _dataDirectory;
    private AccountWorker? _worker;
    private CancellationTokenSource? _pollCancellation;
    private bool _disposed;

    private bool _isAuthenticated;
    private string _displayName = string.Empty;
    private string _statusText = "未登录";
    private bool _isAvailable = true;
    private string? _unavailableReason;
    private BitmapSource? _qrImage;
    private double _qrImageDipSize;
    private string? _qrText;
    private double _displayScale = 1.0;
    private int _expiresIn;
    private bool _isQrActive;
    private bool _identityVerified;
    private string _pendingDisplayName = string.Empty;
    private bool _isBusy;
    private string? _sessionId;
    private string? _lastPhase;

    public AccountViewModel(string backendDirectory, string dataDirectory)
    {
        _backendDirectory = backendDirectory;
        _dataDirectory = dataDirectory;

        StartQrCommand = new AsyncRelayCommand(StartQrAsync, () => !IsBusy && !IsAuthenticated && !IsQrActive);
        CancelQrCommand = new AsyncRelayCommand(CancelQrAsync, () => !IsBusy && IsQrActive);
        CommitCommand = new AsyncRelayCommand(CommitAsync, () => !IsBusy && IsQrActive && IdentityVerified);
        LogoutCommand = new AsyncRelayCommand(LogoutAsync, () => !IsBusy && IsAuthenticated);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
    }

    public AsyncRelayCommand StartQrCommand { get; }

    public AsyncRelayCommand CancelQrCommand { get; }

    public AsyncRelayCommand CommitCommand { get; }

    public AsyncRelayCommand LogoutCommand { get; }

    public AsyncRelayCommand RefreshCommand { get; }

    public bool IsAuthenticated
    {
        get => _isAuthenticated;
        private set
        {
            if (SetProperty(ref _isAuthenticated, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string DisplayName
    {
        get => _displayName;
        private set => SetProperty(ref _displayName, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsAvailable
    {
        get => _isAvailable;
        private set => SetProperty(ref _isAvailable, value);
    }

    public string? UnavailableReason
    {
        get => _unavailableReason;
        private set => SetProperty(ref _unavailableReason, value);
    }

    public BitmapSource? QrImage
    {
        get => _qrImage;
        private set => SetProperty(ref _qrImage, value);
    }

    /// <summary>二维码在界面上应占的逻辑边长(DIP), 与位图物理像素 1:1 对应。</summary>
    public double QrImageDipSize
    {
        get => _qrImageDipSize;
        private set => SetProperty(ref _qrImageDipSize, value);
    }

    /// <summary>
    /// 屏幕 DPI 缩放比变化时调用: 按新的缩放比重画二维码, 保证模块边缘不被采样糊掉。
    /// </summary>
    public void SetDisplayScale(double scale)
    {
        if (scale <= 0 || Math.Abs(scale - _displayScale) < 0.001)
        {
            return;
        }

        _displayScale = scale;
        if (_qrText is not null)
        {
            RenderQr(_qrText);
        }
    }

    private void RenderQr(string qrText)
    {
        var matrix = QrEncoder.Encode(qrText);
        var (bitmap, dipSize) = QrRenderer.RenderForDisplay(matrix, _displayScale);

        QrImage = bitmap;
        QrImageDipSize = dipSize;
        ClientLog.Write(
            $"[account] 二维码 {matrix.GetLength(0)} 模块, 屏幕缩放 {_displayScale:0.##}, 显示 {dipSize:0} DIP");
    }

    /// <summary>二维码剩余秒数, 实测只有 34 秒左右, UI 必须醒目倒计时。</summary>
    public int ExpiresIn
    {
        get => _expiresIn;
        private set => SetProperty(ref _expiresIn, value);
    }

    public bool IsQrActive
    {
        get => _isQrActive;
        private set
        {
            if (SetProperty(ref _isQrActive, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public bool IdentityVerified
    {
        get => _identityVerified;
        private set
        {
            if (SetProperty(ref _identityVerified, value))
            {
                RaiseCommandStates();
            }
        }
    }

    /// <summary>扫码核对通过后、用户确认登录前显示的昵称。</summary>
    public string PendingDisplayName
    {
        get => _pendingDisplayName;
        private set => SetProperty(ref _pendingDisplayName, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RaiseCommandStates();
            }
        }
    }

    private AccountWorker EnsureWorker()
    {
        if (_worker is null)
        {
            _worker = new AccountWorker(_backendDirectory, _dataDirectory);
            _worker.Start();
            ClientLog.Write("[account] worker 已启动");
        }

        return _worker;
    }

    public async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var worker = EnsureWorker();
            var status = await worker.RequestAsync(new { action = "status" });
            ApplyStatus(status);
        }
        catch (Exception error)
        {
            StatusText = error.Message;
            ClientLog.Error("账号状态", error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyStatus(JsonElement status)
    {
        IsAuthenticated = GetBool(status, "authenticated");
        DisplayName = GetString(status, "displayName");
        IsAvailable = status.TryGetProperty("loginAvailable", out var available)
            ? available.ValueKind != JsonValueKind.False
            : true;
        UnavailableReason = GetString(status, "unavailableReason");

        // worker 会在「已登录但没存到本机」这类情况下给一句提醒, 不能吞掉
        var notice = GetString(status, "sessionNotice");
        var suffix = string.IsNullOrEmpty(notice) ? string.Empty : $"（{notice}）";

        StatusText = IsAuthenticated
            ? $"已登录：{DisplayName}{suffix}"
            : IsAvailable
                ? "未登录"
                : UnavailableReason ?? "账号组件不可用";

        ClientLog.Write(
            $"[account] 状态: authenticated={IsAuthenticated} displayName={DisplayName} " +
            $"available={IsAvailable} notice={notice}");
    }

    private async Task StartQrAsync()
    {
        if (IsBusy || IsAuthenticated)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var worker = EnsureWorker();
            var started = await worker.RequestAsync(new { action = "qr_start" });

            _sessionId = GetString(started, "sessionId");
            var qrText = GetString(started, "qrText");
            if (string.IsNullOrEmpty(_sessionId) || string.IsNullOrEmpty(qrText))
            {
                StatusText = "二维码获取失败，请重试";
                return;
            }

            _qrText = qrText;
            _lastPhase = null;
            RenderQr(qrText);
            ExpiresIn = GetInt(started, "expiresIn");
            IdentityVerified = false;
            PendingDisplayName = string.Empty;
            IsQrActive = true;
            StatusText = "请用红果 App 扫描二维码";
            ClientLog.Write($"[account] 二维码已生成, 有效期 {ExpiresIn}s");

            StartPolling();
        }
        catch (Exception error)
        {
            StatusText = error.Message;
            ClientLog.Error("扫码登录", error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void StartPolling()
    {
        StopPolling();
        var cts = new CancellationTokenSource();
        _pollCancellation = cts;
        _ = PollLoopAsync(cts);
    }

    private void StopPolling()
    {
        var cts = _pollCancellation;
        _pollCancellation = null;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 轮询循环已经自行结束
        }
    }

    private async Task PollLoopAsync(CancellationTokenSource cancellation)
    {
        var cancellationToken = cancellation.Token;
        try
        {
            while (!cancellationToken.IsCancellationRequested && IsQrActive && _worker is not null)
            {
                var sessionId = _sessionId;
                if (string.IsNullOrEmpty(sessionId))
                {
                    return;
                }

                try
                {
                    // 不把取消令牌传进 RequestAsync: 取消时若直接放弃读取, worker 迟到的响应会
                    // 错配给 qr_commit/qr_cancel, 或者按工人实现杀掉进程丢掉扫码会话。
                    // 让本次 poll 正常返回, 再检查取消, 后面的 qr_commit 由 worker 的串行队列排在它之后。
                    var snapshot = await _worker.RequestAsync(
                        new { action = "qr_poll", sessionId });

                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    ApplySnapshot(snapshot);

                    if (!IsQrActive)
                    {
                        return;
                    }

                    // worker 自己控制轮询节奏, 这里听它的
                    var retryMs = GetInt(snapshot, "retryAfterMs");
                    await Task.Delay(Math.Max(retryMs, 400), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (AccountException error)
                {
                    // 会话过期/取消等业务失败: 结束本轮扫码
                    StatusText = error.Message;
                    EndQr();
                    return;
                }
                catch (Exception error)
                {
                    StatusText = "扫码状态查询失败，请重新获取二维码";
                    ClientLog.Error("扫码轮询", error);
                    EndQr();
                    return;
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_pollCancellation, cancellation))
            {
                _pollCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private void ApplySnapshot(JsonElement snapshot)
    {
        var phase = GetString(snapshot, "phase");
        ExpiresIn = GetInt(snapshot, "expiresIn");
        IdentityVerified = GetBool(snapshot, "identityVerified");
        PendingDisplayName = GetString(snapshot, "displayName");
        var message = GetString(snapshot, "message");

        if (phase != _lastPhase)
        {
            _lastPhase = phase;
            ClientLog.Write(
                $"[account] 扫码阶段: {phase} identityVerified={IdentityVerified} " +
                $"expiresIn={ExpiresIn} message={message}");
        }

        StatusText = phase switch
        {
            "waiting-for-scan" => "请用红果 App 扫描二维码",
            "waiting-for-confirmation" => "已扫码，请在手机上确认登录",
            "confirmation-received" => "手机已确认，正在换取登录凭据…",
            "exchanging" => "正在换取登录凭据…",
            "credentials-received" => "正在核对账号身份…",
            "verifying-identity" => "正在核对账号身份…",
            "identity-verified" => string.IsNullOrEmpty(PendingDisplayName)
                ? "身份已核对，请确认登录"
                : $"身份已核对：{PendingDisplayName}，请确认登录",
            "expired" => string.IsNullOrEmpty(message) ? "二维码已过期，请重新获取" : message,
            "cancelled" => "已取消扫码",
            "error" => string.IsNullOrEmpty(message) ? "扫码失败，请重新获取" : message,
            _ => "正在处理…",
        };

        // 终态: 停止轮询, 让用户决定是否重新获取
        if (phase is "expired" or "cancelled" or "error")
        {
            ClientLog.Write($"[account] 扫码结束: {phase} {message}");
            EndQr();
        }
    }

    private async Task CommitAsync()
    {
        if (IsBusy || !IdentityVerified || _sessionId is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            StopPolling();
            var worker = EnsureWorker();
            // worker 要求除 qr_start 外的每个动作都带 sessionId, 缺了会报「二维码已更新」
            var status = await worker.RequestAsync(new { action = "qr_commit", sessionId = _sessionId });
            EndQr();
            ApplyStatus(status);
            ClientLog.Write($"[account] 登录成功: {DisplayName}");
        }
        catch (Exception error)
        {
            StatusText = error.Message;
            ClientLog.Error("确认登录", error);
            EndQr();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CancelQrAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            StopPolling();
            if (_worker is not null && _sessionId is not null)
            {
                await _worker.RequestAsync(new { action = "qr_cancel", sessionId = _sessionId });
            }
        }
        catch (Exception error)
        {
            ClientLog.Error("取消扫码", error);
        }
        finally
        {
            EndQr();
            StatusText = "已取消扫码";
            IsBusy = false;
        }
    }

    private async Task LogoutAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var worker = EnsureWorker();
            var status = await worker.RequestAsync(new { action = "logout" });
            ApplyStatus(status);
            ClientLog.Write("[account] 已退出登录");
        }
        catch (Exception error)
        {
            StatusText = error.Message;
            ClientLog.Error("退出登录", error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void EndQr()
    {
        StopPolling();
        IsQrActive = false;
        IdentityVerified = false;
        QrImage = null;
        QrImageDipSize = 0;
        _qrText = null;
        _sessionId = null;
    }

    private static bool GetBool(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.True;

    private static string GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int GetInt(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.Number &&
           value.TryGetInt32(out var number)
            ? number
            : 0;

    private void RaiseCommandStates()
    {
        StartQrCommand.RaiseCanExecuteChanged();
        CancelQrCommand.RaiseCanExecuteChanged();
        CommitCommand.RaiseCanExecuteChanged();
        LogoutCommand.RaiseCanExecuteChanged();
        RefreshCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopPolling();
        _worker?.Dispose();
        _worker = null;
    }
}
