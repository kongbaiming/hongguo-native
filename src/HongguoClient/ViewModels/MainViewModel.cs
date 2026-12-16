using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using HongguoClient.Api;
using HongguoClient.Backend;
using HongguoClient.Diagnostics;
using HongguoClient.Mvvm;
using HongguoClient.Playback;

namespace HongguoClient.ViewModels;

public sealed class BoardOption
{
    public BoardOption(string key, string name)
    {
        Key = key;
        Name = name;
    }

    public string Key { get; }

    public string Name { get; }

    public override string ToString() => Name;
}

public sealed class RankItemViewModel
{
    public RankItemViewModel(RankItem item, string? coverUrl)
    {
        Item = item;
        CoverUrl = coverUrl;
        MetaText = BuildMeta(item);
    }

    public RankItem Item { get; }

    public string SeriesId => Item.SeriesId;

    public string Title => Item.Title;

    public string TitleGlyph => string.IsNullOrWhiteSpace(Title) ? "剧" : Title.TrimStart()[0].ToString();

    public int Rank => Item.Rank;

    public string? CoverUrl { get; }

    public string? Intro => Item.Intro;

    public string MetaText { get; }

    private static string BuildMeta(RankItem item)
    {
        var parts = new List<string> { $"{item.EpisodeCount} 集" };
        if (!string.IsNullOrWhiteSpace(item.Score))
        {
            parts.Add($"{item.Score} 分");
        }

        if (item.PlayCount > 0)
        {
            parts.Add($"{Format.Count(item.PlayCount)}次播放");
        }

        return string.Join(" · ", parts);
    }
}

public sealed class EpisodeItemViewModel
{
    public EpisodeItemViewModel(EpisodeItem item, string? coverUrl)
    {
        Item = item;
        CoverUrl = coverUrl;
        DurationText = Format.Duration(item.Duration);
    }

    public EpisodeItem Item { get; }

    public int Index => Item.Index;

    public string Vid => Item.Vid;

    public string? Title => Item.Title;

    public string? CoverUrl { get; }

    public string DurationText { get; }

    public string Label => $"第 {Item.Index} 集";

    public override string ToString() => Label;
}

public sealed class SearchResultViewModel
{
    public SearchResultViewModel(SearchResultItem item, string? coverUrl)
    {
        Item = item;
        CoverUrl = coverUrl;
        MetaText = item.EpisodeCount > 0 ? $"{item.EpisodeCount} 集" : string.Empty;
    }

    public SearchResultItem Item { get; }

    public string SeriesId => Item.SeriesId;

    public string Title => Item.Title;

    public string TitleGlyph => string.IsNullOrWhiteSpace(Title) ? "剧" : Title.TrimStart()[0].ToString();

    public string? CoverUrl { get; }

    public string? Intro => Item.Intro;

    public string MetaText { get; }

    public string TagsText => Item.Tags.Count > 0 ? string.Join(" / ", Item.Tags) : string.Empty;
}

internal static class Format
{
    public static string Count(long value)
    {
        if (value >= 100_000_000)
        {
            return (value / 100_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "亿";
        }

        if (value >= 10_000)
        {
            return (value / 10_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "万";
        }

        return value.ToString(CultureInfo.InvariantCulture);
    }

    public static string Duration(int seconds)
    {
        if (seconds <= 0)
        {
            return "--:--";
        }

        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes}:{span.Seconds:00}";
    }
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly BackendHost _backend = new();
    private readonly List<EpisodeItemViewModel> _allEpisodes = new();
    private HongguoApi? _api;
    private CancellationTokenSource? _detailCts;
    private bool _reloadRankPending;

    /// <summary>详情从哪个列表打开的, 用来清掉另外两个列表的选中项。</summary>
    private enum SeriesSource
    {
        Rank,
        Search,
        Watchlist,
    }

    private BoardOption _selectedBoard;
    private RankItemViewModel? _selectedRankItem;
    private SearchResultViewModel? _selectedSearchResult;
    private WatchlistRow? _selectedWatchlistRow;
    private EpisodeItemViewModel? _selectedEpisode;

    private string _statusText = "正在启动后端…";
    private string? _errorText;
    private bool _isBusy;
    private bool _backendReady;
    private string _searchQuery = string.Empty;
    private string _boardTitle = string.Empty;
    private bool _isSearchMode;
    private SeriesMeta? _detail;
    private string? _detailCoverUrl;
    private string _detailMetaText = string.Empty;
    private string _playbackNotice = "选一集后可以点「播放」或「下载」。播放支持暂停、拖动、倍速、清晰度和自动连播。";
    private int _unreadNotifications;
    private RankItemViewModel? _heroItem;

    public MainViewModel()
    {
        Boards = new List<BoardOption>
        {
            new("hot", "漫剧热播榜"),
            new("recommend", "漫剧推荐榜"),
            new("new", "漫剧新剧榜"),
        };
        _selectedBoard = Boards[0];

        LoadRankCommand = new AsyncRelayCommand(LoadRankAsync, () => BackendReady && !IsBusy);
        SearchCommand = new AsyncRelayCommand(SearchAsync, () => BackendReady && !IsBusy);
        ClearSearchModeCommand = new RelayCommand(ClearSearchMode);
        ClearDetailCommand = new RelayCommand(_ => Detail = null);
        OpenAndPlayRankCommand = new AsyncRelayCommand(OpenAndPlayRankAsync, _ => BackendReady && !IsBusy);
        OpenDetailRankCommand = new AsyncRelayCommand(OpenDetailRankAsync, _ => BackendReady && !IsBusy);
        OpenAndPlaySearchCommand = new AsyncRelayCommand(OpenAndPlaySearchAsync, _ => BackendReady && !IsBusy);
        OpenAndPlayWatchlistCommand = new AsyncRelayCommand(OpenAndPlayWatchlistAsync, _ => BackendReady && !IsBusy);
        RefreshWatchlistCommand = new AsyncRelayCommand(RefreshWatchlistAsync, () => BackendReady && !IsBusy);
        CheckUpdatesCommand = new AsyncRelayCommand(CheckUpdatesAsync, () => BackendReady && !IsBusy);
        MarkAllReadCommand = new AsyncRelayCommand(
            MarkAllReadAsync, () => BackendReady && !IsBusy && UnreadNotifications > 0);
        AddToWatchlistCommand = new AsyncRelayCommand(AddToWatchlistAsync, () => BackendReady && !IsBusy && Detail is not null);
        RemoveWatchlistCommand = new AsyncRelayCommand(RemoveWatchlistAsync, _ => BackendReady && !IsBusy);
        SelectEpisodeCommand = new RelayCommand(SelectEpisode);
        LoadMoreEpisodesCommand = new RelayCommand(LoadMoreEpisodes);
        PlayEpisodeCommand = new RelayCommand(
            PlaySelectedEpisode, () => BackendReady && !IsBusy && SelectedEpisode is not null);
        DownloadEpisodeCommand = new RelayCommand(
            DownloadSelectedEpisode, () => BackendReady && SelectedEpisode is not null);

        Account = new AccountViewModel(_backend.BackendDirectory, _backend.DataDirectory);
        Downloads = new DownloadsViewModel(_backend.DataDirectory, () => _api);
        Downloads.PlayRequested += OnDownloadPlayRequested;
    }

    /// <summary>扫码登录。账号 worker 懒启动: 不打开账号页就不占进程。</summary>
    public AccountViewModel Account { get; }

    /// <summary>离线下载队列与本地文件清单。</summary>
    public DownloadsViewModel Downloads { get; }

    /// <summary>请求打开播放器。窗口负责分片、整集和本地文件。</summary>
    public event Action<PlaybackRequest>? PlayRequested;

    /// <summary>详情装填完成且需要进入全宽详情页时触发(浏览路径, 不含一键进播)。</summary>
    public event Action? DetailOpened;

    public IReadOnlyList<BoardOption> Boards { get; }

    /// <summary>剧集列表数据装载完成, 由窗口在布局后回报实际生成的容器数。</summary>
    public event Action? EpisodeListRendered;

    public ObservableCollection<RankItemViewModel> RankItems { get; } = new();

    /// <summary>首页精选：跳过已在 Hero 展示的榜首，再取一截，避免与剧场整榜重复。</summary>
    public ObservableCollection<RankItemViewModel> HomePickItems { get; } = new();

    /// <summary>首页侧栏 Top 5，与剧场全量海报墙分开。</summary>
    public ObservableCollection<RankItemViewModel> TopRankItems { get; } = new();

    /// <summary>首页巨幅推荐位: 榜单刷新后自动取榜首。</summary>
    public RankItemViewModel? HeroItem
    {
        get => _heroItem;
        private set
        {
            if (SetProperty(ref _heroItem, value))
            {
                OnPropertyChanged(nameof(HasHero));
                OnPropertyChanged(nameof(HeroButtonText));
            }
        }
    }

    public bool HasHero => HeroItem is not null;

    public string HeroButtonText => HeroItem is null ? "立即播放" : $"播放《{HeroItem.Title}》";

    /// <summary>
    /// 界面实际渲染的剧集(分批展开, 见 <see cref="EpisodePageSize"/>)。
    /// 全量数据在 <see cref="_allEpisodes"/>, 上千集一次全渲染要 4 秒左右。
    /// </summary>
    public ObservableCollection<EpisodeItemViewModel> Episodes { get; } = new();

    public ObservableCollection<SearchResultViewModel> SearchResults { get; } = new();

    public ObservableCollection<WatchlistRow> Watchlist { get; } = new();

    public AsyncRelayCommand LoadRankCommand { get; }

    public AsyncRelayCommand SearchCommand { get; }

    /// <summary>从搜索结果回到榜单浏览。</summary>
    public RelayCommand ClearSearchModeCommand { get; }

    /// <summary>清空详情, 从全宽详情页返回列表。</summary>
    public RelayCommand ClearDetailCommand { get; }

    /// <summary>封面一键进播：打开剧集并播放默认选中集。</summary>
    public AsyncRelayCommand OpenAndPlayRankCommand { get; }

    /// <summary>只打开详情看简介与选集, 不自动开播。</summary>
    public AsyncRelayCommand OpenDetailRankCommand { get; }

    /// <summary>搜索结果一键进播。</summary>
    public AsyncRelayCommand OpenAndPlaySearchCommand { get; }

    /// <summary>继续观看：从断点所在集直接进播。</summary>
    public AsyncRelayCommand OpenAndPlayWatchlistCommand { get; }

    public AsyncRelayCommand RefreshWatchlistCommand { get; }

    public AsyncRelayCommand CheckUpdatesCommand { get; }

    public AsyncRelayCommand MarkAllReadCommand { get; }

    public AsyncRelayCommand AddToWatchlistCommand { get; }

    public AsyncRelayCommand RemoveWatchlistCommand { get; }

    public RelayCommand SelectEpisodeCommand { get; }

    public RelayCommand LoadMoreEpisodesCommand { get; }

    public RelayCommand PlayEpisodeCommand { get; }

    public RelayCommand DownloadEpisodeCommand { get; }

    /// <summary>播放按钮文案: 选集后带上集号。</summary>
    public string PlayButtonText => SelectedEpisode is null ? "播放" : $"播放第 {SelectedEpisode.Index} 集";

    public string DownloadButtonText => SelectedEpisode is null ? "下载" : $"下载第 {SelectedEpisode.Index} 集";

    /// <summary>剧集列表每次展开的集数。过大时 WrapPanel 会一次生成过多 chip，详情页发卡。</summary>
    public const int EpisodePageSize = 48;

    public int TotalEpisodeCount => _allEpisodes.Count;

    public int HiddenEpisodeCount => _allEpisodes.Count - Episodes.Count;

    public bool HasHiddenEpisodes => HiddenEpisodeCount > 0;

    public string LoadMoreText => $"展开更多(还有 {HiddenEpisodeCount} 集)";

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string? ErrorText
    {
        get => _errorText;
        private set
        {
            if (SetProperty(ref _errorText, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(_errorText);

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

    public bool BackendReady
    {
        get => _backendReady;
        private set
        {
            if (SetProperty(ref _backendReady, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public BoardOption SelectedBoard
    {
        get => _selectedBoard;
        set
        {
            if (SetProperty(ref _selectedBoard, value) && BackendReady)
            {
                if (IsBusy)
                {
                    _reloadRankPending = true;
                }
                else
                {
                    _ = LoadRankAsync();
                }
            }
        }
    }

    public string BoardTitle
    {
        get => _boardTitle;
        private set
        {
            if (SetProperty(ref _boardTitle, value))
            {
                OnPropertyChanged(nameof(BrowseListTitle));
            }
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                OnPropertyChanged(nameof(BrowseListTitle));
            }
        }
    }

    /// <summary>发现页是否处于搜索结果态（与榜单互斥）。</summary>
    public bool IsSearchMode
    {
        get => _isSearchMode;
        private set
        {
            if (SetProperty(ref _isSearchMode, value))
            {
                OnPropertyChanged(nameof(IsRankMode));
                OnPropertyChanged(nameof(BrowseListTitle));
            }
        }
    }

    public bool IsRankMode => !IsSearchMode;

    public string BrowseListTitle => IsSearchMode
        ? (string.IsNullOrWhiteSpace(SearchQuery) ? "搜索结果" : $"搜索「{SearchQuery.Trim()}」")
        : (string.IsNullOrWhiteSpace(BoardTitle) ? SelectedBoard.Name : BoardTitle);

    public SeriesMeta? Detail
    {
        get => _detail;
        private set
        {
            if (SetProperty(ref _detail, value))
            {
                OnPropertyChanged(nameof(HasDetail));
            }
        }
    }

    public bool HasDetail => Detail is not null;

    public string? DetailCoverUrl
    {
        get => _detailCoverUrl;
        private set => SetProperty(ref _detailCoverUrl, value);
    }

    public string DetailMetaText
    {
        get => _detailMetaText;
        private set => SetProperty(ref _detailMetaText, value);
    }

    public string PlaybackNotice
    {
        get => _playbackNotice;
        private set => SetProperty(ref _playbackNotice, value);
    }

    public int UnreadNotifications
    {
        get => _unreadNotifications;
        private set
        {
            if (SetProperty(ref _unreadNotifications, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public RankItemViewModel? SelectedRankItem
    {
        get => _selectedRankItem;
        set
        {
            if (SetProperty(ref _selectedRankItem, value) && value is not null)
            {
                RequestOpenSeries(value.SeriesId, value.Title, value.Item.Cover, SeriesSource.Rank);
            }
        }
    }

    public SearchResultViewModel? SelectedSearchResult
    {
        get => _selectedSearchResult;
        set
        {
            if (SetProperty(ref _selectedSearchResult, value) && value is not null)
            {
                RequestOpenSeries(value.SeriesId, value.Title, value.Item.Cover, SeriesSource.Search);
            }
        }
    }

    public WatchlistRow? SelectedWatchlistRow
    {
        get => _selectedWatchlistRow;
        set
        {
            if (SetProperty(ref _selectedWatchlistRow, value) && value is not null)
            {
                RequestOpenSeries(value.SeriesId, value.Title ?? string.Empty, null, SeriesSource.Watchlist);
            }
        }
    }

    public EpisodeItemViewModel? SelectedEpisode
    {
        get => _selectedEpisode;
        set
        {
            if (SetProperty(ref _selectedEpisode, value))
            {
                OnPropertyChanged(nameof(PlayButtonText));
                OnPropertyChanged(nameof(DownloadButtonText));
                RaiseCommandStates();
            }
        }
    }

    public async Task InitializeAsync()
    {
        try
        {
            StatusText = "正在启动后端…";
            ClientLog.Write($"启动后端: {_backend.BackendDirectory}");
            await _backend.StartAsync();
            _api = new HongguoApi(_backend.Port, _backend.ApiKey);
            BackendReady = true;
            StatusText = $"后端就绪 · 端口 {_backend.Port} · 数据目录 {_backend.DataDirectory}";
            ClientLog.Write($"后端就绪: 端口 {_backend.Port}");

            await LoadRankAsync();
            await RefreshWatchlistAsync();
        }
        catch (Exception error)
        {
            BackendReady = false;
            ErrorText = error.Message;
            StatusText = "后端启动失败";
            ClientLog.Error("初始化", error);
        }
    }

    private async Task LoadRankAsync()
    {
        if (_api is null || IsBusy)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var response = await _api.GetRankAsync(SelectedBoard.Key);
            RankItems.Clear();
            foreach (var item in response.Items)
            {
                RankItems.Add(new RankItemViewModel(item, _api.ProxyImage(item.Cover)));
            }

            BoardTitle = response.Name ?? SelectedBoard.Name;
            HeroItem = RankItems.FirstOrDefault();
            RebuildHomeSlices();
            IsSearchMode = false;
            StatusText = $"已加载 {RankItems.Count} 部剧 · {BoardTitle}";
            ClientLog.Write($"榜单 {SelectedBoard.Key}: {RankItems.Count} 条");
        });
    }

    /// <summary>
    /// 首页只吃精选切片；剧场继续绑完整 <see cref="RankItems"/>。
    /// 同一份接口数据，页面职责不同，避免「首页 = 缩小版剧场」。
    /// </summary>
    private void RebuildHomeSlices()
    {
        HomePickItems.Clear();
        TopRankItems.Clear();

        foreach (var item in RankItems.Take(5))
        {
            TopRankItems.Add(item);
        }

        // 跳过榜首（已在 Hero），再取 12 部作「今日精选」
        foreach (var item in RankItems.Skip(1).Take(12))
        {
            HomePickItems.Add(item);
        }

        OnPropertyChanged(nameof(HomePickCount));
    }

    /// <summary>首页副文案：Hero + 精选条数。</summary>
    public int HomePickCount => (HeroItem is null ? 0 : 1) + HomePickItems.Count;

    private void RequestOpenSeries(string seriesId, string title, string? cover, SeriesSource source)
    {
        if (_api is null)
        {
            return;
        }

        CancelDetailLoad();
        var cts = new CancellationTokenSource();
        _detailCts = cts;
        _ = OpenSeriesFromSelectionAsync(seriesId, title, cover, source, cts);
    }

    private void CancelDetailLoad()
    {
        var cts = _detailCts;
        _detailCts = null;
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
            // 上一次加载已经结束
        }
    }

    private async Task OpenSeriesFromSelectionAsync(
        string seriesId,
        string title,
        string? cover,
        SeriesSource source,
        CancellationTokenSource cts)
    {
        try
        {
            await OpenSeriesCoreAsync(seriesId, title, cover, source, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // 用户连续切了别的剧, 这次响应作废
        }
        catch (ApiException error)
        {
            ErrorText = error.Message;
            ClientLog.Error("接口", error);
        }
        catch (Exception error)
        {
            ErrorText = error.Message;
            ClientLog.Error("未预期", error);
        }
        finally
        {
            if (ReferenceEquals(_detailCts, cts))
            {
                _detailCts = null;
            }

            cts.Dispose();
        }
    }

    private async Task<bool> OpenSeriesAsync(string seriesId, string title, string? cover, SeriesSource source, bool openPage = false)
    {
        if (_api is null || IsBusy)
        {
            return false;
        }

        CancelDetailLoad();
        var ok = await RunAsync(() => OpenSeriesCoreAsync(seriesId, title, cover, source, CancellationToken.None));
        if (ok && openPage)
        {
            DetailOpened?.Invoke();
        }

        return ok;
    }

    private async Task OpenSeriesCoreAsync(
        string seriesId,
        string title,
        string? cover,
        SeriesSource source,
        CancellationToken ct)
    {
        var api = _api ?? throw new InvalidOperationException("后端尚未就绪");
        var response = await api.GetEpisodesAsync(seriesId, ct);
        ct.ThrowIfCancellationRequested();
            Detail = response.Meta;
            DetailCoverUrl = api.ProxyImage(response.Meta.Cover ?? cover);

            var meta = new List<string> { $"{response.Meta.EpisodeCount} 集" };
            if (!string.IsNullOrWhiteSpace(response.Meta.Status))
            {
                meta.Add(response.Meta.Status!);
            }

            if (response.Meta.PlayCount > 0)
            {
                meta.Add($"{Format.Count(response.Meta.PlayCount)}次播放");
            }

            if (response.Meta.Category.Count > 0)
            {
                meta.Add(string.Join(" / ", response.Meta.Category));
            }

            DetailMetaText = string.Join(" · ", meta);

            _allEpisodes.Clear();
            foreach (var episode in response.Episodes)
            {
                _allEpisodes.Add(new EpisodeItemViewModel(episode, api.ProxyImage(episode.Cover)));
            }

            Episodes.Clear();
            foreach (var episode in _allEpisodes.Take(EpisodePageSize))
            {
                Episodes.Add(episode);
            }

            RaiseEpisodePaging();

            // 详情只属于当前来源: 另外两个列表的选中项必须清掉, 否则切回去会看到
            // "高亮的那部" 和 "详情显示的那部" 对不上。SetProperty 直接改字段, 不会回灌 OpenSeriesAsync。
            if (source != SeriesSource.Rank)
            {
                SetProperty(ref _selectedRankItem, null, nameof(SelectedRankItem));
            }

            if (source != SeriesSource.Search)
            {
                SetProperty(ref _selectedSearchResult, null, nameof(SelectedSearchResult));
            }

            if (source != SeriesSource.Watchlist)
            {
                SetProperty(ref _selectedWatchlistRow, null, nameof(SelectedWatchlistRow));
            }

            SelectedEpisode = Episodes.FirstOrDefault();
            PlaybackNotice = SelectedEpisode is null
                ? "当前没有可播剧集。"
                : $"默认选中 {SelectedEpisode.Label} · 可点「播放」或改选其他集。支持暂停、拖动、倍速、清晰度和自动连播。";
            StatusText = $"已加载《{response.Meta.Title}》{_allEpisodes.Count} 集";
            var indices = response.Episodes.Select(e => e.Index).ToList();
            var indexSet = indices.ToHashSet();
            var gaps = Enumerable.Range(1, Math.Max(0, response.Meta.EpisodeCount))
                .Where(i => !indexSet.Contains(i))
                .Take(20)
                .ToList();
            ClientLog.Write(
                $"剧集 {seriesId}: 接口返回 {_allEpisodes.Count} 集, meta 声明 {response.Meta.EpisodeCount} 集, " +
                $"首集 {indices.FirstOrDefault()} 末集 {indices.LastOrDefault()}" +
                (gaps.Count > 0 ? $", 缺集示例 {string.Join(",", gaps)}" : ", 无缺集") +
                $", 首屏渲染 {Episodes.Count} 集");
            EpisodeListRendered?.Invoke();

            // 从追剧打开时顺手把这一部的未读提醒标掉, 否则"未读 N 条"永远清不掉
            if (source == SeriesSource.Watchlist && SelectedWatchlistRow is { Unwatched: > 0 } row)
            {
                await api.MarkWatchlistReadAsync(row.SeriesId, ct);
                await LoadWatchlistCoreAsync(ct);
                ClientLog.Write($"追剧已读: {row.SeriesId}");
            }
    }

    private void LoadMoreEpisodes()
    {
        foreach (var episode in _allEpisodes.Skip(Episodes.Count).Take(EpisodePageSize))
        {
            Episodes.Add(episode);
        }

        RaiseEpisodePaging();
    }

    private void RaiseEpisodePaging()
    {
        OnPropertyChanged(nameof(TotalEpisodeCount));
        OnPropertyChanged(nameof(HiddenEpisodeCount));
        OnPropertyChanged(nameof(HasHiddenEpisodes));
        OnPropertyChanged(nameof(LoadMoreText));
    }

    private void SelectEpisode(object? parameter)
    {
        if (parameter is not EpisodeItemViewModel episode)
        {
            return;
        }

        SelectedEpisode = episode;
    }
    /// <summary>按集号跳转选中: 若尚未展开到该集, 先分批展开。</summary>
    public void SelectEpisodeByIndex(int index)
    {
        var target = _allEpisodes.FirstOrDefault(e => e.Index == index);
        if (target is null)
        {
            return;
        }

        while (!Episodes.Contains(target) && Episodes.Count < _allEpisodes.Count)
        {
            LoadMoreEpisodes();
        }

        SelectedEpisode = target;
    }

    private void PlaySelectedEpisode()
    {
        if (_api is null || Detail is null || SelectedEpisode is null)
        {
            return;
        }

        var meta = Detail;
        var episode = SelectedEpisode;
        PlayRequested?.Invoke(new PlaybackRequest
        {
            Title = $"{meta.Title} · {episode.Label}",
            SeriesTitle = meta.Title,
            SeriesId = meta.SeriesId,
            EpisodeIndex = episode.Index,
            Episodes = _allEpisodes
                .Select(e => new PlaybackEpisode(e.Index, e.Vid, e.Label, e.Item.Duration))
                .ToList(),
            CoverUrl = DetailCoverUrl,
            Api = _api,
            DataDirectory = _backend.DataDirectory,
        });
    }

    private void DownloadSelectedEpisode()
    {
        if (Detail is null || SelectedEpisode is null)
        {
            return;
        }

        Downloads.Enqueue(Detail.SeriesId, Detail.Title, SelectedEpisode.Index, SelectedEpisode.Vid);
        PlaybackNotice = $"已加入下载队列: {SelectedEpisode.Label} · 在「离线」页看进度";
    }
    private void OnDownloadPlayRequested(DownloadItemViewModel item)
    {
        PlayRequested?.Invoke(new PlaybackRequest
        {
            Title = item.Title,
            SeriesTitle = item.SeriesTitle,
            SeriesId = item.SeriesId,
            EpisodeIndex = item.EpisodeIndex,
            Episodes = new[]
            {
                new PlaybackEpisode(item.EpisodeIndex, item.Vid, $"第 {item.EpisodeIndex} 集", 0, item.FilePath),
            },
            Api = _api,
            DataDirectory = _backend.DataDirectory,
        });
    }

    private async Task SearchAsync()
    {
        if (_api is null || IsBusy)
        {
            return;
        }

        var query = SearchQuery.Trim();
        if (query.Length == 0)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var results = await _api.SearchAsync(query);
            SearchResults.Clear();
            foreach (var item in results)
            {
                SearchResults.Add(new SearchResultViewModel(item, _api.ProxyImage(item.Cover)));
            }

            IsSearchMode = true;
            StatusText = $"搜索「{query}」返回 {SearchResults.Count} 条";
        });
    }

    private void ClearSearchMode()
    {
        IsSearchMode = false;
        SearchResults.Clear();
        if (SelectedSearchResult is not null)
        {
            SelectedSearchResult = null;
        }
    }

    private async Task OpenAndPlayRankAsync(object? parameter)
    {
        if (parameter is not RankItemViewModel item || _api is null)
        {
            return;
        }

        // 先装详情并默认选中第 1 集，再立刻进播放主路径（规范：封面 → 播放一键可达）
        if (!await OpenSeriesAsync(item.SeriesId, item.Title, item.Item.Cover, SeriesSource.Rank))
        {
            return;
        }

        SetProperty(ref _selectedRankItem, item, nameof(SelectedRankItem));
        if (SelectedEpisode is not null)
        {
            PlaySelectedEpisode();
        }
    }

    private async Task OpenDetailRankAsync(object? parameter)
    {
        if (parameter is not RankItemViewModel item || _api is null)
        {
            return;
        }

        if (!await OpenSeriesAsync(item.SeriesId, item.Title, item.Item.Cover, SeriesSource.Rank, openPage: true))
        {
            return;
        }

        SetProperty(ref _selectedRankItem, item, nameof(SelectedRankItem));
    }

    private async Task OpenAndPlaySearchAsync(object? parameter)
    {
        if (parameter is not SearchResultViewModel item || _api is null)
        {
            return;
        }

        if (!await OpenSeriesAsync(item.SeriesId, item.Title, item.Item.Cover, SeriesSource.Search))
        {
            return;
        }

        SetProperty(ref _selectedSearchResult, item, nameof(SelectedSearchResult));
        if (SelectedEpisode is not null)
        {
            PlaySelectedEpisode();
        }
    }

    private async Task OpenAndPlayWatchlistAsync(object? parameter)
    {
        if (parameter is not WatchlistRow row || _api is null)
        {
            return;
        }

        // 先落到字段再开详情：OpenSeriesAsync 里的「追剧已读」依赖这个选中项。
        SetProperty(ref _selectedWatchlistRow, row, nameof(SelectedWatchlistRow));
        if (!await OpenSeriesAsync(row.SeriesId, row.Title ?? string.Empty, null, SeriesSource.Watchlist))
        {
            return;
        }

        // 继续观看从断点集开始; 接口缺这一集时退回第一集, 不让主链路断掉。
        var episode = _allEpisodes.FirstOrDefault(e => e.Index == row.FromEpisode)
                      ?? Episodes.FirstOrDefault();
        if (episode is not null)
        {
            SelectedEpisode = episode;
        }

        if (SelectedEpisode is not null)
        {
            PlaySelectedEpisode();
        }
    }

    /// <summary>
    /// 拉取并填充追剧清单。必须在 <see cref="RunAsync"/> 内部调用:
    /// 公开命令方法开头都有 IsBusy 守卫, 在 RunAsync 里再调它们会直接 return, 列表就不刷新了。
    /// </summary>
    private async Task<WatchlistResponse> LoadWatchlistCoreAsync(CancellationToken ct = default)
    {
        var response = await _api!.GetWatchlistAsync(ct);
        Watchlist.Clear();
        foreach (var row in response.Items)
        {
            Watchlist.Add(row);
        }

        UnreadNotifications = response.Unread;
        ClientLog.Write(
            $"追剧清单: 返回 {response.Items.Count} 条 [{string.Join(",", response.Items.Select(r => r.SeriesId))}] " +
            $"未读 {response.Unread}");
        return response;
    }

    private async Task RefreshWatchlistAsync()
    {
        if (_api is null || IsBusy)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var response = await LoadWatchlistCoreAsync();
            StatusText = $"追剧清单 {Watchlist.Count} 部 · 未读提醒 {response.Unread} 条";
        });
    }

    private async Task CheckUpdatesAsync()
    {
        if (_api is null || IsBusy)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await _api.CheckWatchlistAsync();
            var response = await LoadWatchlistCoreAsync();
            StatusText = $"已检查更新 · 追剧 {Watchlist.Count} 部 · 未读提醒 {response.Unread} 条";
        });
    }

    private async Task MarkAllReadAsync()
    {
        if (_api is null || IsBusy)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await _api.MarkWatchlistReadAsync();
            var response = await LoadWatchlistCoreAsync();
            ClientLog.Write($"追剧全部已读, 剩余未读 {response.Unread}");
            StatusText = $"已标记全部已读 · 剩余未读提醒 {response.Unread} 条";
        });
    }

    private async Task AddToWatchlistAsync()
    {
        if (_api is null || Detail is null || IsBusy)
        {
            return;
        }

        var seriesId = Detail.SeriesId;
        var title = Detail.Title;
        await RunAsync(async () =>
        {
            await _api.AddWatchlistAsync(seriesId);
            await LoadWatchlistCoreAsync();
            ClientLog.Write($"加入追剧: {seriesId} 《{title}》, 清单 {Watchlist.Count} 部");
            StatusText = $"已加入追剧: 《{title}》· 清单 {Watchlist.Count} 部";
        });
    }

    private async Task RemoveWatchlistAsync(object? parameter)
    {
        if (_api is null || parameter is not WatchlistRow row || IsBusy)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await _api.RemoveWatchlistAsync(row.SeriesId);
            await LoadWatchlistCoreAsync();
            ClientLog.Write($"移出追剧: {row.SeriesId} 《{row.Title}》, 清单 {Watchlist.Count} 部");
            StatusText = $"已移出追剧: 《{row.Title}》· 清单 {Watchlist.Count} 部";
        });
    }

    private async Task<bool> RunAsync(Func<Task> action)
    {
        IsBusy = true;
        ErrorText = null;
        var ok = false;
        try
        {
            await action();
            ok = true;
        }
        catch (OperationCanceledException)
        {
            // 调用方取消: 不当作错误提示
        }
        catch (ApiException error)
        {
            ErrorText = error.Message;
            ClientLog.Error("接口", error);
        }
        catch (Exception error)
        {
            ErrorText = error.Message;
            ClientLog.Error("未预期", error);
        }
        finally
        {
            IsBusy = false;
            if (_reloadRankPending)
            {
                _reloadRankPending = false;
                if (BackendReady)
                {
                    _ = LoadRankAsync();
                }
            }
        }

        return ok;
    }

    private void RaiseCommandStates()
    {
        LoadRankCommand.RaiseCanExecuteChanged();
        SearchCommand.RaiseCanExecuteChanged();
        OpenAndPlayRankCommand.RaiseCanExecuteChanged();
        // 漏掉这条会让首页封面与「查看详情」一直停在启动时的禁用态:
        // WPF 不会替自定义 ICommand 重新询问 CanExecute, 只有显式通知才会刷新。
        OpenDetailRankCommand.RaiseCanExecuteChanged();
        OpenAndPlaySearchCommand.RaiseCanExecuteChanged();
        OpenAndPlayWatchlistCommand.RaiseCanExecuteChanged();
        RefreshWatchlistCommand.RaiseCanExecuteChanged();
        CheckUpdatesCommand.RaiseCanExecuteChanged();
        MarkAllReadCommand.RaiseCanExecuteChanged();
        AddToWatchlistCommand.RaiseCanExecuteChanged();
        RemoveWatchlistCommand.RaiseCanExecuteChanged();
        PlayEpisodeCommand.RaiseCanExecuteChanged();
        DownloadEpisodeCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        CancelDetailLoad();
        Account.Dispose();
        Downloads.Dispose();
        _api?.Dispose();
        _backend.Dispose();
    }
}
