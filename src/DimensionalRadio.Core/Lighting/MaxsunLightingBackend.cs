using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace DimensionalRadio.Core.Lighting;

/// <summary>
/// 铭瑄 MaxsunSync2 灯效后端：连接本机 MaxsunSyncService 的 127.0.0.1:5150 文本接口，
/// 按 HAL 实例 GUID 枚举主板和内存设备，逐帧发 Static 灯效再 resync。
/// 协议和注册表枚举方式参考 maomaowy/MaxsunLight（MIT）。
/// </summary>
public sealed class MaxsunLightingBackend : IDisposable
{
    private const string LogTag = "Maxsun 灯效";
    private const int ServicePort = 5150;

    private static readonly string[] HalInstancePaths =
    [
        @"CLSID\{109DC3E4-B9FF-4AF3-9008-AB13705D4E5F}\Instance\{E9BBD754-6CF4-492E-BA89-782177A2771B}\Instance",
        @"CLSID\{9C9E903E-BBC7-4A0E-8326-ED6AC85B9FCC}\Instance\{E9BBD754-6CF4-492E-BA89-782177A2771B}\Instance"
    ];

    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    private bool _enabled;
    private bool _active;
    private bool _disposed;
    private bool _loggedUnavailable;
    private long _nextConnectAttemptAt;
    private WebLedFrame? _latestFrame;
    private bool _dirty;
    private List<MaxsunDevice>? _devices;

    public MaxsunLightingBackend()
    {
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public string StatusText => !_enabled ? "未启用" : _devices is { Count: > 0 } ? $"已连接（{_devices.Count} 台设备）" : "未检测到铭瑄灯控服务";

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
            else
            {
                _nextConnectAttemptAt = 0;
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
                _nextConnectAttemptAt = 0;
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
                long nextAttempt;
                lock (_gate)
                {
                    shouldRun = _enabled && _active && !_disposed;
                    nextAttempt = _nextConnectAttemptAt;
                }

                if (!shouldRun)
                {
                    _devices = null;
                    await _wake.WaitAsync(token);
                    continue;
                }

                await Task.Delay(150, token);

                if (_devices is null)
                {
                    if (Environment.TickCount64 >= nextAttempt) await ConnectAsync(token);
                    continue;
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

                if (frame is null) continue;

                var error = await ApplyFrameAsync(_devices, frame, token);
                if (error is not null)
                {
                    _devices = null;
                    ScheduleRetry(error);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出。
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"{LogTag}：后台线程异常", exception);
        }
    }

    private async Task ConnectAsync(CancellationToken token)
    {
        try
        {
            var status = await SendCommandAsync("status", 1000, token);
            if (!string.Equals(status, "ready", StringComparison.OrdinalIgnoreCase))
            {
                ScheduleRetry();
                return;
            }

            var guids = ReadHalGuids();
            if (guids.Count == 0)
            {
                ScheduleRetry();
                return;
            }

            var devices = new List<MaxsunDevice>();
            foreach (var guid in guids)
            {
                for (var index = 0; index < 16; index++)
                {
                    var response = await SendCommandAsync($"capab /guids {guid} /d {index}", 2000, token);
                    if (string.IsNullOrWhiteSpace(response) || IsError(response)) break;
                    if (!TryParseDevice(response, guid, index, out var device)) break;
                    devices.Add(device);
                }
            }

            if (devices.Count == 0)
            {
                ScheduleRetry();
                return;
            }

            _devices = devices;
            lock (_gate)
            {
                _loggedUnavailable = false;
                _nextConnectAttemptAt = 0;
            }
            RadioLog.Info($"{LogTag}：已连接 MaxsunSync2 服务，{devices.Count} 台设备（{string.Join("、", devices.Select(device => device.Name))}）");
        }
        catch (Exception exception) when (exception is SocketException or IOException or TimeoutException or OperationCanceledException)
        {
            ScheduleRetry();
        }
        catch (Exception exception)
        {
            ScheduleRetry(exception);
        }
    }

    private async Task<Exception?> ApplyFrameAsync(List<MaxsunDevice> devices, WebLedFrame frame, CancellationToken token)
    {
        var applied = 0;
        var lastResponse = string.Empty;

        try
        {
            foreach (var device in devices)
            {
                var response = await SendCommandAsync(BuildLightCommand(device, frame), 2500, token);
                if (IsError(response) || string.IsNullOrWhiteSpace(response))
                {
                    lastResponse = response;
                    continue;
                }
                applied++;
            }

            if (applied == 0)
                return new InvalidOperationException(string.IsNullOrWhiteSpace(lastResponse) ? "MaxsunSyncService 没有返回灯效结果" : lastResponse);

            await SendCommandAsync("resync", 1500, token);
            return null;
        }
        catch (Exception exception) when (exception is SocketException or IOException or TimeoutException or OperationCanceledException)
        {
            return exception;
        }
    }

    private static string BuildLightCommand(MaxsunDevice device, WebLedFrame frame)
    {
        var count = Math.Max(1, device.LedCount);
        var average = frame.AverageColor();
        var colors = new StringBuilder(count * 9);
        for (var i = 0; i < count; i++)
        {
            if (i > 0) colors.Append(',');
            var color = frame.IsImage
                ? (count > 1 ? frame.SampleNormalized(i / (double)(count - 1), 0.5) : frame.ResolveSingleZoneColor())
                : frame.Solid ?? LedColor.Black;
            // 服务端颜色格式是 AABBGGRR。
            colors.Append("FF")
                .Append(color.B.ToString("X2"))
                .Append(color.G.ToString("X2"))
                .Append(color.R.ToString("X2"));
        }
        return $"light /guids {device.Guid} /d {device.Index} /m Static /colors {colors} /brightness 100";
    }

    private static async Task<string> SendCommandAsync(string command, int timeoutMs, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(timeoutMs);
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, ServicePort, timeout.Token);
            using var stream = client.GetStream();
            var payload = Encoding.UTF8.GetBytes(command + "\n");
            await stream.WriteAsync(payload, timeout.Token);

            var buffer = new byte[8192];
            using var received = new MemoryStream();
            while (true)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer, timeout.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    break;
                }

                if (read <= 0) break;
                received.Write(buffer, 0, read);
                if (received.Length > 512 * 1024) break;
            }
            return Encoding.UTF8.GetString(received.ToArray()).Trim();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"MaxsunSyncService 命令超时：{command.Split(' ')[0]}");
        }
    }

    private static bool TryParseDevice(string xml, string guid, int index, out MaxsunDevice device)
    {
        device = null!;
        try
        {
            var root = XDocument.Parse(xml);
            var node = root.Descendants("device").FirstOrDefault();
            if (node is null) return false;

            var name = node.Element("name")?.Value?.Trim();
            var ledCount = 0;
            _ = int.TryParse(node.Element("layout")?.Element("led_count")?.Value, out ledCount);
            device = new MaxsunDevice(guid, index, string.IsNullOrWhiteSpace(name) ? "Maxsun 设备" : name, Math.Max(0, ledCount));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static List<string> ReadHalGuids()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var path in HalInstancePaths)
        {
            Collect(Registry.ClassesRoot, path, seen, result);
            Collect(Registry.LocalMachine, @"SOFTWARE\Classes\WOW6432Node\" + path, seen, result);
        }
        return result;
    }

    private static void Collect(RegistryKey root, string path, HashSet<string> seen, List<string> result)
    {
        try
        {
            using var key = root.OpenSubKey(path);
            if (key is null) return;
            foreach (var name in key.GetSubKeyNames())
            {
                var guid = name.Trim('{', '}').ToUpperInvariant();
                if (!string.IsNullOrWhiteSpace(guid) && seen.Add(guid)) result.Add(guid);
            }
        }
        catch
        {
            // 注册表键不存在或没权限读取就跳过。
        }
    }

    private static bool IsError(string response) =>
        response.StartsWith("Error", StringComparison.OrdinalIgnoreCase);

    private void ScheduleRetry(Exception? exception = null)
    {
        lock (_gate)
        {
            _nextConnectAttemptAt = Environment.TickCount64 + 15000;
            if (_loggedUnavailable) return;
            _loggedUnavailable = true;
        }

        if (exception is null)
            RadioLog.Info($"{LogTag}：未检测到 MaxsunSync2 服务或铭瑄灯控设备，稍后自动重试");
        else
            RadioLog.Warn($"{LogTag}：连接 MaxsunSync2 服务失败，稍后自动重试", exception);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            _active = false;
            _latestFrame = null;
            _dirty = false;
        }

        _cts.Cancel();
        try { _loop.Wait(TimeSpan.FromMilliseconds(800)); } catch { }
        _cts.Dispose();
    }

    private sealed record MaxsunDevice(string Guid, int Index, string Name, int LedCount);
}