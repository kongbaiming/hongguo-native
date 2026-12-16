using System.Windows;
using System.Windows.Input;

namespace HongguoClient;

/// <summary>哔哩风格置顶小窗：承接 PlayerWindow；顶栏「还原 / 关闭」在 WebView2 外可点。</summary>
public partial class MiniPlayerWindow : Window
{
    private Point? _dragOrigin;
    private bool _suppressClose;

    public event Action? ExpandRequested;
    public event Action? ClosePlayRequested;

    public MiniPlayerWindow()
    {
        InitializeComponent();
        PreviewMouseLeftButtonDown += OnDragStart;
        PreviewMouseMove += OnDragMove;
        PreviewMouseLeftButtonUp += (_, _) => _dragOrigin = null;
        Closing += OnClosing;
    }

    public void Attach(PlayerWindow player)
    {
        Host.Content = player;
        TitleLabel.Text = string.IsNullOrWhiteSpace(player.TitleText.Text)
            ? "小窗播放"
            : player.TitleText.Text;
        Title = TitleLabel.Text;
    }

    public PlayerWindow? Detach()
    {
        var player = Host.Content as PlayerWindow;
        Host.Content = null;
        return player;
    }

    public void CloseQuietly()
    {
        _suppressClose = true;
        Close();
    }

    private void OnExpandClick(object sender, RoutedEventArgs e)
    {
        ExpandRequested?.Invoke();
    }

    private void OnClosePlayClick(object sender, RoutedEventArgs e)
    {
        ClosePlayRequested?.Invoke();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_suppressClose)
        {
            return;
        }

        // 点任务栏/Alt+F4：默认还原到完整播放页，而不是悄悄丢掉播放器
        e.Cancel = true;
        ExpandRequested?.Invoke();
    }

    private void OnDragStart(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject node)
        {
            var current = node;
            while (current is not null)
            {
                if (current is System.Windows.Controls.Button
                    or System.Windows.Controls.ListBox
                    or System.Windows.Controls.Slider
                    or System.Windows.Controls.ComboBox
                    or System.Windows.Controls.TextBox)
                {
                    return;
                }

                current = System.Windows.Media.VisualTreeHelper.GetParent(current) as DependencyObject;
            }
        }

        _dragOrigin = e.GetPosition(this);
    }

    private void OnDragMove(object sender, MouseEventArgs e)
    {
        if (_dragOrigin is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var now = e.GetPosition(this);
        if (Math.Abs(now.X - _dragOrigin.Value.X) < 3 && Math.Abs(now.Y - _dragOrigin.Value.Y) < 3)
        {
            return;
        }

        _dragOrigin = null;
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // 鼠标已松开
        }
    }
}
