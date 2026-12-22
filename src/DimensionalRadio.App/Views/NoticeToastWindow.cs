using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 桌面轻提示：主程序在前台时贴在主窗口下方居中，主程序不在焦点时贴桌面右上角。
/// 不抢焦点、不挡鼠标，过几秒自己淡出。
/// </summary>
internal sealed class NoticeToastWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    private readonly Ellipse _dot;
    private readonly TextBlock _messageText;
    private readonly DispatcherTimer _hideTimer;
    private int _fadeGeneration;

    public NoticeToastWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        IsHitTestVisible = false;
        Focusable = false;

        _dot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Fill = new SolidColorBrush(Color.FromRgb(0x6C, 0x8C, 0xFF))
        };

        var tagText = new TextBlock
        {
            Text = "次元电台",
            Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };

        var sepText = new TextBlock
        {
            Text = " · ",
            Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };

        _messageText = new TextBlock
        {
            Text = "已接管媒体信息，并提供高清封面图",
            Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(_dot);
        row.Children.Add(tagText);
        row.Children.Add(sepText);
        row.Children.Add(_messageText);

        var pill = new Border
        {
            CornerRadius = new CornerRadius(18),
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x16, 0x18, 0x22)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 8, 16, 8),
            Margin = new Thickness(12),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 16,
                ShadowDepth = 4,
                Opacity = 0.42
            },
            Child = row
        };

        Content = pill;

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2600) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            FadeOutAndHide();
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        _hideTimer.Stop();
        base.OnClosed(e);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var style = GetWindowLong(hwnd, GwlExStyle);
        SetWindowLong(hwnd, GwlExStyle, style | WsExToolWindow | WsExNoActivate | WsExTransparent);
    }

    public void ShowToast(string message, string? accentHex = null)
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        _dot.Fill = ParseAccentBrush(accentHex);
        _messageText.Text = message;

        _fadeGeneration++;
        _hideTimer.Stop();

        if (!IsVisible)
        {
            Opacity = 0;
            Show();
        }

        UpdateLayout();
        PositionToast();

        BeginAnimation(OpacityProperty, null);
        BeginAnimation(OpacityProperty, new DoubleAnimation(Opacity, 1, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });

        _hideTimer.Start();
    }

    private void FadeOutAndHide()
    {
        var gen = _fadeGeneration;
        var anim = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        anim.Completed += (_, _) =>
        {
            if (gen == _fadeGeneration && IsVisible) Hide();
        };
        BeginAnimation(OpacityProperty, anim);
    }

    private void PositionToast()
    {
        var workArea = SystemParameters.WorkArea;
        var w = ActualWidth > 0 ? ActualWidth : 360;
        var h = ActualHeight > 0 ? ActualHeight : 60;

        var main = Application.Current?.MainWindow;
        var mainFocused = main is { IsVisible: true, IsActive: true } &&
                          main.WindowState != WindowState.Minimized &&
                          main.ActualWidth > 0 &&
                          main.ActualHeight > 0;

        double left;
        double top;

        if (mainFocused)
        {
            var bounds = main!.WindowState == WindowState.Maximized
                ? workArea
                : new Rect(main.Left, main.Top, main.ActualWidth, main.ActualHeight);

            left = bounds.Left + (bounds.Width - w) / 2;
            top = bounds.Bottom - h - 92;
        }
        else
        {
            left = workArea.Right - w - 20;
            top = workArea.Top + 20;
        }

        var maxLeft = Math.Max(workArea.Left, workArea.Right - w);
        var maxTop = Math.Max(workArea.Top, workArea.Bottom - h);
        Left = Math.Clamp(left, workArea.Left, maxLeft);
        Top = Math.Clamp(top, workArea.Top, maxTop);
    }

    private static SolidColorBrush ParseAccentBrush(string? hex)
    {
        if (!string.IsNullOrWhiteSpace(hex))
        {
            try
            {
                if (ColorConverter.ConvertFromString(hex) is Color color)
                    return new SolidColorBrush(color);
            }
            catch { }
        }
        return new SolidColorBrush(Color.FromRgb(0x6C, 0x8C, 0xFF));
    }
}