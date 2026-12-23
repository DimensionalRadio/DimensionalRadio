using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DimensionalRadio.Core;

namespace DimensionalRadio.App;

/// <summary>
/// 管理员权限播放器的唤起兜底。
///
/// 普通进程跨完整性级别调 ShowWindow / SetForegroundWindow 会被 UIPI 拦下，
/// 这里按需拉起一个同程序的提权助手（只在第一次失败时弹一次 UAC），
/// 之后通过本机随机命名管道把窗口句柄交给它去前置。主程序退出，管道断开，助手跟着结束。
/// </summary>
internal static class ElevatedActivationHelper
{
    private const string HelperFlag = "--activate-helper";
    private const int SwRestore = 9;
    private const int SwShow = 5;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevation = 20;

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static NamedPipeServerStream? _pipe;
    private static StreamWriter? _writer;
    private static StreamReader? _reader;
    private static Process? _helper;
    private static string? _token;

    /// <summary>入口：启动参数带助手标记时跑提权侧管道循环，否则返回 false 继续正常启动。</summary>
    public static bool TryRunAsHelper(string[] args)
    {
        if (args.Length < 3 || !string.Equals(args[0], HelperFlag, StringComparison.Ordinal)) return false;

        var pipeName = args[1];
        var token = args[2];

        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(15000);

            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };

            while (reader.ReadLine() is { } line)
            {
                var parts = line.Split(' ', 2);
                var ok = parts.Length == 2 &&
                         string.Equals(parts[0], token, StringComparison.Ordinal) &&
                         long.TryParse(parts[1], out var raw) &&
                         BringToFront(new IntPtr(raw));
                writer.WriteLine(ok ? "OK" : "FAIL");
            }
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"[提权助手] 启动失败：{exception.Message}");
        }

        return true;
    }

    /// <summary>
    /// 目标窗口属于管理员进程时，才值得弹 UAC 拉起提权助手。
    /// 普通窗口不会走到这里，避免莫名弹权限框。
    /// </summary>
    public static async Task<bool> TryActivateAsync(IntPtr window, int processId, CancellationToken cancellationToken = default)
    {
        if (window == IntPtr.Zero || !IsProcessElevated(processId)) return false;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await Gate.WaitAsync(cancellationToken);
            try
            {
                if (!await EnsureConnectedAsync(cancellationToken)) return false;
                if (_helper is null || _writer is null || _reader is null) return false;

                AllowSetForegroundWindow((uint)_helper.Id);
                await _writer.WriteLineAsync($"{_token} {window.ToInt64()}".AsMemory(), cancellationToken);
                await _writer.FlushAsync(cancellationToken);
                var reply = await _reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                if (reply == "OK")
                {
                    RadioLog.Info($"[提权助手] 已前置管理员窗口 0x{window:X}");
                    return true;
                }
                return false;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                RadioLog.Warn($"[提权助手] 请求失败：{exception.Message}");
                ResetConnection();
            }
            finally
            {
                Gate.Release();
            }
        }

        return false;
    }

    private static async Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (_pipe?.IsConnected == true && _helper is { HasExited: false }) return true;

        ResetConnection();

        var pipeName = $"DimensionalRadio.Activate.{Guid.NewGuid():N}";
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath) || !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            exePath = Path.Combine(AppContext.BaseDirectory, "DimensionalRadio.exe");

        var startInfo = new ProcessStartInfo(exePath)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            Arguments = $"{HelperFlag} \"{pipeName}\" \"{_token}\""
        };

        try
        {
            _helper = await Task.Run(() => Process.Start(startInfo), cancellationToken);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            RadioLog.Info("[提权助手] 用户取消了管理员授权");
            ResetConnection();
            return false;
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"[提权助手] 启动失败：{exception.Message}");
            ResetConnection();
            return false;
        }

        if (_helper is null)
        {
            ResetConnection();
            return false;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await _pipe.WaitForConnectionAsync(timeout.Token);
            _writer = new StreamWriter(_pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
            _reader = new StreamReader(_pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            RadioLog.Info($"[提权助手] 已连接（pid={_helper.Id}）");
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            RadioLog.Warn($"[提权助手] 等待连接失败：{exception.Message}");
            ResetConnection();
            return false;
        }
    }

    private static void ResetConnection()
    {
        try { _writer?.Dispose(); } catch { }
        try { _reader?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        _writer = null;
        _reader = null;
        _pipe = null;
        _helper = null;
        _token = null;
    }

    private static bool IsProcessElevated(int processId)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process == IntPtr.Zero) return false;

        var token = IntPtr.Zero;
        var buffer = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(process, TokenQuery, out token)) return false;

            var size = 4;
            buffer = Marshal.AllocHGlobal(size);
            if (!GetTokenInformation(token, TokenElevation, buffer, size, out var length)) return false;
            return Marshal.ReadInt32(buffer) != 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            if (token != IntPtr.Zero) CloseHandle(token);
            CloseHandle(process);
        }
    }

    private static bool BringToFront(IntPtr window)
    {
        if (window == IntPtr.Zero || !IsWindow(window)) return false;

        var wasHidden = !IsWindowVisible(window);
        if (IsIconic(window)) ShowWindow(window, SwRestore);
        else if (wasHidden) ShowWindow(window, SwShow);

        SetForegroundWindow(window);
        BringWindowToTop(window);
        if (GetForegroundWindow() == window) return true;

        var foreground = GetForegroundWindow();
        var targetThread = GetWindowThreadProcessId(window, out _);
        var foregroundThread = GetWindowThreadProcessId(foreground, out _);
        if (targetThread != 0 && foregroundThread != 0 && targetThread != foregroundThread)
        {
            AttachThreadInput(foregroundThread, targetThread, true);
            BringWindowToTop(window);
            SetForegroundWindow(window);
            AttachThreadInput(foregroundThread, targetThread, false);
        }

        if (GetForegroundWindow() != window) SwitchToThisWindow(window, true);
        return GetForegroundWindow() == window;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass,
        IntPtr information, int informationLength, out int returnLength);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool doAttach);

    [DllImport("user32.dll")]
    private static extern void SwitchToThisWindow(IntPtr window, bool altTab);
}