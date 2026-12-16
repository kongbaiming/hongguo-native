using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using HongguoClient.Api;
using HongguoClient.Converters;
using HongguoClient.Diagnostics;
using HongguoClient.Playback;
using HongguoClient.ViewModels;
using Microsoft.Web.WebView2.Core;

namespace HongguoClient;

/// <summary>
/// 播放器。在线走后端的分片会话, 边转边播; 分片起不来时退回整集解密。
/// 已经下载到本地的文件直接播, 不再向后端要源。
/// </summary>
public partial class PlayerWindow : UserControl
{
    private static readonly Regex SeriesPattern = new("^[0-9]{8,24}$", RegexOptions.CultureInvariant);
    private static readonly Regex QualityPattern = new("^[a-z0-9_-]{1,32}$", RegexOptions.CultureInvariant);
    private static readonly double[] Speeds = [0.5, 0.75, 1, 1.25, 1.5, 2];
    private static readonly Brush TickIdleBrush = CreateTickBrush();

    private readonly DispatcherTimer _clock;
    private readonly DispatcherTimer _hideTimer;
    private readonly DispatcherTimer _prefsTimer;
    private PlaybackRequest? _request;
    private PlaybackEpisode? _current;
    private PlaybackProxy? _proxy;
    private PlaybackProgressStore? _store;
    private CancellationTokenSource _loadCts = new();
    private CancellationTokenSource? _autoNextCts;
    private TaskCompletionSource<bool>? _pageReady;
    private PlaybackMode _mode;
    private string? _hlsId;
    private string? _pendingSeekFrom;
    private string? _qualityId;
    private bool _hasStartOverride;
    private double _startOverride;
    private double _origin;
    private double _seekable;
    private double _absolute;
    private double _timeline;
    private double _volume = 0.9;
    private double _rate = 1;
    private double _elementSeek = -1;
    private int _generation;
    private int _mediaToken;
    private int _acceptToken;
    private bool _loaded;
    private bool _surfaceReady;
    private bool _booting;
    private bool _web;
    private bool _webHooksInstalled;
    private string? _proxyRoot;
    private bool _closing;
    private bool _playing;
    private bool _scrubbing;
    private bool _applyingUi;
    private bool _fillingChoices;
    private bool _prefsApplied;
    private bool _muted;
    private bool _fullscreen;
    private bool _episodesOpen;
    private bool _atEnd;
    private WindowState _savedState;
    private DateTime _lastProgressSave = DateTime.MinValue;

    // 播放台浮层与互动层
    private readonly ObservableCollection<CommentItem> _comments = new();
    private readonly ObservableCollection<PlaybackEpisode> _episodePage = new();
    private DispatcherTimer? _toastTimer;
    private bool _danmakuEnabled = true;
    private bool _commentsOpen;
    private const int EpisodePageSize = 60;
    private int _episodePageStart;

    /// <summary>用户点关闭 / Esc 退出播放时通知宿主主窗口。</summary>
    public event Action? ExitRequested;

    /// <summary>用户点「小窗」：宿主把播放器挪到置顶小窗，主窗回浏览页。</summary>
    public event Action? PipRequested;

    /// <summary>小窗内点「还原」：宿主把播放器收回全页播放。</summary>
    public event Action? PipExpandRequested;

    private bool _pipMode;
    private bool _suspendUnloadShutdown;
    private bool _skipNextLoadOnLoaded;

    public PlayerWindow()
    {
        InitializeComponent();
        _applyingUi = true;
        VolumeSlider.Value = _volume * 100;
        _applyingUi = false;

        _fillingChoices = true;
        QualityBox.Items.Add(new QualityChoice(null, "自动"));
        QualityBox.SelectedIndex = 0;
        foreach (var speed in Speeds)
        {
            SpeedBox.Items.Add(new SpeedChoice(speed));
        }

        SpeedBox.SelectedItem = SpeedBox.Items.OfType<SpeedChoice>().First(item => item.Value == 1);
        _fillingChoices = false;

        _clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _clock.Tick += (_, _) => SampleElement();

        // 规范：鼠标静止 3 秒后控件淡出
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            HideChrome();
        };
        // 音量/倍速/清晰度连续变化时合并写盘，避免拖动滑杆每个 tick 都同步序列化。
        _prefsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _prefsTimer.Tick += (_, _) => FlushPrefs();

        CommentsList.ItemsSource = _comments;
        // 评论/弹幕/广告还没有真实后端接口, 不展示假数据和伪造的“已发布/已解锁”。
        CommentInput.IsEnabled = false;
        CommentInput.ToolTip = "评论功能暂未接入";
        SendCommentButton.IsEnabled = false;
        SendCommentButton.ToolTip = "评论功能暂未接入";
        CommentsEmpty.Visibility = Visibility.Visible;
        DanmakuButton.IsEnabled = false;
        DanmakuButton.ToolTip = "弹幕功能暂未接入";

        TopBar.MouseEnter += (_, _) => ShowChrome();
        ControlBar.MouseEnter += (_, _) => ShowChrome();
        StageFrame.MouseLeftButtonUp += (_, _) => TogglePlay();
        IsVisibleChanged += (_, _) => SyncTimers();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public void Enqueue(PlaybackRequest request)
    {
        if (_closing)
        {
            // 同一控件再次进播：解除上次退出状态
            _closing = false;
            _loadCts.Dispose();
            _loadCts = new CancellationTokenSource();
        }

        _request = request;
        _store ??= new PlaybackProgressStore(request.DataDirectory);
        ApplyPreferences();
        ApplyChromeContent(request);
        if (_loaded)
        {
            _ = KickAsync();
        }
    }

    private void ApplyChromeContent(PlaybackRequest request)
    {
        DetailTitleText.Text = request.SeriesTitle;
        DetailDescText.Text = request.Episodes.Count > 0
            ? $"共 {request.Episodes.Count} 集 · 全部可播"
            : string.Empty;
        StatusText.Text = string.IsNullOrEmpty(request.SeriesTitle)
            ? "正在播放"
            : "正在播放 · " + request.SeriesTitle;
        BuildTicks(request.Episodes.Count);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        SyncTimers();
        if (_skipNextLoadOnLoaded)
        {
            // 主窗/小窗挪动时会再次 Loaded，不要重拉会话打断正在播的画面
            _skipNextLoadOnLoaded = false;
            return;
        }

        if (_request is not null)
        {
            _ = KickAsync();
        }
    }

    private async Task KickAsync()
    {
        if (_request is null)
        {
            return;
        }

        if (!_surfaceReady)
        {
            if (_booting)
            {
                return;
            }

            _booting = true;
            try
            {
                await EnsureSurfaceAsync();
                _surfaceReady = true;
            }
            catch (Exception error)
            {
                ClientLog.Error("播放器初始化", error);
                StatusText.Text = "播放器初始化失败：" + error.Message;
                return;
            }
            finally
            {
                _booting = false;
            }
        }

        if (_request is not null)
        {
            await LoadRequestAsync(_request);
        }
    }

    /// <summary>只有真正在播放且界面可见时才运行 250ms 采样定时器。</summary>
    private void SyncTimers()
    {
        var shouldRun = _loaded && !_closing && _playing && IsVisible;
        if (shouldRun)
        {
            if (!_clock.IsEnabled)
            {
                _clock.Start();
            }
        }
        else if (_clock.IsEnabled)
        {
            _clock.Stop();
        }
    }

    private async Task EnsureSurfaceAsync()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "Assets", "player");
        var assetsReady = File.Exists(Path.Combine(assets, "player.html"))
                          && File.Exists(Path.Combine(assets, "player.js"))
                          && File.Exists(Path.Combine(assets, "hls.min.js"));
        if (!assetsReady)
        {
            UseElement();
            ClientLog.Write("[player] 播放页资源缺失，使用系统播放器");
            return;
        }

        var api = _request?.Api;
        var origin = api is null ? "http://127.0.0.1:9" : $"http://127.0.0.1:{api.Port}";
        PlaybackProxy? proxy = null;
        try
        {
            proxy = new PlaybackProxy(origin, api?.ApiKey ?? string.Empty, assets);
            proxy.Start();
            await InitWebAsync(proxy);
            _proxy = proxy;
            _web = true;
            _surfaceReady = true;
            WebPlayer.Visibility = Visibility.Visible;
            Player.Visibility = Visibility.Collapsed;
            ControlBar.Visibility = Visibility.Collapsed;
            ClientLog.Write($"[player] 分片播放页就绪，代理端口 {proxy.Port}");
        }
        catch (Exception error)
        {
            ClientLog.Error("播放页", error);
            proxy?.Dispose();
            _proxy = null;
            _web = false;
            WebPlayer.Visibility = Visibility.Collapsed;
            Player.Visibility = Visibility.Visible;
            ControlBar.Visibility = Visibility.Visible;
        }
    }

    private async Task InitWebAsync(PlaybackProxy proxy)
    {
        _proxyRoot = proxy.Root;
        var cache = Path.Combine(
            _request?.DataDirectory ?? Path.Combine(Path.GetTempPath(), "HongguoNative"),
            "webview2");
        Directory.CreateDirectory(cache);
        if (WebPlayer.CoreWebView2 is null)
        {
            // 用户点的是另一个窗口里的「播放」, 网页里没有手势, 不放开自动播放就没有声音。
            // 窗口被别的窗口盖住时, 浏览器会把页面当后台处理, 媒体元素可能干脆不去取数据。
            var options = new CoreWebView2EnvironmentOptions(
                "--autoplay-policy=no-user-gesture-required " +
                "--disable-backgrounding-occluded-windows " +
                "--disable-renderer-backgrounding " +
                "--disable-background-timer-throttling " +
                "--disable-features=CalculateNativeWinOcclusion");
            var environment = await CoreWebView2Environment.CreateAsync(null, cache, options);
            await WebPlayer.EnsureCoreWebView2Async(environment);
        }

        var core = WebPlayer.CoreWebView2
            ?? throw new InvalidOperationException("WebView2 初始化后仍不可用");
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        if (!_webHooksInstalled)
        {
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.NavigationStarting += (_, args) =>
            {
                var root = _proxyRoot;
                if (args.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
                    || (root is not null && args.Uri.StartsWith(root, StringComparison.Ordinal)))
                {
                    return;
                }

                args.Cancel = true;
            };
            _webHooksInstalled = true;
        }

        _pageReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        core.WebMessageReceived -= OnWebMessage;
        core.WebMessageReceived += OnWebMessage;
        core.Navigate(proxy.Root + "player/player.html");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _loadCts.Token);
        try
        {
            await _pageReady.Task.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException("播放页没有在 8 秒内就绪");
        }
    }

    private void ApplyPreferences()
    {
        if (_prefsApplied || _store is null)
        {
            return;
        }

        _prefsApplied = true;
        _volume = _store.Volume;
        _muted = _store.Muted;
        _rate = _store.Rate;
        _qualityId = _store.QualityId is not null && QualityPattern.IsMatch(_store.QualityId)
            ? _store.QualityId
            : null;
        _applyingUi = true;
        VolumeSlider.Value = _volume * 100;
        AutoNextBox.IsChecked = _store.AutoNext;
        var speed = SpeedBox.Items.OfType<SpeedChoice>()
            .FirstOrDefault(item => Math.Abs(item.Value - _rate) < 0.01);
        if (speed is null)
        {
            _rate = 1;
            speed = SpeedBox.Items.OfType<SpeedChoice>().First(item => item.Value == 1);
        }

        SpeedBox.SelectedItem = speed;
        UpdateMuteButton();
        _applyingUi = false;
    }

    private async Task LoadRequestAsync(PlaybackRequest request)
    {
        _request = request;
        RebuildEpisodePage(request.EpisodeIndex);
        var episode = request.Episodes.FirstOrDefault(item => item.Index == request.EpisodeIndex)
                      ?? request.Episodes.FirstOrDefault();
        if (episode is null)
        {
            StatusText.Text = "没有可播放的集。";
            return;
        }

        await LoadEpisodeAsync(episode);
    }

    private void RebuildEpisodePage(int ensureIndex)
    {
        var all = _request?.Episodes;
        if (all is null || all.Count == 0)
        {
            _episodePageStart = 0;
            _episodePage.Clear();
            EpisodesList.ItemsSource = _episodePage;
            SyncEpisodePagerUi();
            return;
        }

        var ensurePos = 0;
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].Index == ensureIndex)
            {
                ensurePos = i;
                break;
            }
        }

        var start = Math.Max(0, ensurePos - (EpisodePageSize / 4));
        var end = Math.Min(all.Count, start + EpisodePageSize);
        start = Math.Max(0, end - EpisodePageSize);
        ShowEpisodePage(start);
    }

    private void ShowEpisodePage(int start)
    {
        var all = _request?.Episodes;
        _episodePage.Clear();
        if (all is null || all.Count == 0)
        {
            _episodePageStart = 0;
            EpisodesList.ItemsSource = _episodePage;
            SyncEpisodePagerUi();
            return;
        }

        start = Math.Clamp(start, 0, Math.Max(0, all.Count - 1));
        var end = Math.Min(all.Count, start + EpisodePageSize);
        // 末页不足一页时仍尽量铺满，避免只能往前
        if (end - start < EpisodePageSize && all.Count > EpisodePageSize)
        {
            start = Math.Max(0, end - EpisodePageSize);
        }

        _episodePageStart = start;
        for (var i = start; i < end; i++)
        {
            _episodePage.Add(all[i]);
        }

        EpisodesList.ItemsSource = _episodePage;
        SyncEpisodePagerUi();
        if (_current is not null && _episodePage.Contains(_current))
        {
            _applyingUi = true;
            EpisodesList.SelectedItem = _current;
            _applyingUi = false;
            EpisodesList.ScrollIntoView(_current);
        }
        else if (_episodePage.Count > 0)
        {
            EpisodesList.ScrollIntoView(_episodePage[0]);
        }
    }

    private void SyncEpisodePagerUi()
    {
        var all = _request?.Episodes;
        var total = all?.Count ?? 0;
        var hasBefore = _episodePageStart > 0;
        var hasAfter = total > 0 && _episodePageStart + _episodePage.Count < total;
        if (EpisodeEarlierButton is not null)
        {
            EpisodeEarlierButton.IsEnabled = hasBefore;
            EpisodeEarlierButton.Opacity = hasBefore ? 1 : 0.45;
        }

        if (EpisodeLaterButton is not null)
        {
            EpisodeLaterButton.IsEnabled = hasAfter;
            EpisodeLaterButton.Opacity = hasAfter ? 1 : 0.45;
        }

        if (EpisodeHomeButton is not null)
        {
            EpisodeHomeButton.IsEnabled = hasBefore;
            EpisodeHomeButton.Opacity = hasBefore ? 1 : 0.45;
        }

        if (EpisodeRangeText is null)
        {
            return;
        }

        if (_episodePage.Count == 0 || all is null)
        {
            EpisodeRangeText.Text = "暂无剧集";
            return;
        }

        var from = _episodePage[0].Index;
        var to = _episodePage[^1].Index;
        EpisodeRangeText.Text = total <= EpisodePageSize
            ? $"共 {total} 集 · 点选即播"
            : $"第 {from}–{to} 集 / 共 {total}";
    }

    private void OnEpisodeEarlierClick(object sender, RoutedEventArgs e)
        => ShowEpisodePage(_episodePageStart - EpisodePageSize);

    private void OnEpisodeLaterClick(object sender, RoutedEventArgs e)
        => ShowEpisodePage(_episodePageStart + EpisodePageSize);

    private void OnEpisodeHomeClick(object sender, RoutedEventArgs e)
        => ShowEpisodePage(0);

    private void OnEpisodeJumpKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        JumpEpisodePage();
    }

    private void OnEpisodeJumpClick(object sender, RoutedEventArgs e) => JumpEpisodePage();

    private void JumpEpisodePage()
    {
        var all = _request?.Episodes;
        if (all is null || all.Count == 0)
        {
            return;
        }

        if (!int.TryParse(EpisodeJumpBox.Text.Trim(), out var index) || index < 1)
        {
            ShowToast("请输入有效集号");
            return;
        }

        var pos = -1;
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].Index == index)
            {
                pos = i;
                break;
            }
        }

        if (pos < 0)
        {
            ShowToast($"没有第 {index} 集");
            return;
        }

        ShowEpisodePage(Math.Max(0, pos - (EpisodePageSize / 4)));
        var target = all[pos];
        _applyingUi = true;
        EpisodesList.SelectedItem = target;
        _applyingUi = false;
        EpisodesList.ScrollIntoView(target);
        ClientLog.Write($"[player] 选集跳转到第 {index} 集");
    }

    private async Task LoadEpisodeAsync(PlaybackEpisode episode)
    {
        if (_closing)
        {
            return;
        }

        CancelAutoNext();
        _atEnd = false;
        var generation = ++_generation;
        _loadCts.Cancel();
        _loadCts.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;
        _acceptToken = 0;
        _mode = PlaybackMode.None;
        _current = episode;
        UpdateChrome();

        var handoff = _pendingSeekFrom;
        var oldId = _hlsId;
        _hlsId = null;
        var keepHandoff = handoff is not null
                          && string.IsNullOrEmpty(episode.LocalFile)
                          && oldId == handoff;
        if (!keepHandoff)
        {
            _pendingSeekFrom = null;
        }

        if (oldId is not null && _request?.Api is HongguoApi api)
        {
            await ReleaseQuiet(api, oldId, keepHandoff);
        }

        if (generation != _generation || _closing)
        {
            return;
        }

        var start = TakeStart(episode);
        if (episode.DurationSeconds > 0)
        {
            _timeline = episode.DurationSeconds;
        }

        _absolute = start;
        _origin = 0;
        _seekable = 0;
        SetSlider(start, _timeline);
        StatusText.Text = start > 3
            ? $"从 {Clock(start)} 继续，正在准备{episode.Label}…"
            : $"正在准备{episode.Label}…";

        try
        {
            if (!string.IsNullOrEmpty(episode.LocalFile))
            {
                await PlayFileAsync(episode, start, generation, ct);
            }
            else
            {
                await PlayOnlineAsync(episode, start, generation, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 切集或拖出窗口时, 上一轮准备作废。
            if (!ct.IsCancellationRequested && generation == _generation && !_closing)
            {
                // 没人切集也没人关窗, 却走到了这里: 以前会一直停在"正在准备"。
                ClientLog.Write("[player] 播放准备意外中断");
                StatusText.Text = "播放准备被中断，请再点一次播放。";
            }
        }
        catch (Exception error)
        {
            if (generation == _generation && !_closing)
            {
                StatusText.Text = error.Message;
                ClientLog.Error("播放", error);
            }
        }
    }

    private async Task PlayFileAsync(PlaybackEpisode episode, double start, int generation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(episode.LocalFile))
        {
            StatusText.Text = "本地文件不在了。";
            return;
        }

        _mode = PlaybackMode.File;
        _origin = 0;
        QualityBox.IsEnabled = false;
        if (_web && _proxy is not null)
        {
            SilenceElement();
            var token = _proxy.RegisterFile(episode.LocalFile!);
            PostOpen("open-file", _proxy.Root + "file/" + token, start);
        }
        else
        {
            PlayElement(new Uri(episode.LocalFile!), start);
        }

        if (generation == _generation)
        {
            ClientLog.Write($"[player] 本地文件 第 {episode.Index} 集");
        }

        await Task.CompletedTask;
    }

    private async Task PlayOnlineAsync(PlaybackEpisode episode, double start, int generation, CancellationToken ct)
    {
        var request = _request;
        var api = request?.Api;
        if (api is null || request is null)
        {
            StatusText.Text = "后端还没就绪，不能在线播放。";
            return;
        }

        QualityBox.IsEnabled = true;
        if (CanUseHls(request, episode))
        {
            _ = LoadQualitiesAsync(api, request.SeriesId!, episode.Index, generation, ct);
        }

        if (_web && _proxy is not null && CanUseHls(request, episode))
        {
            var played = await TryHlsAsync(api, request, episode, start, generation, ct);
            if (played || generation != _generation)
            {
                return;
            }
        }

        await PlayDirectAsync(api, request, episode, start, generation, ct);
    }

    private async Task<bool> TryHlsAsync(
        HongguoApi api,
        PlaybackRequest request,
        PlaybackEpisode episode,
        double start,
        int generation,
        CancellationToken ct)
    {
        var quality = _qualityId;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            string? created = null;
            try
            {
                var seekFrom = attempt == 1 ? _pendingSeekFrom : null;
                _pendingSeekFrom = null;
                if (start <= 0)
                {
                    seekFrom = null;
                }

                created = await api.CreateHlsSessionAsync(
                    request.SeriesId!, episode.Index, start, quality, seekFrom, ct);
                ClientLog.Write(
                    $"[player] 分片会话 {created} 第 {episode.Index} 集 起点 {start:0.#}s 清晰度 {quality ?? "自动"}");
                var ready = await WaitUntilReadyAsync(api, created, generation, ct);
                if (generation != _generation)
                {
                    await ReleaseQuiet(api, created, false);
                    return true;
                }

                if (ready.Failure is not null)
                {
                    var code = ready.Failure;
                    await ReleaseQuiet(api, created, false);
                    created = null;
                    ClientLog.Write($"[player] 分片失败 {code}");
                    if (attempt == 1 && quality is not null && !PlaybackPlan.IsTerminal(code))
                    {
                        quality = null;
                        _qualityId = null;
                        SelectQualitySilent(null);
                        StatusText.Text = "这个清晰度不可用，改用自动再试一次。";
                        continue;
                    }

                    StatusText.Text = PlaybackPlan.DescribeFailure(code);
                    return PlaybackPlan.IsTerminal(code);
                }

                _hlsId = created;
                _mode = PlaybackMode.Hls;
                _origin = ready.Origin;
                _seekable = 0;
                if (ready.Duration is > 0)
                {
                    _timeline = ready.Duration.Value;
                }

                SetSlider(_origin, _timeline);
                PostOpenHls(created);
                ClientLog.Write($"[player] 已送播放页 {created}");
                StatusText.Text = "正在播放";
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 不是切集也不是关窗: 请求自己超时了。以前会被当成"用户取消"吞掉,
                // 界面就永远停在"正在准备"。
                if (created is not null)
                {
                    await ReleaseQuiet(api, created, false);
                }

                ClientLog.Write("[player] 分片准备请求超时，改走整集");
                if (generation == _generation)
                {
                    StatusText.Text = "准备播放超时，改为整集播放。";
                }

                return false;
            }
            catch (OperationCanceledException)
            {
                if (created is not null)
                {
                    await ReleaseQuiet(api, created, false);
                }

                throw;
            }
            catch (ApiException error) when (error.StatusCode is 404 or 405 or 503)
            {
                if (created is not null)
                {
                    await ReleaseQuiet(api, created, false);
                }

                ClientLog.Write($"[player] 分片通道 HTTP {error.StatusCode}，改走整集");
                _pendingSeekFrom = null;
                return false;
            }
            catch (ApiException error)
            {
                if (created is not null)
                {
                    await ReleaseQuiet(api, created, false);
                }

                ClientLog.Write($"[player] 分片准备失败: {error.Message}");
                if (generation == _generation)
                {
                    StatusText.Text = error.Message;
                }

                return true;
            }
            catch (TimeoutException error)
            {
                if (created is not null)
                {
                    await ReleaseQuiet(api, created, false);
                }

                ClientLog.Write($"[player] 分片准备超时，改走整集: {error.Message}");
                if (generation == _generation)
                {
                    StatusText.Text = error.Message;
                }

                return false;
            }
        }

        return false;
    }

    private async Task<HlsReady> WaitUntilReadyAsync(
        HongguoApi api, string id, int generation, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        var failures = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("准备播放超过 90 秒，还没有可播片段。");
            }

            HlsStatus status;
            try
            {
                // 后端的长轮询最多等 1.5 秒, 单次查询自己带上限, 卡住不该拖满 HttpClient 的 120 秒。
                using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
                poll.CancelAfter(TimeSpan.FromSeconds(10));
                status = await api.GetHlsStatusAsync(id, poll.Token);
                failures = 0;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (++failures >= 6)
                {
                    throw new TimeoutException("查询播放进度连续超时，请再点一次播放。");
                }

                ClientLog.Write($"[player] 状态轮询超时，重试 {failures}/6");
                continue;
            }
            catch (System.Net.Http.HttpRequestException error)
            {
                if (++failures >= 6)
                {
                    throw new TimeoutException("查询播放进度连续失败：" + error.Message);
                }

                ClientLog.Write($"[player] 状态轮询失败，重试 {failures}/6: {error.Message}");
                continue;
            }

            if (generation != _generation)
            {
                throw new OperationCanceledException();
            }

            ShowPreparation(status);
            if (string.Equals(status.State, "failed", StringComparison.OrdinalIgnoreCase))
            {
                return new HlsReady { Failure = status.FailureCode ?? "processing" };
            }

            if (status.PlaylistReady)
            {
                ClientLog.Write(
                    $"[player] 分片就绪 {id} 起点 {status.WindowOrigin ?? status.StartSeconds:0.#}s 时长 {status.Duration:0.#}s");
                return new HlsReady
                {
                    Origin = status.WindowOrigin ?? status.StartSeconds,
                    Duration = status.Duration,
                };
            }
        }
    }

    private void ShowPreparation(HlsStatus status)
    {
        var stage = status.Preparation?.Stage switch
        {
            "resolving" => "正在确认片源",
            "downloading" => "正在下载片源",
            "preparing" => "正在生成可播片段",
            _ => "正在准备",
        };
        var preparation = status.Preparation;
        if (preparation is { DownloadedBytes: > 0 })
        {
            var done = preparation.DownloadedBytes / 1048576d;
            stage += preparation.TotalBytes > 0
                ? $" {done:0.0} / {preparation.TotalBytes / 1048576d:0.0} MB"
                : $" {done:0.0} MB";
        }

        StatusText.Text = stage + "…";
    }

    private async Task PlayDirectAsync(
        HongguoApi api,
        PlaybackRequest request,
        PlaybackEpisode episode,
        double start,
        int generation,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (generation != _generation)
        {
            return;
        }

        _mode = PlaybackMode.Direct;
        _origin = 0;
        _hlsId = null;
        StatusText.Text = "分片播放不可用，改为整集解密。解密完才会出画面。";
        ClientLog.Write($"[player] 整集解密 第 {episode.Index} 集");
        if (_proxy is not null)
        {
            var token = _proxy.RegisterStream(
                api.BuildEpisodeStreamPath(episode.Vid, request.SeriesId, episode.Index, _qualityId));
            if (_web)
            {
                SilenceElement();
                PostOpen("open-file", _proxy.Root + "direct/" + token, start);
            }
            else
            {
                // 即使网页播放页不可用，系统播放器也尽量走代理，避免 api_key 出现在媒体地址里。
                PlayElement(new Uri(_proxy.Root + "direct/" + token), start);
            }
        }
        else
        {
            PlayElement(
                new Uri(api.BuildEpisodeStreamUrl(episode.Vid, request.SeriesId, episode.Index, _qualityId)),
                start);
        }

        await Task.CompletedTask;
    }

    private async Task LoadQualitiesAsync(
        HongguoApi api, string seriesId, int episode, int generation, CancellationToken ct)
    {
        try
        {
            var options = await api.GetQualitiesAsync(seriesId, episode, ct);
            if (generation != _generation || _closing)
            {
                return;
            }

            FillQualities(options);
        }
        catch (OperationCanceledException)
        {
            // 切走了
        }
        catch (Exception error)
        {
            ClientLog.Write($"[player] 清晰度列表不可用: {error.Message}");
        }
    }

    private void FillQualities(IReadOnlyList<QualityOption> options)
    {
        _fillingChoices = true;
        QualityBox.Items.Clear();
        QualityBox.Items.Add(new QualityChoice(null, "自动"));
        foreach (var option in options)
        {
            if (string.IsNullOrEmpty(option.Id) || !QualityPattern.IsMatch(option.Id))
            {
                continue;
            }

            QualityBox.Items.Add(new QualityChoice(option.Id, $"{option.Id} · {option.Width}×{option.Height}"));
        }

        if (!string.IsNullOrEmpty(_qualityId)
            && QualityBox.Items.OfType<QualityChoice>().All(item => item.Id != _qualityId))
        {
            QualityBox.Items.Add(new QualityChoice(_qualityId, _qualityId));
        }

        QualityBox.SelectedItem = QualityBox.Items.OfType<QualityChoice>()
                                       .FirstOrDefault(item => item.Id == _qualityId)
                                   ?? QualityBox.Items[0];
        _fillingChoices = false;
    }

    private void SelectQualitySilent(string? id)
    {
        _fillingChoices = true;
        QualityBox.SelectedItem = QualityBox.Items.OfType<QualityChoice>().FirstOrDefault(item => item.Id == id)
                                  ?? QualityBox.Items[0];
        _fillingChoices = false;
    }

    private void PlayElement(Uri source, double start)
    {
        UseElement();
        SilenceElement();
        _elementSeek = start;
        Player.Volume = _volume;
        Player.IsMuted = _muted;
        Player.SpeedRatio = _rate;
        Player.Source = source;
        Player.Play();
    }

    private void UseElement()
    {
        _web = false;
        Player.Visibility = Visibility.Visible;
        WebPlayer.Visibility = Visibility.Collapsed;
        ControlBar.Visibility = Visibility.Visible;
        ShowChrome();
    }

    private void SilenceElement()
    {
        try
        {
            Player.Stop();
            Player.Source = null;
        }
        catch (Exception error)
        {
            ClientLog.Error("停止系统播放器", error);
        }
    }

    private void PostOpen(string type, string url, double start)
    {
        var token = ++_mediaToken;
        _acceptToken = token;
        Post(new
        {
            type,
            url,
            start,
            origin = 0d,
            token,
            volume = _volume,
            muted = _muted,
            rate = _rate,
        });
    }

    private void PostOpenHls(string id)
    {
        var token = ++_mediaToken;
        _acceptToken = token;
        Post(new
        {
            type = "open-hls",
            url = _proxy!.Root + "hls/" + id + "/index.m3u8",
            origin = _origin,
            token,
            volume = _volume,
            muted = _muted,
            rate = _rate,
        });
    }

    private void Post(object message)
    {
        if (WebPlayer.CoreWebView2 is null)
        {
            return;
        }

        WebPlayer.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        var json = args.WebMessageAsJson;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => HandleWebMessage(json));
            return;
        }

        HandleWebMessage(json);
    }

    private void HandleWebMessage(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var typeNode)
                || typeNode.ValueKind != JsonValueKind.String)
            {
                return;
            }

            switch (typeNode.GetString())
            {
                case "ready":
                    _pageReady?.TrySetResult(true);
                    break;
                case "time":
                    NoteWebTime(root);
                    break;
                case "state":
                    NoteWebState(root);
                    break;
                case "error":
                    NoteWebError(root);
                    break;
                case "log":
                    NoteWebLog(root);
                    break;
                case "media-unavailable":
                    FallbackToElement();
                    break;
                case "click":
                    TogglePlay();
                    break;
                case "dblclick":
                    ToggleFullscreen();
                    break;
                case "key":
                    ApplyKey(
                        root.TryGetProperty("key", out var key) ? key.GetString() : null,
                        root.TryGetProperty("shift", out var shift) && shift.ValueKind == JsonValueKind.True);
                    break;
                case "ui-prev":
                    PlayNeighbor(-1);
                    break;
                case "ui-next":
                    TryPlayNext();
                    break;
                case "ui-episodes":
                    OnEpisodesClick(this, new RoutedEventArgs());
                    break;
                case "ui-pip":
                    RequestPipToggle();
                    break;
                case "ui-exit":
                    RequestExit();
                    break;
                case "ui-danmaku":
                    _danmakuEnabled = !root.TryGetProperty("enabled", out var danmaku)
                                      || danmaku.ValueKind != JsonValueKind.False;
                    DanmakuButton.Content = _danmakuEnabled ? "弹" : "弹✕";
                    if (!_danmakuEnabled)
                    {
                        DanmakuLayer.Children.Clear();
                    }

                    break;
                case "ui-mute":
                    _muted = root.TryGetProperty("muted", out var muted)
                             && muted.ValueKind == JsonValueKind.True;
                    ApplyAudio();
                    break;
                case "ui-volume":
                    if (root.TryGetProperty("volume", out var volumeNode) && volumeNode.TryGetDouble(out var volume))
                    {
                        _volume = Math.Clamp(volume, 0, 1);
                        _applyingUi = true;
                        VolumeSlider.Value = _volume * 100;
                        _applyingUi = false;
                        ApplyAudio();
                        PersistPrefs();
                    }

                    break;
                case "ui-rate":
                    if (root.TryGetProperty("rate", out var rateNode) && rateNode.TryGetDouble(out var rate) && rate > 0)
                    {
                        _rate = rate;
                        _fillingChoices = true;
                        SpeedBox.SelectedItem = SpeedBox.Items.OfType<SpeedChoice>()
                            .FirstOrDefault(item => Math.Abs(item.Value - rate) < 0.001)
                            ?? SpeedBox.SelectedItem;
                        _fillingChoices = false;
                        ApplyAudio();
                        PersistPrefs();
                    }

                    break;
                case "ui-quality":
                    {
                        var id = root.TryGetProperty("id", out var idNode) && idNode.ValueKind == JsonValueKind.String
                            ? idNode.GetString()
                            : null;
                        if (string.IsNullOrEmpty(id))
                        {
                            id = null;
                        }

                        if (!string.Equals(id, _qualityId, StringComparison.Ordinal))
                        {
                            _qualityId = id;
                            SelectQualitySilent(id);
                            PersistPrefs();
                            if (_current is not null && string.IsNullOrEmpty(_current.LocalFile))
                            {
                                _pendingSeekFrom = _hlsId;
                                _hasStartOverride = true;
                                _startOverride = _absolute;
                                _ = LoadEpisodeAsync(_current);
                            }
                        }

                        break;
                    }
                case "ui-seek":
                    if (root.TryGetProperty("seconds", out var seekNode) && seekNode.TryGetDouble(out var seconds))
                    {
                        SeekTo(seconds);
                    }

                    break;
            }
        }
        catch (Exception error)
        {
            ClientLog.Error("播放页消息", error);
        }
    }

    private void NoteWebTime(JsonElement root)
    {
        if (!TokenMatches(root))
        {
            return;
        }

        var current = ReadDouble(root, "current");
        var duration = ReadDouble(root, "duration");
        var seekable = ReadDouble(root, "seekable");
        var origin = ReadDouble(root, "origin");
        _origin = origin;
        _seekable = seekable;
        NotePosition(origin + current, duration);
    }

    private void NoteWebState(JsonElement root)
    {
        if (!TokenMatches(root))
        {
            return;
        }

        var value = root.TryGetProperty("value", out var node) ? node.GetString() : null;
        switch (value)
        {
            case "playing":
                _playing = true;
                SyncTimers();
                PlayButton.Content = "暂停";
                StatusText.Text = "正在播放";
                _hideTimer.Stop();
                _hideTimer.Start();
                break;
            case "paused":
                _playing = false;
                SyncTimers();
                PlayButton.Content = "播放";
                if (StatusText.Text == "正在播放" || StatusText.Text == "正在缓冲…")
                {
                    StatusText.Text = "已暂停";
                }

                RememberNow();
                break;
            case "buffering":
                if (StatusText.Text == "正在播放")
                {
                    StatusText.Text = "正在缓冲…";
                }

                break;
            case "ended":
                OnEnded();
                break;
        }
    }

    private void NoteWebError(JsonElement root)
    {
        var token = ReadInt(root, "token");
        if (token != 0 && token != _acceptToken)
        {
            return;
        }

        var message = root.TryGetProperty("message", out var node) ? node.GetString() : null;
        if (string.IsNullOrWhiteSpace(message))
        {
            message = "播放出错";
        }

        if (message.Length > 180)
        {
            message = message[..180];
        }

        StatusText.Text = "播放出错：" + message;
        ClientLog.Write("[player] " + StatusText.Text);
    }

    /// <summary>
    /// 网页播放器取不到数据时改用系统播放器。分片已经转好在本地, 直接播整段。
    /// </summary>
    private void FallbackToElement()
    {
        if (_closing || _proxy is null || _hlsId is null)
        {
            return;
        }

        ClientLog.Write("[player] 网页播放器取不到数据，改用系统播放器");
        // 页面之后还会继续报时间, 这些消息一律作废, 进度只听系统播放器的。
        _acceptToken = -1;
        var start = Math.Max(0, _absolute - _origin);
        _origin = 0;
        _seekable = _timeline;
        StatusText.Text = "正在改用系统播放器…";
        PlayElement(new Uri(_proxy.Root + "hls/" + _hlsId + "/all.mp4"), start);
    }

    private void NoteWebLog(JsonElement root)
    {
        var message = root.TryGetProperty("message", out var node) ? node.GetString() : null;
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        if (message.Length > 300)
        {
            message = message[..300];
        }

        ClientLog.Write("[page] " + message);
    }

    private void NotePosition(double absolute, double mediaDuration)
    {
        if (_atEnd)
        {
            return;
        }

        _absolute = absolute;
        if (_mode != PlaybackMode.Hls && mediaDuration > 0)
        {
            _timeline = mediaDuration;
        }
        else if (_timeline <= 0 && mediaDuration > 0)
        {
            _timeline = _origin + mediaDuration;
        }

        if (!_scrubbing)
        {
            SetSlider(_absolute, _timeline);
        }

        if (DateTime.UtcNow - _lastProgressSave < TimeSpan.FromSeconds(2))
        {
            return;
        }

        _lastProgressSave = DateTime.UtcNow;
        RememberNow();
    }

    private void SampleElement()
    {
        if (_web || _scrubbing || Player.Source is null || !Player.NaturalDuration.HasTimeSpan)
        {
            return;
        }

        _origin = 0;
        _timeline = Player.NaturalDuration.TimeSpan.TotalSeconds;
        NotePosition(Player.Position.TotalSeconds, _timeline);
    }

    private void SeekTo(double target)
    {
        CancelAutoNext();
        _atEnd = false;
        if (!double.IsFinite(target))
        {
            return;
        }

        target = Math.Max(0, target);
        if (_timeline > 0)
        {
            target = Math.Min(target, _timeline);
        }

        if (Math.Abs(target - _absolute) < 0.2)
        {
            return;
        }

        _absolute = target;
        if (_mode == PlaybackMode.None)
        {
            // 上一集还没换下来, 或者这一集还在准备。按新位置重新取源。
            _hasStartOverride = true;
            _startOverride = target;
            if (_current is not null)
            {
                _ = LoadEpisodeAsync(_current);
            }

            return;
        }

        if (_mode == PlaybackMode.Hls && !PlaybackPlan.CanSeekInPlace(target, _origin, _seekable))
        {
            _pendingSeekFrom = target > 0 ? _hlsId : null;
            _hasStartOverride = true;
            _startOverride = target;
            if (_current is not null)
            {
                _ = LoadEpisodeAsync(_current);
            }

            return;
        }

        var relative = _mode == PlaybackMode.Hls ? Math.Max(0, target - _origin) : target;
        if (_web)
        {
            Post(new { type = "seek", seconds = relative });
        }
        else
        {
            Player.Position = TimeSpan.FromSeconds(relative);
        }
    }

    private void SeekBy(double delta)
    {
        var target = Math.Max(0, _absolute + delta);
        if (_timeline > 0)
        {
            target = Math.Min(target, _timeline);
        }

        SeekTo(target);
    }

    private void TogglePlay()
    {
        CancelAutoNext();
        if (_playing)
        {
            PausePlayback();
        }
        else
        {
            StartPlayback();
        }
    }

    private void StartPlayback()
    {
        _atEnd = false;
        if (_web)
        {
            Post(new { type = "play" });
        }
        else
        {
            Player.Play();
        }

        _playing = true;
        SyncTimers();
        PlayButton.Content = "暂停";
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void PausePlayback()
    {
        if (_web)
        {
            Post(new { type = "pause" });
        }
        else
        {
            Player.Pause();
        }

        _playing = false;
        SyncTimers();
        PlayButton.Content = "播放";
        RememberNow();
    }

    private void ApplyAudio()
    {
        if (_web)
        {
            Post(new { type = "audio", volume = _volume, muted = _muted, rate = _rate });
            return;
        }

        // 音量条比画面先创建, 初始化时 Player 还是空的。
        if (Player is null)
        {
            return;
        }

        Player.Volume = _volume;
        Player.IsMuted = _muted;
        Player.SpeedRatio = _rate;
    }

    private void OnEnded()
    {
        _playing = false;
        SyncTimers();
        _atEnd = true;
        _absolute = 0;
        PlayButton.Content = "播放";
        if (_request is not null && _current is not null)
        {
            _store?.Forget(_request.SeriesId, _current.Index);
            try
            {
                _store?.Save();
            }
            catch (Exception error)
            {
                ClientLog.Error("保存播放进度", error);
            }
        }

        var next = Neighbor(1);
        if (AutoNextBox.IsChecked == true && next is not null)
        {
            StatusText.Text = $"即将播放{next.Label}…";
            var cts = new CancellationTokenSource();
            _autoNextCts = cts;
            _ = AutoNextAsync(next, cts.Token);
            return;
        }

        StatusText.Text = "播放结束";
    }

    private async Task AutoNextAsync(PlaybackEpisode next, CancellationToken ct)
    {
        try
        {
            await Task.Delay(900, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!_closing)
        {
            // 连播也遵守「集间广告」规则，不在播放中途打断。
            TryPlayNext();
        }
    }

    private void CancelAutoNext()
    {
        _autoNextCts?.Cancel();
        _autoNextCts?.Dispose();
        _autoNextCts = null;
    }

    private void UpdateChrome()
    {
        var title = _current is null || _request is null
            ? "播放"
            : string.IsNullOrEmpty(_request.SeriesTitle)
                ? _current.Label
                : $"{_request.SeriesTitle} · {_current.Label}";
        TitleText.Text = title;
        var host = Window.GetWindow(this);
        if (host is not null)
        {
            host.Title = title;
        }
        EpisodeMetaText.Text = _current is null
            ? string.Empty
            : $"{_current.Label} · {Clock(_current.DurationSeconds)}";
        UpdateTicks();
        PrevButton.IsEnabled = Neighbor(-1) is not null;
        NextButton.IsEnabled = Neighbor(1) is not null;
        QualityBox.IsEnabled = _current is not null && string.IsNullOrEmpty(_current.LocalFile);
        if (_current is null)
        {
            return;
        }

        _applyingUi = true;
        EpisodesList.SelectedItem = _current;
        EpisodesList.ScrollIntoView(_current);
        _applyingUi = false;
        PushUiConfig();
    }

    private void PushUiConfig()
    {
        if (!_web)
        {
            return;
        }

        var qualities = QualityBox.Items.OfType<QualityChoice>()
            .Select(item => new Dictionary<string, object?>
            {
                ["id"] = item.Id ?? string.Empty,
                ["label"] = item.Label,
            })
            .ToArray();

        Post(new
        {
            type = "ui-config",
            qualities,
            qualityId = _qualityId ?? string.Empty,
            canPrev = Neighbor(-1) is not null,
            canNext = Neighbor(1) is not null,
            danmaku = _danmakuEnabled,
            pip = _pipMode,
        });
    }

    private PlaybackEpisode? Neighbor(int delta)
    {
        var episodes = _request?.Episodes;
        if (episodes is null || _current is null)
        {
            return null;
        }

        var index = -1;
        for (var i = 0; i < episodes.Count; i++)
        {
            if (ReferenceEquals(episodes[i], _current))
            {
                index = i;
                break;
            }
        }

        var next = index + delta;
        if (index < 0 || next < 0 || next >= episodes.Count)
        {
            return null;
        }

        return episodes[next];
    }

    private double TakeStart(PlaybackEpisode episode)
    {
        if (_hasStartOverride)
        {
            _hasStartOverride = false;
            return Math.Max(0, _startOverride);
        }

        return PlaybackPlan.StartSeconds(_store?.Position(_request?.SeriesId, episode.Index), episode.DurationSeconds);
    }

    private void RememberNow()
    {
        if (_store is null || _request is null || _current is null || _absolute < 1)
        {
            return;
        }

        try
        {
            _store.Remember(_request.SeriesId, _current.Index, _absolute);
            _store.Save();
        }
        catch (Exception error)
        {
            ClientLog.Error("保存播放进度", error);
        }
    }

    private void PersistPrefs()
    {
        if (_store is null)
        {
            return;
        }

        try
        {
            _store.Volume = _volume;
            _store.Muted = _muted;
            _store.Rate = _rate;
            _store.QualityId = _qualityId;
            _store.AutoNext = AutoNextBox.IsChecked != false;
            _prefsTimer.Stop();
            _prefsTimer.Start();
        }
        catch (Exception error)
        {
            ClientLog.Error("保存播放设置", error);
        }
    }

    private void FlushPrefs()
    {
        _prefsTimer.Stop();
        if (_store is null)
        {
            return;
        }

        try
        {
            _store.Save();
        }
        catch (Exception error)
        {
            ClientLog.Error("保存播放设置", error);
        }
    }

    private void SetSlider(double position, double duration)
    {
        _applyingUi = true;
        if (duration > 0.5)
        {
            PositionSlider.IsEnabled = true;
            PositionSlider.Maximum = duration;
            PositionSlider.Value = Math.Clamp(position, 0, duration);
            TimeText.Text = $"{Clock(position)} / {Clock(duration)}";
        }
        else
        {
            PositionSlider.IsEnabled = false;
            TimeText.Text = $"{Clock(position)} / --:--";
        }

        _applyingUi = false;
    }

    private void ToggleFullscreen()
    {
        if (_fullscreen)
        {
            ExitFullscreen();
        }
        else
        {
            EnterFullscreen();
        }
    }

    private void EnterFullscreen()
    {
        var host = Window.GetWindow(this);
        if (host is null)
        {
            return;
        }

        _savedState = host.WindowState;
        _fullscreen = true;
        host.WindowState = WindowState.Maximized;
        FullscreenButton.Content = "退出全屏";
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void ExitFullscreen()
    {
        var host = Window.GetWindow(this);
        _fullscreen = false;
        _hideTimer.Stop();
        if (host is not null)
        {
            host.WindowState = _savedState;
        }

        ShowChrome();
        FullscreenButton.Content = "全屏";
    }

    private void ShowChrome()
    {
        TopBar.Visibility = Visibility.Visible;
        ControlBar.Visibility = Visibility.Visible;
        EpisodePane.Visibility = _episodesOpen ? Visibility.Visible : Visibility.Collapsed;
        SyncSideColumn();
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void HideChrome()
    {
        if (!_playing || _scrubbing || _episodesOpen || _commentsOpen
            || DanmakuLayer.IsMouseOver || TopBar.IsMouseOver || ControlBar.IsMouseOver
            || HelpPanel.Visibility == Visibility.Visible)
        {
            return;
        }

        TopBar.Visibility = Visibility.Collapsed;
        if (!_web)
        {
            ControlBar.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyKey(string? key, bool shift)
    {
        switch (key)
        {
            case " ":
            case "Spacebar":
                TogglePlay();
                break;
            case "ArrowLeft":
                SeekBy(shift ? -30 : -5);
                break;
            case "ArrowRight":
                SeekBy(shift ? 30 : 5);
                break;
            case "j":
            case "J":
                SeekBy(-10);
                break;
            case "l":
            case "L":
                SeekBy(10);
                break;
            case "Home":
                SeekTo(0);
                break;
            case "End":
                if (_timeline > 0)
                {
                    SeekTo(Math.Max(0, _timeline - 2));
                }

                break;
            case "ArrowUp":
                ChangeVolume(0.05);
                break;
            case "ArrowDown":
                ChangeVolume(-0.05);
                break;
            case "m":
            case "M":
                ToggleMute();
                break;
            case "f":
            case "F":
                ToggleFullscreen();
                break;
            case "Escape":
                if (_fullscreen)
                {
                    ExitFullscreen();
                }
                else
                {
                    RequestExit();
                }

                break;
            case "n":
            case "N":
                PlayNeighbor(1);
                break;
            case "p":
            case "P":
                PlayNeighbor(-1);
                break;
            case "e":
            case "E":
                OnEpisodesClick(this, new RoutedEventArgs());
                break;
            case "d":
            case "D":
                OnDanmakuClick(this, new RoutedEventArgs());
                break;
            case "?":
                OnHelpClick(this, new RoutedEventArgs());
                break;
        }
    }

    private void ChangeVolume(double delta)
    {
        _volume = Math.Clamp(_volume + delta, 0, 1);
        _applyingUi = true;
        VolumeSlider.Value = _volume * 100;
        _applyingUi = false;
        ApplyAudio();
        PersistPrefs();
    }

    private void ToggleMute()
    {
        _muted = !_muted;
        UpdateMuteButton();
        ApplyAudio();
        PersistPrefs();
    }

    private void UpdateMuteButton() => MuteButton.Content = _muted ? "开声" : "静音";

    // ---- 播放台浮层：刻度、提示（评论/弹幕暂未接入） -------------------------

    private static Brush CreateTickBrush()
    {
        var brush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255));
        brush.Freeze();
        return brush;
    }

    private void BuildTicks(int count)
    {
        var brushes = new List<Brush>();
        var total = Math.Clamp(count, 0, 40);
        for (var i = 0; i < total; i++)
        {
            brushes.Add(TickIdleBrush);
        }

        TickStrip.ItemsSource = brushes;
    }

    private void UpdateTicks()
    {
        if (TickStrip.ItemsSource is not IList<Brush> brushes || brushes.Count == 0)
        {
            return;
        }

        for (var i = 0; i < brushes.Count; i++)
        {
            var isCurrent = _current is not null && i < brushes.Count && _current.Index == i + 1;
            brushes[i] = isCurrent ? Brushes.White : TickIdleBrush;
        }

        TickStrip.ItemsSource = null;
        TickStrip.ItemsSource = brushes;
    }

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastPanel.Visibility = Visibility.Visible;
        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastPanel.Visibility = Visibility.Collapsed;
        };
        _toastTimer.Start();
    }

    private void TryPlayNext() => PlayNeighbor(1);

    private void PlayNeighbor(int delta)
    {
        var episode = Neighbor(delta);
        if (episode is not null)
        {
            _ = LoadEpisodeAsync(episode);
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is ComboBox)
        {
            return;
        }

        var key = e.Key switch
        {
            Key.Space => " ",
            Key.Left => "ArrowLeft",
            Key.Right => "ArrowRight",
            Key.Up => "ArrowUp",
            Key.Down => "ArrowDown",
            Key.M => "m",
            Key.F => "f",
            Key.Escape => "Escape",
            Key.N => "n",
            Key.P => "p",
            Key.E => "e",
            Key.D => "d",
            Key.OemQuestion => "?",
            Key.MediaPlayPause => " ",
            Key.MediaNextTrack => "n",
            Key.MediaPreviousTrack => "p",
            _ => null,
        };
        if (key is null)
        {
            return;
        }

        ApplyKey(key, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        e.Handled = true;
    }

    private void OnWindowMouseMove(object sender, MouseEventArgs e) => ShowChrome();

    private void OnTopBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        // 点在按钮/下拉上不拖窗口
        DependencyObject? source = e.OriginalSource as DependencyObject;
        while (source is not null && source is not Border { Name: "TopBar" })
        {
            if (source is Button or ComboBox or ComboBoxItem)
            {
                return;
            }

            source = VisualTreeHelper.GetParent(source);
        }

        var host = Window.GetWindow(this);
        if (host is null)
        {
            return;
        }

        try
        {
            host.DragMove();
        }
        catch (InvalidOperationException)
        {
            // 鼠标已松开时 DragMove 会抛，忽略即可
        }
    }

    private void OnDanmakuClick(object sender, RoutedEventArgs e)
    {
        _danmakuEnabled = !_danmakuEnabled;
        DanmakuButton.Content = _danmakuEnabled ? "弹" : "弹✕";
        if (!_danmakuEnabled)
        {
            DanmakuLayer.Children.Clear();
        }
    }

    private void OnCommentsClick(object sender, RoutedEventArgs e)
    {
        var open = !_commentsOpen;
        if (open && _episodesOpen)
        {
            SetEpisodesOpen(false);
        }

        _commentsOpen = open;
        CommentsPane.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SyncSideColumn();
        ShowChrome();
    }

    private void OnSendCommentClick(object sender, RoutedEventArgs e)
    {
        ShowToast("评论功能暂未接入");
    }

    private void OnHelpClick(object sender, RoutedEventArgs e)
    {
        HelpPanel.Visibility = HelpPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OnPlayClick(object sender, RoutedEventArgs e) => TogglePlay();

    private void OnPrevClick(object sender, RoutedEventArgs e) => PlayNeighbor(-1);

    private void OnNextClick(object sender, RoutedEventArgs e) => TryPlayNext();

    private void OnMuteClick(object sender, RoutedEventArgs e) => ToggleMute();

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void OnCloseClick(object sender, RoutedEventArgs e) => RequestExit();

    /// <summary>小窗顶栏「关闭」等宿主入口。</summary>
    public void RequestExitFromHost() => RequestExit();

    /// <summary>小窗模式下隐藏播放器内顶栏（改用小窗自带可点顶栏）。</summary>
    public void SetChromeVisible(bool visible)
    {
        TopBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            SetEpisodesOpen(false);
            if (_commentsOpen)
            {
                _commentsOpen = false;
                CommentsPane.Visibility = Visibility.Collapsed;
                SyncSideColumn();
            }
        }
    }

    private void RequestExit()
    {
        if (_fullscreen)
        {
            ExitFullscreen();
        }

        ShutdownPlayback();
        ExitRequested?.Invoke();
    }

    private void OnEpisodesClick(object sender, RoutedEventArgs e) => SetEpisodesOpen(!_episodesOpen);

    private void SetEpisodesOpen(bool open)
    {
        if (open && _commentsOpen)
        {
            _commentsOpen = false;
            CommentsPane.Visibility = Visibility.Collapsed;
        }

        _episodesOpen = open;
        EpisodePane.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SyncSideColumn();
        if (open && _current is not null)
        {
            if (!_episodePage.Contains(_current))
            {
                RebuildEpisodePage(_current.Index);
            }

            _applyingUi = true;
            EpisodesList.SelectedItem = _current;
            _applyingUi = false;
            EpisodesList.ScrollIntoView(_current);
            EpisodesList.Focus();
        }

        ShowChrome();
        ClientLog.Write(open ? "[player] 打开选集" : "[player] 关闭选集");
    }

    private void SyncSideColumn()
    {
        SideColumn.Width = (_episodesOpen || _commentsOpen)
            ? new GridLength(300)
            : new GridLength(0);
    }

    private void OnEpisodeSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_applyingUi || EpisodesList.SelectedItem is not PlaybackEpisode episode)
        {
            return;
        }

        if (!ReferenceEquals(episode, _current))
        {
            ClientLog.Write($"[player] 选集切换 → {episode.Label}");
            _ = LoadEpisodeAsync(episode);
        }

        SetEpisodesOpen(false);
    }

    private void OnPipClick(object sender, RoutedEventArgs e) => RequestPipToggle();

    private void RequestPipToggle()
    {
        if (_fullscreen)
        {
            ExitFullscreen();
        }

        if (_pipMode)
        {
            PipExpandRequested?.Invoke();
        }
        else
        {
            SetEpisodesOpen(false);
            if (_commentsOpen)
            {
                OnCommentsClick(this, new RoutedEventArgs());
            }

            PipRequested?.Invoke();
        }
    }

    /// <summary>宿主进入/退出小窗后同步按钮文案与顶栏密度。</summary>
    public void SetPipMode(bool pip)
    {
        _pipMode = pip;
        PipButton.Content = pip ? "还原" : "小窗";
        PipButton.ToolTip = pip ? "回到播放页" : "小窗播放";
        CommentsButton.Visibility = pip ? Visibility.Collapsed : Visibility.Visible;
        TopEpisodesButton.Visibility = pip ? Visibility.Collapsed : Visibility.Visible;
        FullscreenButton.Visibility = pip ? Visibility.Collapsed : Visibility.Visible;
        if (pip)
        {
            SetEpisodesOpen(false);
            TopBar.Height = 36;
        }
        else
        {
            TopBar.Height = 42;
        }

        PushUiConfig();
    }

    private void OnQualityChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_applyingUi || _fillingChoices || QualityBox.SelectedItem is not QualityChoice choice)
        {
            return;
        }

        if (string.Equals(choice.Id, _qualityId, StringComparison.Ordinal))
        {
            return;
        }

        _qualityId = choice.Id;
        PersistPrefs();
        if (_current is null || !string.IsNullOrEmpty(_current.LocalFile))
        {
            return;
        }

        _pendingSeekFrom = _absolute > 0 ? _hlsId : null;
        _hasStartOverride = true;
        _startOverride = _absolute;
        _ = LoadEpisodeAsync(_current);
    }

    private void OnSpeedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_applyingUi || _fillingChoices || SpeedBox.SelectedItem is not SpeedChoice choice)
        {
            return;
        }

        if (Math.Abs(choice.Value - _rate) < 0.001)
        {
            return;
        }

        _rate = choice.Value;
        ApplyAudio();
        PersistPrefs();
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_applyingUi)
        {
            return;
        }

        _volume = Math.Clamp(e.NewValue / 100d, 0, 1);
        ApplyAudio();
        PersistPrefs();
    }

    private void OnAutoNextChanged(object sender, RoutedEventArgs e)
    {
        if (_applyingUi)
        {
            return;
        }

        PersistPrefs();
    }

    private void OnPositionChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_applyingUi || !_scrubbing)
        {
            return;
        }

        TimeText.Text = $"{Clock(e.NewValue)} / {(_timeline > 0.5 ? Clock(_timeline) : "--:--")}";
    }

    private void OnScrubStart(object sender, MouseButtonEventArgs e)
    {
        _scrubbing = true;
        CancelAutoNext();
    }

    private void OnScrubEnd(object sender, MouseButtonEventArgs e) => CommitScrub();

    private void OnSliderLostCapture(object sender, MouseEventArgs e)
    {
        if (_scrubbing)
        {
            CommitScrub();
        }
    }

    private void CommitScrub()
    {
        if (!_scrubbing)
        {
            return;
        }

        _scrubbing = false;
        SeekTo(PositionSlider.Value);
    }

    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        if (_web)
        {
            return;
        }

        if (Player.NaturalDuration.HasTimeSpan)
        {
            _timeline = Player.NaturalDuration.TimeSpan.TotalSeconds;
            if (_elementSeek > 1 && _elementSeek < _timeline - 1)
            {
                Player.Position = TimeSpan.FromSeconds(_elementSeek);
            }
        }

        _elementSeek = -1;
        StatusText.Text = "正在播放";
        _playing = true;
        SyncTimers();
        PlayButton.Content = "暂停";
        ClientLog.Write("[player] 媒体已打开");
    }

    private void OnMediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (_web)
        {
            return;
        }

        var message = e.ErrorException?.Message;
        StatusText.Text = string.IsNullOrWhiteSpace(message) ? "播放失败。" : "播放失败：" + message;
        ClientLog.Error("播放器", e.ErrorException);
        _playing = false;
        SyncTimers();
        PlayButton.Content = "播放";
    }

    private void OnMediaEnded(object sender, RoutedEventArgs e)
    {
        if (!_web)
        {
            OnEnded();
        }
    }

    private void OnBufferingStarted(object sender, RoutedEventArgs e)
    {
        if (!_web && StatusText.Text == "正在播放")
        {
            StatusText.Text = "正在缓冲…";
        }
    }

    private void OnBufferingEnded(object sender, RoutedEventArgs e)
    {
        if (!_web && StatusText.Text == "正在缓冲…")
        {
            StatusText.Text = "正在播放";
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_suspendUnloadShutdown)
        {
            return;
        }

        ShutdownPlayback();
        _loaded = false;
        SyncTimers();
    }

    /// <summary>宿主窗口关闭时主动收尾: 释放代理/会话并等进度落盘。</summary>
    public void ShutdownForExit()
    {
        _suspendUnloadShutdown = false;
        ShutdownPlayback();
    }

    /// <summary>宿主在主窗/小窗之间挪动播放器时调用，避免 Unloaded 误杀会话 / Loaded 重进播。</summary>
    public IDisposable BeginReparent()
    {
        _suspendUnloadShutdown = true;
        _skipNextLoadOnLoaded = true;
        return new ReparentScope(this);
    }

    /// <summary>小窗还原后轻推 WebView2 尺寸，促使 HWND 重新合成，减少黑屏。</summary>
    public void NudgeWebSurface()
    {
        if (!_web || WebPlayer.Visibility != Visibility.Visible)
        {
            return;
        }

        try
        {
            var margin = WebPlayer.Margin;
            WebPlayer.Margin = new Thickness(margin.Left, margin.Top, margin.Right, margin.Bottom + 1);
            WebPlayer.UpdateLayout();
            WebPlayer.Margin = margin;
            WebPlayer.InvalidateVisual();
            UpdateLayout();
        }
        catch (Exception error)
        {
            ClientLog.Error("轻推播放画面", error);
        }
    }

    private sealed class ReparentScope(PlayerWindow owner) : IDisposable
    {
        public void Dispose()
        {
            // Unloaded 常排到下一帧；若此处立刻放开，会误走 ShutdownPlayback 干掉代理 → 还原后黑屏
            owner.Dispatcher.BeginInvoke(
                () => { owner._suspendUnloadShutdown = false; },
                System.Windows.Threading.DispatcherPriority.ContextIdle);
            // _skipNextLoadOnLoaded 留给随后的 Loaded 清掉
        }
    }

    private void ShutdownPlayback()
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        _pipMode = false;
        _clock.Stop();
        _hideTimer.Stop();
        _toastTimer?.Stop();
        DanmakuLayer.Children.Clear();
        CancelAutoNext();
        _loadCts.Cancel();
        RememberNow();
        PersistPrefs();
        FlushPrefs();
        var api = _request?.Api;
        var id = _hlsId;
        _hlsId = null;
        if (api is not null && id is not null)
        {
            _ = ReleaseQuiet(api, id, false);
        }

        _store?.Flush(TimeSpan.FromSeconds(1));
        _surfaceReady = false;
        _web = false;
        _playing = false;
        SilenceElement();
        try
        {
            WebPlayer.CoreWebView2?.Navigate("about:blank");
        }
        catch (Exception error)
        {
            ClientLog.Error("关闭播放页", error);
        }

        _proxy?.Dispose();
        _proxy = null;
        WebPlayer.Visibility = Visibility.Collapsed;
        Player.Visibility = Visibility.Collapsed;
    }

    private static bool CanUseHls(PlaybackRequest request, PlaybackEpisode episode)
        => request.Api is not null
           && !string.IsNullOrEmpty(request.SeriesId)
           && SeriesPattern.IsMatch(request.SeriesId)
           && episode.Index is >= 1 and <= 100000;

    private static async Task ReleaseQuiet(HongguoApi api, string id, bool forSeek)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await api.ReleaseHlsAsync(id, forSeek, timeout.Token);
        }
        catch (Exception error)
        {
            ClientLog.Error("释放播放会话", error);
        }
    }

    private bool TokenMatches(JsonElement root)
    {
        var token = ReadInt(root, "token");
        return token != 0 && token == _acceptToken;
    }

    private static double ReadDouble(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.TryGetDouble(out var number) ? number : 0;

    private static int ReadInt(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : 0;

    private static string Clock(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        var span = TimeSpan.FromSeconds(seconds);
        return $"{(int)span.TotalMinutes:00}:{span.Seconds:00}";
    }

    private enum PlaybackMode
    {
        None,
        File,
        Hls,
        Direct,
    }

    private readonly struct HlsReady
    {
        public string? Failure { get; init; }
        public double Origin { get; init; }
        public double? Duration { get; init; }
    }

    private sealed class QualityChoice
    {
        public QualityChoice(string? id, string label)
        {
            Id = id;
            Label = label;
        }

        public string? Id { get; }
        public string Label { get; }

        public override string ToString() => Label;
    }

    private sealed class SpeedChoice
    {
        public SpeedChoice(double value)
        {
            Value = value;
            Label = value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "x";
        }

        public double Value { get; }
        public string Label { get; }

        public override string ToString() => Label;
    }
}
