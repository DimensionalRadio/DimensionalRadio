using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DimensionalRadio.Plugins.RemoteControl;

internal sealed class RemoteHttpServer : IDisposable
{
    private sealed record CommandPayload(string? Action, double? Value);

    private sealed class AuthFailureState
    {
        public int FailCount;
        public DateTime WindowStartUtc = DateTime.UtcNow;
        public DateTime LockUntilUtc = DateTime.MinValue;
    }

    private readonly IPluginContext _context;
    private readonly Func<string> _getToken;
    private readonly Func<string?> _getAccent;
    private readonly Func<(LyricDocument? Doc, int LineIndex, long LyricsVersion)> _getLyrics;
    private readonly Func<(long Version, bool HasCover)> _getCoverInfo;
    private readonly Action<int>? _onClientCountChanged;
    private readonly Action<string>? _onActionNotice;

    private readonly ConcurrentDictionary<Guid, TcpClient> _wsClients = new();
    private readonly ConcurrentDictionary<string, AuthFailureState> _authFailures = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _connectionLimit = new(32, 32);

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private string _lastStateJson = string.Empty;
    private long _lastConnectNoticeTick;

    public RemoteHttpServer(
        IPluginContext context,
        Func<string> getToken,
        Func<string?> getAccent,
        Func<(LyricDocument? Doc, int LineIndex, long LyricsVersion)> getLyrics,
        Func<(long Version, bool HasCover)> getCoverInfo,
        Action<int>? onClientCountChanged = null,
        Action<string>? onActionNotice = null)
    {
        _context = context;
        _getToken = getToken;
        _getAccent = getAccent;
        _getLyrics = getLyrics;
        _getCoverInfo = getCoverInfo;
        _onClientCountChanged = onClientCountChanged;
        _onActionNotice = onActionNotice;
    }

    public int ClientCount => _wsClients.Count;

    public void Start(int port)
    {
        Stop();
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();

        var ct = _cts.Token;
        _ = Task.Run(() => AcceptLoopAsync(_listener, ct), ct);
        _ = Task.Run(() => BroadcastLoopAsync(ct), ct);
    }

    public void Stop()
    {
        var cts = _cts;
        _cts = null;
        cts?.Cancel();
        cts?.Dispose();

        try { _listener?.Stop(); } catch { }
        _listener = null;

        DisconnectAllClients();
    }

    public void DisconnectAllClients()
    {
        foreach (var pair in _wsClients)
        {
            if (_wsClients.TryRemove(pair.Key, out var client))
            {
                try { client.Close(); } catch { }
            }
        }
        _onClientCountChanged?.Invoke(0);
    }

    public void Dispose()
    {
        Stop();
        _sendLock.Dispose();
        _connectionLimit.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (!_connectionLimit.Wait(0))
                {
                    client.Close();
                    continue;
                }
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch
            {
                client?.Close();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(TimeSpan.FromSeconds(5));
            var (method, rawTarget, headers, body) = await ReadHttpRequestAsync(stream, readCts.Token).ConfigureAwait(false);
            if (method.Length == 0) { client.Close(); return; }

            var (path, queryToken) = SplitPathAndToken(rawTarget);
            headers.TryGetValue("x-token", out var headerToken);
            var token = !string.IsNullOrEmpty(headerToken) ? headerToken : queryToken;

            if (path == "/" || path == "/index.html")
            {
                await WriteTextAsync(stream, 200, "text/html; charset=utf-8", RemoteWebUi.Html, ct).ConfigureAwait(false);
                client.Close();
                return;
            }

            if (path == "/manifest.json")
            {
                await WriteTextAsync(stream, 200, "application/manifest+json; charset=utf-8", RemoteWebUi.ManifestJson, ct).ConfigureAwait(false);
                client.Close();
                return;
            }

            var remoteIp = ((IPEndPoint?)client.Client.RemoteEndPoint)?.Address.ToString() ?? "unknown";
            if (TryGetLockedRetryAfter(remoteIp, out var retryAfter))
            {
                await WriteTextAsync(stream, 429, "application/json; charset=utf-8",
                    $"{{\"error\":\"rate_limited\",\"retryAfter\":{retryAfter}}}", ct).ConfigureAwait(false);
                client.Close();
                return;
            }

            if (!TokenEquals(token, _getToken()))
            {
                var (lockedSeconds, remaining) = RecordAuthFailure(remoteIp);
                if (lockedSeconds > 0)
                {
                    await WriteTextAsync(stream, 429, "application/json; charset=utf-8",
                        $"{{\"error\":\"rate_limited\",\"retryAfter\":{lockedSeconds}}}", ct).ConfigureAwait(false);
                }
                else
                {
                    await WriteTextAsync(stream, 401, "application/json; charset=utf-8",
                        $"{{\"error\":\"unauthorized\",\"remaining\":{remaining}}}", ct).ConfigureAwait(false);
                }
                client.Close();
                return;
            }

            _authFailures.TryRemove(remoteIp, out _);

            if (path == "/ws" && headers.TryGetValue("sec-websocket-key", out var wsKey))
            {
                await UpgradeAndHoldWebSocketAsync(client, stream, wsKey, ct).ConfigureAwait(false);
                return;
            }

            switch (method, path)
            {
                case ("GET", "/api/state"):
                    await WriteTextAsync(stream, 200, "application/json; charset=utf-8", BuildStateJson(), ct).ConfigureAwait(false);
                    break;

                case ("GET", "/api/lyrics"):
                    await WriteTextAsync(stream, 200, "application/json; charset=utf-8", BuildLyricsJson(), ct).ConfigureAwait(false);
                    break;

                case ("GET", "/api/cover"):
                    var cover = _context.GetCoverImage();
                    if (cover is { Length: > 0 })
                        await WriteBytesAsync(stream, 200, GuessImageMime(cover), cover, ct).ConfigureAwait(false);
                    else
                        await WriteTextAsync(stream, 404, "application/json; charset=utf-8", """{"error":"no_cover"}""", ct).ConfigureAwait(false);
                    break;

                case ("POST", "/api/command"):
                    HandleCommand(body);
                    await WriteTextAsync(stream, 200, "application/json; charset=utf-8", """{"ok":true}""", ct).ConfigureAwait(false);
                    break;

                default:
                    await WriteTextAsync(stream, 404, "application/json; charset=utf-8", """{"error":"not_found"}""", ct).ConfigureAwait(false);
                    break;
            }

            try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
            client.Close();
        }
        catch
        {
            try { client.Close(); } catch { }
        }
        finally
        {
            try { _connectionLimit.Release(); } catch { }
        }
    }

    private void HandleCommand(string body)
    {
        CommandPayload? cmd = null;
        try
        {
            cmd = JsonSerializer.Deserialize<CommandPayload>(body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch { return; }

        if (string.IsNullOrWhiteSpace(cmd?.Action)) return;

        var pb = _context.GetPlayback();
        var host = _context.GetHostControlState();
        string? notice = null;

        switch (cmd.Action)
        {
            case "playPause":
                _context.SendMediaCommand(MediaCommand.PlayPause);
                notice = pb is { HasSession: true } ? (pb.IsPlaying ? "暂停播放" : "继续播放") : "播放 / 暂停";
                break;
            case "previous":
                _context.SendMediaCommand(MediaCommand.Previous);
                notice = "上一首";
                break;
            case "next":
                _context.SendMediaCommand(MediaCommand.Next);
                notice = "下一首";
                break;
            case "seek" when cmd.Value is { } sec:
                _context.SendMediaCommand(MediaCommand.Seek, sec);
                notice = $"跳转至 {FormatTime(sec)}";
                break;
            case "volume" when cmd.Value is { } vol:
                SystemVolumeController.SetVolume((float)vol);
                notice = $"系统音量 {Math.Round(Math.Clamp(vol, 0, 1) * 100)}%";
                break;
            case "mute" when cmd.Value is { } m:
                SystemVolumeController.SetMuted(m >= 0.5);
                notice = m >= 0.5 ? "已静音" : "取消静音";
                break;
            case "toggleWallpaperPause":
                _context.SendHostCommand(HostControlCommand.ToggleWallpaperPause);
                notice = host?.WallpaperPaused == true ? "恢复壁纸" : "暂停壁纸";
                break;
            case "toggleWallpaperAudio":
                _context.SendHostCommand(HostControlCommand.ToggleWallpaperAudio);
                notice = host?.WallpaperAudioEnabled == true ? "关闭壁纸声音" : "开启壁纸声音";
                break;
            case "exitWallpaper":
                _context.SendHostCommand(HostControlCommand.ExitWallpaper);
                notice = "关闭壁纸";
                break;
            case "toggleShow":
                _context.SendHostCommand(HostControlCommand.ToggleShow);
                notice = host?.ShowEnabled == true ? "关闭演出" : "开启演出";
                break;
            case "toggleShowPause":
                _context.SendHostCommand(HostControlCommand.ToggleShowPause);
                notice = host?.ShowPaused == true ? "恢复演出" : "暂停演出";
                break;
        }

        if (notice is not null) _onActionNotice?.Invoke(notice);
    }

    private static string FormatTime(double seconds)
    {
        var total = Math.Max(0, (int)Math.Floor(seconds));
        return $"{total / 60}:{total % 60:D2}";
    }

    private string BuildStateJson()
    {
        var pb = _context.GetPlayback();
        var host = _context.GetHostControlState();
        var (vol, muted) = SystemVolumeController.GetVolume();
        var (_, lineIndex, lyricsVer) = _getLyrics();
        var (coverVersion, hasCover) = _getCoverInfo();

        var state = new
        {
            hasSession = pb?.HasSession ?? false,
            isPlaying = pb?.IsPlaying ?? false,
            title = pb?.Title ?? string.Empty,
            artist = pb?.Artist ?? string.Empty,
            album = pb?.Album ?? string.Empty,
            position = pb?.PositionSeconds ?? 0,
            duration = pb?.DurationSeconds ?? 0,
            canSeek = host?.CanSeek ?? false,
            accent = _getAccent() ?? _context.GetThemeAccent(),
            coverVersion,
            hasCover,
            lyricsVersion = lyricsVer,
            lineIndex,
            volume = Math.Round(vol, 3),
            muted,
            wallpaperActive = host?.WallpaperActive ?? false,
            wallpaperPaused = host?.WallpaperPaused ?? false,
            wallpaperAudioEnabled = host?.WallpaperAudioEnabled ?? false,
            wallpaperTitle = host?.WallpaperTitle ?? string.Empty,
            showEnabled = host?.ShowEnabled ?? false,
            showPaused = host?.ShowPaused ?? false
        };

        return JsonSerializer.Serialize(state);
    }

    private string BuildLyricsJson()
    {
        var (doc, _, version) = _getLyrics();
        var payload = new
        {
            version,
            source = doc?.Source ?? string.Empty,
            lines = doc?.Lines.Select(l => new
            {
                start = l.Start,
                end = l.End,
                text = l.Text,
                translation = l.Translation,
                romanization = l.Romanization
            }) ?? []
        };
        return JsonSerializer.Serialize(payload);
    }

    private async Task UpgradeAndHoldWebSocketAsync(TcpClient client, NetworkStream stream, string secKey, CancellationToken ct)
    {
        var accept = Convert.ToBase64String(SHA1.HashData(
            Encoding.ASCII.GetBytes(secKey.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var handshake =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), ct).ConfigureAwait(false);

        var id = Guid.NewGuid();
        _wsClients[id] = client;
        _onClientCountChanged?.Invoke(_wsClients.Count);

        var now = Environment.TickCount64;
        var prev = Interlocked.Read(ref _lastConnectNoticeTick);
        if (now - prev >= 10_000 && Interlocked.CompareExchange(ref _lastConnectNoticeTick, now, prev) == prev)
            _onActionNotice?.Invoke("远程设备已连接");

        try
        {
            await SendWsTextAsync(stream, BuildStateJson(), ct).ConfigureAwait(false);

            var buf = new byte[1024];
            while (!ct.IsCancellationRequested && client.Connected)
            {
                var read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                if (read == 0) break;
                var opcode = buf[0] & 0x0F;
                if (opcode == 0x8) break; // Close
            }
        }
        catch { }
        finally
        {
            _wsClients.TryRemove(id, out _);
            _onClientCountChanged?.Invoke(_wsClients.Count);
            try { client.Close(); } catch { }
        }
    }

    private async Task BroadcastLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
                if (_wsClients.IsEmpty) continue;

                var json = BuildStateJson();
                if (string.Equals(json, _lastStateJson, StringComparison.Ordinal)) continue;
                _lastStateJson = json;

                var frame = BuildWsTextFrame(json);
                await _sendLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    foreach (var pair in _wsClients)
                    {
                        try
                        {
                            await pair.Value.GetStream().WriteAsync(frame, ct).ConfigureAwait(false);
                        }
                        catch
                        {
                            if (_wsClients.TryRemove(pair.Key, out var dead))
                            {
                                try { dead.Close(); } catch { }
                                _onClientCountChanged?.Invoke(_wsClients.Count);
                            }
                        }
                    }
                }
                finally { _sendLock.Release(); }
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private static async Task SendWsTextAsync(NetworkStream stream, string text, CancellationToken ct)
    {
        var frame = BuildWsTextFrame(text);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
    }

    private static byte[] BuildWsTextFrame(string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        var headerLen = payload.Length < 126 ? 2 : (payload.Length <= ushort.MaxValue ? 4 : 10);
        var frame = new byte[headerLen + payload.Length];
        frame[0] = 0x81;
        if (payload.Length < 126)
        {
            frame[1] = (byte)payload.Length;
        }
        else if (payload.Length <= ushort.MaxValue)
        {
            frame[1] = 126;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), (ushort)payload.Length);
        }
        else
        {
            frame[1] = 127;
            BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(2, 8), (ulong)payload.Length);
        }
        Buffer.BlockCopy(payload, 0, frame, headerLen, payload.Length);
        return frame;
    }

    private static async Task<(string Method, string Target, Dictionary<string, string> Headers, string Body)>
        ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var filled = 0;
        var headerEnd = -1;

        while (filled < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
            if (n == 0) return (string.Empty, string.Empty, new(), string.Empty);
            filled += n;

            headerEnd = IndexOfHeaderEnd(buffer, filled);
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0) return (string.Empty, string.Empty, new(), string.Empty);

        var headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headerText.Split("\r\n");
        var parts = lines[0].Split(' ');
        if (parts.Length < 2) return (string.Empty, string.Empty, new(), string.Empty);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        var bodyStart = headerEnd + 4;
        var contentLength = headers.TryGetValue("content-length", out var cl) && int.TryParse(cl, out var len)
            ? Math.Clamp(len, 0, 65536)
            : 0;

        var bodyBytes = new byte[contentLength];
        var already = Math.Min(contentLength, Math.Max(0, filled - bodyStart));
        if (already > 0) Buffer.BlockCopy(buffer, bodyStart, bodyBytes, 0, already);

        var offset = already;
        while (offset < contentLength)
        {
            var n = await stream.ReadAsync(bodyBytes.AsMemory(offset), ct).ConfigureAwait(false);
            if (n == 0) break;
            offset += n;
        }

        return (parts[0], parts[1], headers, Encoding.UTF8.GetString(bodyBytes, 0, offset));
    }

    private static int IndexOfHeaderEnd(byte[] buf, int length)
    {
        for (var i = 0; i <= length - 4; i++)
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        return -1;
    }

    private static (string Path, string Token) SplitPathAndToken(string rawTarget)
    {
        var q = rawTarget.IndexOf('?');
        if (q < 0) return (rawTarget, string.Empty);

        var path = rawTarget[..q];
        var query = rawTarget[(q + 1)..];
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            if (string.Equals(pair[..eq], "token", StringComparison.OrdinalIgnoreCase))
                return (path, Uri.UnescapeDataString(pair[(eq + 1)..]));
        }
        return (path, string.Empty);
    }

    private static string GuessImageMime(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return "image/png";
        if (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
            bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            return "image/webp";
        return "image/jpeg";
    }

    private static bool TokenEquals(string? provided, string expected)
    {
        if (string.IsNullOrEmpty(provided) || string.IsNullOrEmpty(expected)) return false;
        var a = Encoding.UTF8.GetBytes(provided);
        var b = Encoding.UTF8.GetBytes(expected);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private bool TryGetLockedRetryAfter(string ip, out int retryAfterSeconds)
    {
        retryAfterSeconds = 0;
        if (!_authFailures.TryGetValue(ip, out var state)) return false;

        lock (state)
        {
            var remaining = (state.LockUntilUtc - DateTime.UtcNow).TotalSeconds;
            if (remaining <= 0) return false;
            retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(remaining));
            return true;
        }
    }

    private (int LockedSeconds, int Remaining) RecordAuthFailure(string ip)
    {
        if (_authFailures.Count > 256)
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-15);
            foreach (var pair in _authFailures)
            {
                lock (pair.Value)
                {
                    if (pair.Value.WindowStartUtc < cutoff && pair.Value.LockUntilUtc < DateTime.UtcNow)
                        _authFailures.TryRemove(pair.Key, out _);
                }
            }
        }

        var state = _authFailures.GetOrAdd(ip, _ => new AuthFailureState());
        var now = DateTime.UtcNow;
        lock (state)
        {
            if ((now - state.WindowStartUtc).TotalMinutes >= 5 && state.LockUntilUtc <= now)
            {
                state.FailCount = 0;
                state.WindowStartUtc = now;
            }

            state.FailCount++;

            var lockSeconds = state.FailCount switch
            {
                >= 15 => 600,
                >= 10 => 300,
                >= 5 when state.FailCount % 5 == 0 => 60,
                _ => 0
            };

            if (lockSeconds > 0)
            {
                state.LockUntilUtc = now.AddSeconds(lockSeconds);
                _context.Log($"远程遥控鉴权失败次数过多（来源 {ip}，第 {state.FailCount} 次），已锁定 {lockSeconds} 秒");
                return (lockSeconds, 0);
            }

            var untilLock = 5 - (state.FailCount % 5);
            return (0, untilLock);
        }
    }

    private static async Task WriteTextAsync(NetworkStream stream, int status, string contentType, string body, CancellationToken ct) =>
        await WriteBytesAsync(stream, status, contentType, Encoding.UTF8.GetBytes(body), ct).ConfigureAwait(false);

    private static async Task WriteBytesAsync(NetworkStream stream, int status, string contentType, byte[] body, CancellationToken ct)
    {
        var statusText = status switch { 200 => "OK", 401 => "Unauthorized", 404 => "Not Found", 429 => "Too Many Requests", _ => "Error" };
        var head =
            $"HTTP/1.1 {status} {statusText}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}
