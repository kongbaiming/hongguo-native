using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using HongguoClient.Diagnostics;
using HongguoClient.Playback;
using HongguoClient.ViewModels;
using HongguoClient.Views;

namespace HongguoClient;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private readonly Dictionary<string, UserControl> _pages = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<NavigationItem> _navItems = new()
    {
        new("home", "首页", "\uE80F"),
        new("theatre", "剧场", "\uE8B2"),
        new("search", "搜索", "\uE721"),
        new("profile", "我的", "\uE77B"),
    };
    private PlayerWindow? _player;
    private MiniPlayerWindow? _miniPlayer;
    private Thickness _pageHostMargin;
    private GridLength _navWidth;
    private string _currentPage = "home";
    private string _lastBrowsePage = "home";
    private bool _navigating;
    private bool _playerActive;
    private bool _pipActive;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        NavList.ItemsSource = _navItems;

        Loaded += async (_, _) =>
        {
            await _viewModel.InitializeAsync();
            SyncNavSelection();
        };
        Loaded += (_, _) => ReportDisplayScale();
        DpiChanged += (_, _) => ReportDisplayScale();
        SourceInitialized += (_, _) => ApplyMica();
        _viewModel.PlayRequested += OpenPlayer;
        _viewModel.DetailOpened += () => Navigate("detail");
        TitleSearchBox.KeyDown += OnTitleSearchKeyDown;
        Closed += (_, _) =>
        {
            _player?.ShutdownForExit();
            CloseMiniPlayer();
            _viewModel.Dispose();
        };

        Navigate("home");
    }

    /// <summary>页面导航入口。供首页等视图里的"去剧场"按钮调用。</summary>
    public void Navigate(string key)
    {
        if (string.Equals(key, "benefit", StringComparison.OrdinalIgnoreCase))
        {
            key = "home";
        }

        if (!_pages.ContainsKey(key))
        {
            _pages[key] = key switch
            {
                "theatre" => new TheatrePage(),
                "search" => new SearchPage(),
                "profile" => new ProfilePage(),
                "detail" => new DetailPage(),
                _ => new HomePage(),
            };
        }

        _navigating = true;
        try
        {
            _currentPage = _pages.ContainsKey(key) ? key : "home";
            if (_currentPage != "detail")
            {
                _lastBrowsePage = _currentPage;
            }
            PageHost.Content = _pages[_currentPage];
            var item = _navItems.FirstOrDefault(nav => nav.Key == _currentPage);
            if (item is not null)
            {
                NavList.SelectedItem = item;
            }
        }
        finally
        {
            _navigating = false;
        }

        if (_currentPage == "profile")
        {
            _ = _viewModel.Account.RefreshAsync();
        }

        SyncNavSelection();
    }

    private void SyncNavSelection()
    {
        _navigating = true;
        try
        {
            var selected = _navItems.FirstOrDefault(item => item.Key == _currentPage);
            if (selected is not null)
            {
                NavList.SelectedItem = selected;
            }
        }
        finally
        {
            _navigating = false;
        }
    }


    /// <summary>从全宽详情页返回来源浏览页。</summary>
    public void NavigateBackFromDetail()
    {
        _viewModel.ClearDetailCommand.Execute(null);
        Navigate(_lastBrowsePage);
    }
    private void OnNavSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_navigating || e.AddedItems.OfType<NavigationItem>().FirstOrDefault() is not { } item)
        {
            return;
        }

        if (_playerActive)
        {
            _playerActive = false;
            NavColumn.Width = _navWidth;
            NavRail.Visibility = Visibility.Visible;
            StatusBar.Visibility = Visibility.Visible;
            PageHost.Margin = _pageHostMargin;
        }

        Navigate(item.Key);
    }

    private int _navMode = -1;

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = ActualWidth;
        var mode = width < 820 ? 2 : width < 1040 ? 1 : 0;
        if (mode == _navMode)
        {
            return;
        }

        // 换 ItemTemplate 会重建全部导航容器, 拖动窗口时不能逐像素做
        _navMode = mode;
        if (!_playerActive)
        {
            NavColumn.Width = new GridLength(mode == 0 ? 214 : mode == 1 ? 60 : 56);
            NavFoot.Visibility = mode == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        NavList.ItemTemplate = mode == 0
            ? (DataTemplate)Application.Current.Resources["NavItemTemplate"]
            : (DataTemplate)Application.Current.Resources["NavItemCompactTemplate"];
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            TitleSearchBox.Focus();
            TitleSearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        // Esc: 播放中交给播放器；否则退搜索态 / 失焦
        if (e.Key == Key.Escape)
        {
            if (_playerActive)
            {
                return;
            }

            if (_viewModel.IsSearchMode)
            {
                _viewModel.ClearSearchModeCommand.Execute(null);
                e.Handled = true;
            }
            else if (TitleSearchBox.IsFocused)
            {
                TitleSearchBox.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                e.Handled = true;
            }

            return;
        }

        // Ctrl+1..4 直达四个页面
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
            && e.Key is >= Key.D1 and <= Key.D4)
        {
            var keys = new[] { "home", "theatre", "search", "profile" };
            Navigate(keys[e.Key - Key.D1]);
            e.Handled = true;
        }
    }

    private void OnTitleSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        Navigate("search");
        if (_viewModel.SearchCommand.CanExecute(null))
        {
            _viewModel.SearchCommand.Execute(null);
        }

    }

    private void OpenPlayer(PlaybackRequest request)
    {
        try
        {
            EnsurePlayer();
            if (_pipActive)
            {
                ExitPip();
            }

            EnterPlayerChrome();
            _player!.Enqueue(request);
            _navigating = true;
            try
            {
                _currentPage = "player";
                PageHost.Content = _player;
                PageHost.Margin = new Thickness(0);
            }
            finally
            {
                _navigating = false;
            }

            _player.Focus();
            ClientLog.Write($"[player] 站内播放: {request.Title}");
        }
        catch (Exception error)
        {
            ClientLog.Error("打开播放器", error);
        }
    }

    private void EnsurePlayer()
    {
        if (_player is not null)
        {
            return;
        }

        _player = new PlayerWindow();
        _player.ExitRequested += ClosePlayer;
        _player.PipRequested += EnterPip;
        _player.PipExpandRequested += ExitPip;
    }

    private void EnterPlayerChrome()
    {
        if (_playerActive)
        {
            return;
        }

        _playerActive = true;
        _pageHostMargin = PageHost.Margin;
        _navWidth = NavColumn.Width;
        NavColumn.Width = new GridLength(0);
        NavRail.Visibility = Visibility.Collapsed;
        StatusBar.Visibility = Visibility.Collapsed;
        ErrorBanner.Visibility = Visibility.Collapsed;
    }

    private void LeavePlayerChrome()
    {
        if (!_playerActive)
        {
            return;
        }

        _playerActive = false;
        NavColumn.Width = _navWidth;
        NavRail.Visibility = Visibility.Visible;
        StatusBar.Visibility = Visibility.Visible;
        PageHost.Margin = _pageHostMargin;
    }

    private void ClosePlayer()
    {
        CloseMiniPlayer();
        if (!_playerActive && !_pipActive)
        {
            Navigate(_lastBrowsePage);
            ClientLog.Write("[player] 退出站内播放");
            return;
        }

        LeavePlayerChrome();
        _pipActive = false;
        Navigate(_lastBrowsePage);
        ClientLog.Write("[player] 退出站内播放");
    }

    private void EnterPip()
    {
        if (_player is null || _pipActive)
        {
            return;
        }

        try
        {
            using (_player.BeginReparent())
            {
                if (ReferenceEquals(PageHost.Content, _player))
                {
                    PageHost.Content = null;
                }

                if (_miniPlayer is null)
                {
                    _miniPlayer = new MiniPlayerWindow { Owner = this };
                    _miniPlayer.ExpandRequested += ExitPip;
                    _miniPlayer.ClosePlayRequested += () =>
                    {
                        _player?.RequestExitFromHost();
                    };
                }

                _miniPlayer.Attach(_player);
                PlaceMiniWindow(_miniPlayer);
                _miniPlayer.Show();
            }

            _player.SetPipMode(true);
            // 小窗已有「还原/关闭」顶栏，收起播放器内顶栏避免重复且被 WebView2 挡住
            _player.SetChromeVisible(false);
            _pipActive = true;
            LeavePlayerChrome();
            Navigate(_lastBrowsePage);
            ClientLog.Write("[player] 进入小窗播放");
        }
        catch (Exception error)
        {
            ClientLog.Error("进入小窗", error);
        }
    }

    private void ExitPip()
    {
        if (_player is null || !_pipActive)
        {
            return;
        }

        try
        {
            using (_player.BeginReparent())
            {
                _miniPlayer?.Detach();
                if (_miniPlayer is not null)
                {
                    _miniPlayer.CloseQuietly();
                    _miniPlayer = null;
                }

                EnterPlayerChrome();
                _navigating = true;
                try
                {
                    _currentPage = "player";
                    PageHost.Content = _player;
                    PageHost.Margin = new Thickness(0);
                }
                finally
                {
                    _navigating = false;
                }
            }

            _player.SetPipMode(false);
            _player.SetChromeVisible(true);
            _pipActive = false;
            _player.Focus();
            Activate();
            // WebView2 从置顶小窗挪回主窗后偶发黑屏，轻推一次 HWND 合成
            _player.NudgeWebSurface();
            ClientLog.Write("[player] 小窗还原为播放页");
        }
        catch (Exception error)
        {
            ClientLog.Error("还原小窗", error);
        }
    }

    private void CloseMiniPlayer()
    {
        if (_miniPlayer is null && !_pipActive)
        {
            return;
        }

        try
        {
            if (_player is not null)
            {
                using (_player.BeginReparent())
                {
                    _miniPlayer?.Detach();
                }

                _player.SetPipMode(false);
                _player.SetChromeVisible(true);
            }

            if (_miniPlayer is not null)
            {
                _miniPlayer.CloseQuietly();
                _miniPlayer = null;
            }
        }
        catch (Exception error)
        {
            ClientLog.Error("关闭小窗", error);
        }
        finally
        {
            _pipActive = false;
        }
    }

    private void PlaceMiniWindow(MiniPlayerWindow mini)
    {
        var work = SystemParameters.WorkArea;
        // 略放大：给双行底栏 + 顶栏「还原/关闭」留足空间，避免控件被裁成单字
        mini.Width = 560;
        mini.Height = 368;
        mini.Left = Math.Max(work.Left + 16, work.Right - mini.Width - 24);
        mini.Top = Math.Max(work.Top + 16, work.Bottom - mini.Height - 24);
    }

    private double _lastScale;

    private void ReportDisplayScale()
    {
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        // DpiChanged 在窗口移动/缩放时会被连发, 相同值就别再记日志和重绘二维码
        if (Math.Abs(scale - _lastScale) < 0.001)
        {
            return;
        }

        _lastScale = scale;
        ClientLog.Write($"[layout] 屏幕缩放比 {scale:0.##}");
        _viewModel.Account.SetDisplayScale(scale);
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            SystemCommands.RestoreWindow(this);
        }
        else
        {
            SystemCommands.MaximizeWindow(this);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void ApplyMica()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            // DWMWA_SYSTEMBACKDROP_TYPE = 38, DWMSBT_MAINWINDOW = 2 (Mica)
            var value = 2;
            _ = DwmSetWindowAttribute(handle, 38, ref value, sizeof(int));
        }
        catch (Exception error)
        {
            // Windows 10 不支持 Mica，保持纯色背景即可。
            ClientLog.Write($"[shell] Mica 不可用: {error.Message}");
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
