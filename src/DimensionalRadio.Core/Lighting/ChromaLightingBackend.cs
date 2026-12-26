using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DimensionalRadio.Core.Lighting;

/// <summary>
/// Razer Chroma SDK REST 本地服务（127.0.0.1:54235）灯效后端。
/// 不依赖 Synapse 自带 DLL，Synapse 没开时自动静默重试。
/// </summary>
public sealed class ChromaLightingBackend : IDisposable
{
    private const string LogTag = "Chroma 灯效";
    private const string Endpoint = "http://localhost:54235/razer/chromasdk";

    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromMilliseconds(900)
    };
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    private bool _enabled;
    private bool _active;
    private bool _disposed;
    private bool _loggedUnavailable;
    private string? _sessionUri;
    private long _lastHeartbeatAt;
    private long _nextSessionAttemptAt;
    private WebLedFrame? _latestFrame;
    private bool _dirty;

    public ChromaLightingBackend()
    {
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public string StatusText => !_enabled ? "未启用" : !string.IsNullOrEmpty(_sessionUri) ? "已连接" : "未检测到 Razer Chroma SDK";

    public void Configure(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed || _enabled == enabled) return;
            _enabled = enabled;
            if (_wake.CurrentCount == 0) try { _wake.Release(); } catch { }
            if (!enabled)
            {
                _latestFrame = null;
                _dirty = false;
            }
        }
    }

    public void SetActive(bool active)
    {
        lock (_gate)
        {
            if (_disposed || _active == active) return;
            _active = active;
            if (_wake.CurrentCount == 0) try { _wake.Release(); } catch { }
            if (!active)
            {
                _latestFrame = null;
                _dirty = false;
            }
            else
            {
                _nextSessionAttemptAt = 0;
            }
        }
    }

    public void Send(WebLedFrame frame)
    {
        lock (_gate)
        {
            if (_disposed || !_enabled || !_active) return;
            _latestFrame = frame;
            _dirty = true;
        }
    }

    private async Task LoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {

                bool shouldRun;
                lock (_gate) shouldRun = _enabled && _active && !_disposed;

                if (!shouldRun)
                {
                    if (_sessionUri is not null) await ReleaseSessionAsync();
                    await _wake.WaitAsync(token);
                    continue;
                }

                await Task.Delay(120, token);

                long nextAttemptAt;
                lock (_gate) nextAttemptAt = _nextSessionAttemptAt;
                var now = Environment.TickCount64;
                if (_sessionUri is null)
                {
                    if (now >= nextAttemptAt) await TryCreateSessionAsync(token);
                    continue;
                }

                if (now - _lastHeartbeatAt >= 4000)
                {
                    if (!await HeartbeatAsync(token))
                    {
                        await ReleaseSessionAsync(15000);
                        continue;
                    }
                }

                WebLedFrame? frame = null;
                lock (_gate)
                {
                    if (_dirty && _latestFrame is not null)
                    {
                        frame = _latestFrame;
                        _dirty = false;
                    }
                }

                if (frame is not null) await SendFrameAsync(frame, token);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出。
        }
    }

    private async Task TryCreateSessionAsync(CancellationToken token)
    {
        try
        {
            var payload = new
            {
                title = "次元电台",
                description = "次元电台网页壁纸灯效联动",
                author = new { name = "次元电台", contact = "Gorden-86" },
                device_supported = new[] { "keyboard", "mouse", "headset", "mousepad", "keypad" },
                category = "application"
            };

            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(Endpoint, content, token);
            if (!response.IsSuccessStatusCode)
            {
                ScheduleRetry();
                return;
            }

            var text = await response.Content.ReadAsStringAsync(token);
            var uri = JsonNode.Parse(text)?["uri"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(uri))
            {
                ScheduleRetry();
                return;
            }

            lock (_gate)
            {
                _sessionUri = uri.TrimEnd('/');
                _lastHeartbeatAt = Environment.TickCount64;
                _loggedUnavailable = false;
            }
            RadioLog.Info($"{LogTag}：已连接 Razer Chroma SDK");
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            ScheduleRetry();
        }
    }

    private void ScheduleRetry()
    {
        lock (_gate)
        {
            _nextSessionAttemptAt = Environment.TickCount64 + 15000;
            if (_loggedUnavailable) return;
            _loggedUnavailable = true;
            RadioLog.Info($"{LogTag}：未检测到 Razer Chroma SDK，稍后自动重试");
        }
    }

    private async Task<bool> HeartbeatAsync(CancellationToken token)
    {
        string? uri;
        lock (_gate) uri = _sessionUri;
        if (string.IsNullOrEmpty(uri)) return false;

        try
        {
            using var response = await _http.PutAsync($"{uri}/heartbeat", null, token);
            if (!response.IsSuccessStatusCode) return false;
            lock (_gate) _lastHeartbeatAt = Environment.TickCount64;
            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    private async Task SendFrameAsync(WebLedFrame frame, CancellationToken token)
    {
        string? uri;
        lock (_gate) uri = _sessionUri;
        if (string.IsNullOrEmpty(uri)) return;

        var singleZone = frame.ResolveSingleZoneColor();

        try
        {
            // 键盘按 6×22 物理网格铺画面；其余没有统一矩阵的设备用单区优化色常亮。
            var rows = new int[6][];
            for (var row = 0; row < 6; row++)
            {
                var rowColors = new int[22];
                var v = row / 5.0;
                for (var col = 0; col < 22; col++)
                {
                    var u = col / 21.0;
                    var color = frame.IsImage ? frame.SampleNormalized(u, v) : singleZone;
                    rowColors[col] = ToBgr(color);
                }
                rows[row] = rowColors;
            }

            if (!await PutJsonAsync($"{uri}/keyboard", new { effect = "CHROMA_CUSTOM", param = rows }, token)) return;

            var staticEffect = new { effect = "CHROMA_STATIC", param = new { color = ToBgr(singleZone) } };
            foreach (var device in new[] { "mouse", "mousepad", "headset", "keypad" })
            {
                if (!await PutJsonAsync($"{uri}/{device}", staticEffect, token)) return;
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            // 服务断了就释放会话，下一轮重连。
            await ReleaseSessionAsync(15000);
        }
    }

    private async Task<bool> PutJsonAsync(string url, object payload, CancellationToken token)
    {
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await _http.PutAsync(url, content, token);
        // 设备没插时 Chroma 会返回业务错误码，会话本身还是活的，不当成断线。
        return response.IsSuccessStatusCode || (int)response.StatusCode < 500;
    }

    private async Task ReleaseSessionAsync(long nextRetryDelayMs = 1000)
    {
        string? uri;
        lock (_gate)
        {
            uri = _sessionUri;
            _sessionUri = null;
            _lastHeartbeatAt = 0;
            _nextSessionAttemptAt = Environment.TickCount64 + nextRetryDelayMs;
        }
        if (string.IsNullOrEmpty(uri)) return;

        try
        {
            using var timeout = new CancellationTokenSource(800);
            using var response = await _http.DeleteAsync(uri, timeout.Token);
        }
        catch
        {
            // 会话早就超时也正常。
        }
    }

    private static int ToBgr(LedColor color) => color.R | (color.G << 8) | (color.B << 16);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            _latestFrame = null;
        }

        _cts.Cancel();
        try { _loop.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        try { ReleaseSessionAsync(0).Wait(TimeSpan.FromMilliseconds(900)); } catch { }
        _http.Dispose();
        _cts.Dispose();
    }
}