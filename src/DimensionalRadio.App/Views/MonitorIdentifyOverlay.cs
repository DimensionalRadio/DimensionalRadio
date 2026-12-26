using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 「识别屏幕」浮层：在每块物理显示器中央短暂显示大号编号与分辨率，
/// 挂载 WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT，不抢焦点也不挡鼠标。
/// </summary>
public static class MonitorIdentifyOverlay
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;

    public static void ShowAll()
    {
        var monitors = Monitors.All();
        if (monitors.Count == 0) return;

        foreach (var mon in monitors)
        {
            var (dpiX, dpiY) = GetMonitorDpiScale(mon);
            var cardW = Math.Clamp(mon.Width / dpiX * 0.22, 220, 320);
            var cardH = Math.Clamp(mon.Height / dpiY * 0.22, 160, 220);

            var numText = new TextBlock
            {
                Text = (mon.Index + 1).ToString(),
                FontSize = 72,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var subText = new TextBlock
            {
                Text = $"{(mon.Index == 0 ? "主屏" : "副屏")} · {mon.Width}×{mon.Height}",
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromArgb(0xD8, 0xE2, 0xE8, 0xF0)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            };

            var panel = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            panel.Children.Add(numText);
            panel.Children.Add(subText);

            var border = new Border
            {
                CornerRadius = new CornerRadius(20),
                Background = new SolidColorBrush(Color.FromArgb(0xD4, 0x11, 0x15, 0x22)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1.5),
                Child = panel
            };

            var window = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                Topmost = true,
                IsHitTestVisible = false,
                Width = cardW,
                Height = cardH,
                Content = border,
                Opacity = 0
            };

            var targetPxW = (int)Math.Round(cardW * dpiX);
            var targetPxH = (int)Math.Round(cardH * dpiY);
            var targetPxX = mon.Left + (mon.Width - targetPxW) / 2;
            var targetPxY = mon.Top + (mon.Height - targetPxH) / 2;

            window.SourceInitialized += (_, _) =>
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                var style = GetWindowLong(hwnd, GwlExStyle);
                SetWindowLong(hwnd, GwlExStyle, style | WsExToolWindow | WsExNoActivate | WsExTransparent);
                SetWindowPos(hwnd, IntPtr.Zero, targetPxX, targetPxY, targetPxW, targetPxH, SwpNoZOrder | SwpNoActivate);
            };

            window.Loaded += (_, _) =>
            {
                var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180));
                window.BeginAnimation(UIElement.OpacityProperty, fadeIn);

                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(320));
                    fadeOut.Completed += (_, _) => window.Close();
                    window.BeginAnimation(UIElement.OpacityProperty, fadeOut);
                };
                timer.Start();
            };

            window.Show();
        }
    }

    private static (double ScaleX, double ScaleY) GetMonitorDpiScale(MonitorBounds mon)
    {
        try
        {
            var pt = new NativePoint { X = mon.Left + mon.Width / 2, Y = mon.Top + mon.Height / 2 };
            var hMon = MonitorFromPoint(pt, MonitorDefaultToNearest);
            if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MdtEffectiveDpi, out var dpiX, out var dpiY) == 0 && dpiX > 0 && dpiY > 0)
                return (dpiX / 96.0, dpiY / 96.0);
        }
        catch
        {
        }
        return (1.0, 1.0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr hwndInsertAfter, int x, int y, int cx, int cy, uint flags);
}
