using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;

[assembly: AssemblyMetadata("PluginFooter",
    "免责声明：本插件仅在局域网内提供遥控入口，不连接外网、不上传数据。\n启用后请仅在信任的局域网中使用，并妥善保管配对码与二维码。")]

namespace DimensionalRadio.Plugins.RemoteControl;

public sealed class RemoteControlPlugin : ILyricsPanelPlugin, IOpenSourcePlugin, ILegalNoticePlugin
{
    private sealed record TokenState(string Token);

    private static readonly string TokenPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "plugins-data", "remote-control.json");

    private IPluginContext? _context;
    private RemoteHttpServer? _server;
    private RemotePairingWindow? _pairingWindow;
    private RemoteToastWindow? _toastWindow;

    private string _token = string.Empty;
    private int _activePort;
    private string? _lastStartError;
    private LyricDocument? _doc;
    private int _lineIndex = -1;
    private long _lyricsVersion;
    private long _coverVersion;
    private string _coverSig = string.Empty;
    private string? _cachedAccent;

    public string Id => "remote-control";

    public string Name => "远程遥控";

    public string Description => "局域网内用手机、平板或网页实时控制播放、系统音量、壁纸演出并查看滚动歌词";

    public string Version => GetType().Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public string Author => "Gorden";

    public string Copyright => "© Gorden";

    public IReadOnlyList<OssNotice> OpenSourceNotices =>
    [
        new("QRCoder", "1.6.0", "MIT", "https://github.com/codebude/QRCoder", "生成局域网扫码直连二维码")
    ];

    public string PrivacyPolicy =>
        """
        - **局域网监听**：启用后会在本机所有网卡上监听你设置的端口（默认 17890），提供 HTTP / WebSocket 遥控页面供同一局域网内的设备访问；本插件不连接外部网络，也不上传任何数据。
        - **配对凭据**：首次启用时在本机随机生成 6 位数字配对码，保存在 `%LOCALAPPDATA%\DimensionalRadio\plugins-data\remote-control.json`，仅用于校验局域网内请求；包含配对码的二维码只在本机的配对窗口里显示，不会发送到外部。
        - **远程可访问内容**：通过校验的局域网设备可以读取当前曲目、播放进度、歌词、封面与系统音量状态，并发起播放控制、音量调节以及壁纸 / 演出开关操作；这些数据仅在局域网内实时传输，不写入日志，也不上传到任何服务器。
        - **网络诊断**：配对窗口里的诊断只读取本机网卡、局域网 IP 与 Windows 防火墙状态，并探测本机回环地址上的服务，不发起外网请求。
        """;

    public string TermsOfUse =>
        """
        - 本插件启用后会在局域网开放一个无需账号、仅凭配对码访问的遥控端口，请仅在信任的局域网（如家庭 Wi-Fi）中使用，不要将端口映射或暴露到公网，也不要向不信任的人展示配对二维码或配对码。
        - 因路由器 AP 隔离、系统防火墙或网络环境导致的连接异常由使用者自行排查；因网络暴露、配对码泄露或第三方设备接入造成的风险与损失由使用者自行承担。
        - 本插件为本地辅助控制工具，不提供任何在线服务，也不对第三方遥控页面内的设备或浏览器行为负责。
        """;

    public IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("enabled", "启用远程控制", "在局域网开放 HTTP / WebSocket 遥控入口", PluginSettingType.Flag, "false"),
        new("port", "监听端口", "默认 17890，需放行局域网入站", PluginSettingType.Text, "17890", ShowWhen: "enabled=true"),
        new("show-pairing", "显示配对二维码", "弹出局域网扫码直连窗口", PluginSettingType.Flag, "false", Group: "提示与配对", ShowWhen: "enabled=true"),
        new("show-toast", "显示远程操作提示", "远程操作时显示轻量提示", PluginSettingType.Flag, "true", Group: "提示与配对", ShowWhen: "enabled=true")
    ];

    public void Initialize(IPluginContext context)
    {
        _context = context;
        _token = LoadOrCreateToken();
    }

    public void RefreshPanel()
    {
        if (_context is null) return;

        var enabled = ReadBool("enabled");
        var port = ReadPort();
        var showPairing = ReadBool("show-pairing");

        if (enabled && (_server is null || _activePort != port))
        {
            _server ??= new RemoteHttpServer(
                _context,
                () => _token,
                () => _cachedAccent,
                () => (_doc, _lineIndex, _lyricsVersion),
                ReadCoverInfo,
                count => Application.Current?.Dispatcher.BeginInvoke(() => UpdatePairingWindow(count)),
                NotifyRemoteAction);

            try
            {
                _server.Start(port);
                _activePort = port;
                _lastStartError = null;
                _context.Log($"远程遥控服务已启动：端口 {port}");
            }
            catch (Exception exception)
            {
                _lastStartError = exception.Message;
                _context.Log($"远程遥控端口 {port} 启动失败：{exception.Message}");
                _server.Dispose();
                _server = null;
                _activePort = 0;
            }
        }
        else if (!enabled && _server is not null)
        {
            _server.Dispose();
            _server = null;
            _activePort = 0;
            _lastStartError = null;
            CloseToastWindow();
            _context.Log("远程遥控服务已停止");
        }

        if (showPairing && _pairingWindow is null)
        {
            _pairingWindow = new RemotePairingWindow(ResetToken);
            _pairingWindow.Closed += (_, _) =>
            {
                _pairingWindow = null;
                if (ReadBool("show-pairing")) _context?.SetSetting("show-pairing", "false");
            };
            _pairingWindow.Show();
        }
        else if (!showPairing && _pairingWindow is not null)
        {
            _pairingWindow.Close();
            _pairingWindow = null;
        }

        UpdatePairingWindow(_server?.ClientCount ?? 0);
    }

    public void OnLyricsFrame(LyricsPanelFrame frame)
    {
        if (!ReferenceEquals(_doc, frame.Document))
        {
            _doc = frame.Document;
            Interlocked.Increment(ref _lyricsVersion);
        }

        _lineIndex = frame.LineIndex;
    }

    public void Shutdown()
    {
        CloseToastWindow();

        _pairingWindow?.Close();
        _pairingWindow = null;

        _server?.Dispose();
        _server = null;
        _activePort = 0;
        _context = null;
    }

    private void NotifyRemoteAction(string text)
    {
        if (!ReadBool("show-toast")) return;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_context is null || !ReadBool("enabled") || !ReadBool("show-toast")) return;
            _toastWindow ??= new RemoteToastWindow();
            _toastWindow.ShowToast(text, _cachedAccent ?? _context.GetThemeAccent());
        });
    }

    private void CloseToastWindow()
    {
        if (_toastWindow is null) return;
        var win = _toastWindow;
        _toastWindow = null;
        if (Application.Current?.Dispatcher.CheckAccess() == true)
            win.Close();
        else
            Application.Current?.Dispatcher.BeginInvoke(win.Close);
    }

    private (long Version, bool HasCover) ReadCoverInfo()
    {
        var pb = _context?.GetPlayback();
        var bytes = _context?.GetCoverImage();
        var hasCover = bytes is { Length: > 0 };
        var trackKey = pb is { HasSession: true } ? $"{pb.Title}\u0001{pb.Artist}\u0001{pb.Album}" : string.Empty;
        var sig = hasCover
            ? $"{trackKey}\u0002{bytes!.Length}\u0002{bytes[0]}\u0002{bytes[bytes.Length / 2]}\u0002{bytes[^1]}"
            : trackKey;

        if (!string.Equals(sig, _coverSig, StringComparison.Ordinal))
        {
            _coverSig = sig;
            _cachedAccent = hasCover ? _context?.GetCoverAccent() : null;
            Interlocked.Increment(ref _coverVersion);
        }

        return (Volatile.Read(ref _coverVersion), hasCover);
    }

    private void UpdatePairingWindow(int clients)
    {
        _pairingWindow?.UpdateInfo(ReadPort(), _token, clients, _activePort > 0, _lastStartError);
    }

    private void ResetToken()
    {
        _token = GenerateToken();
        SaveToken(_token);
        _server?.DisconnectAllClients();
        UpdatePairingWindow(0);
    }

    private int ReadPort() =>
        int.TryParse(_context?.GetSetting("port"), out var p) && p is >= 1024 and <= 65535 ? p : 17890;

    private bool ReadBool(string key) => _context?.GetSetting(key) is "1" or "true" or "True";

    private static string LoadOrCreateToken()
    {
        try
        {
            if (File.Exists(TokenPath))
            {
                var state = JsonSerializer.Deserialize<TokenState>(File.ReadAllText(TokenPath));
                if (state is { Token.Length: >= 6 }) return state.Token;
            }
        }
        catch { }

        var token = GenerateToken();
        SaveToken(token);
        return token;
    }

    private static string GenerateToken() => RandomNumberGenerator.GetInt32(100000, 1000000).ToString();

    private static void SaveToken(string token)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TokenPath)!);
            File.WriteAllText(TokenPath, JsonSerializer.Serialize(new TokenState(token)));
        }
        catch { }
    }
}
