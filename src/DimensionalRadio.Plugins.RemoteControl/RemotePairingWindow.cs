using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QRCoder;

namespace DimensionalRadio.Plugins.RemoteControl;

internal sealed class RemotePairingWindow : Window
{
    private readonly Image _qrImage = new() { Width = 210, Height = 210 };
    private readonly TextBlock _urlText = new()
    {
        FontSize = 13,
        Foreground = Freeze(new SolidColorBrush(Color.FromRgb(0x93, 0xC5, 0xFD))),
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 12, 0, 4)
    };
    private readonly TextBlock _tokenText = new()
    {
        FontSize = 20,
        FontWeight = FontWeights.Bold,
        Foreground = Brushes.White,
        TextAlignment = TextAlignment.Center,
        Margin = new Thickness(0, 4, 0, 8)
    };
    private readonly TextBlock _statusText = new()
    {
        FontSize = 12,
        Foreground = Freeze(new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF))),
        TextAlignment = TextAlignment.Center,
        Margin = new Thickness(0, 0, 0, 14)
    };

    private readonly Border _diagBox;
    private readonly TextBlock _diagText = new()
    {
        FontSize = 11.5,
        Foreground = Freeze(new SolidColorBrush(Color.FromRgb(0xD1, 0xD5, 0xDB))),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 18
    };

    private string _currentUrl = string.Empty;
    private int _lastPort = 17890;
    private bool _lastRunning;
    private string? _lastError;

    public RemotePairingWindow(Action onResetToken)
    {
        Title = "远程遥控配对";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x18, 0x22)));
        Foreground = Brushes.White;

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 22) };
        panel.Children.Add(new TextBlock
        {
            Text = "手机扫码打开遥控器",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        panel.Children.Add(new TextBlock
        {
            Text = "请确保手机与电脑处于同一局域网 / Wi-Fi",
            FontSize = 12,
            Foreground = Freeze(new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF))),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 16)
        });

        var qrBox = new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = _qrImage
        };
        panel.Children.Add(qrBox);
        panel.Children.Add(_urlText);
        panel.Children.Add(_tokenText);
        panel.Children.Add(_statusText);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var copyBtn = MakeButton("复制地址", () =>
        {
            if (string.IsNullOrEmpty(_currentUrl)) return;
            Clipboard.SetText(_currentUrl);
            _statusText.Text = "已复制连接地址到剪贴板";
        });
        copyBtn.Margin = new Thickness(0, 0, 10, 0);

        var resetBtn = MakeButton("重置配对码", onResetToken);
        resetBtn.Margin = new Thickness(0, 0, 10, 0);

        var diagBtn = MakeButton("网络诊断", () => _ = RunDiagnosticsAsync());
        row.Children.Add(copyBtn);
        row.Children.Add(resetBtn);
        row.Children.Add(diagBtn);
        panel.Children.Add(row);

        _diagBox = new Border
        {
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 14, 0, 0),
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(10),
            Background = Freeze(new SolidColorBrush(Color.FromRgb(0x0E, 0x10, 0x17))),
            BorderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x2A, 0x2E, 0x3F))),
            BorderThickness = new Thickness(1),
            Child = _diagText
        };
        panel.Children.Add(_diagBox);

        Content = panel;
    }

    public void UpdateInfo(int port, string token, int clients, bool running, string? lastError = null)
    {
        _lastPort = port;
        _lastRunning = running;
        _lastError = lastError;
        var ip = RemoteNetworkDiagnostics.PickBestLanIpv4();
        var baseUrl = $"http://{ip}:{port}/";
        _currentUrl = $"{baseUrl}?token={Uri.EscapeDataString(token)}";
        _urlText.Text = baseUrl;
        _tokenText.Text = $"配对码：{token}";
        _statusText.Text = running
            ? $"服务运行中 · 已连接设备 {clients} 台"
            : (!string.IsNullOrWhiteSpace(lastError) ? $"端口 {port} 启动失败：{lastError}" : "端口未在监听");
        _qrImage.Source = BuildQr(_currentUrl);
    }

    private async Task RunDiagnosticsAsync()
    {
        _diagBox.Visibility = Visibility.Visible;
        _diagText.Text = "正在检测端口、局域网网卡与防火墙状态…";
        var report = await RemoteNetworkDiagnostics.RunAsync(_lastPort, _lastRunning, _lastError);
        _diagText.Text = report;
    }

    private static Button MakeButton(string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Padding = new Thickness(14, 7, 14, 7),
            Background = Freeze(new SolidColorBrush(Color.FromRgb(0x27, 0x2B, 0x3A))),
            Foreground = Brushes.White,
            BorderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x42, 0x56))),
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static BitmapImage BuildQr(string url)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data);
        var bytes = png.GetGraphic(10);

        using var ms = new MemoryStream(bytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static T Freeze<T>(T obj) where T : Freezable
    {
        obj.Freeze();
        return obj;
    }
}
