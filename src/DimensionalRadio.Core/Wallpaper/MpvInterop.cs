using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// libmpv client API 的最小封装。
///
/// 用 NativeLibrary 动态加载而不是静态 DllImport —— 内置 DLL 被替换或缺失时，动态加载能把失败变成可处理的返回值。
/// </summary>
internal sealed class MpvInterop : IDisposable
{
    private const int FormatDouble = 5;
    private const int EventNone = 0;
    private const int Success = 0;

    private readonly IntPtr _library;
    private IntPtr _handle;
    private bool _disposed;

    // 委托字段保持引用，防止 GC 回收。
    private readonly CreateDelegate _create;
    private readonly InitializeDelegate _initialize;
    private readonly SetOptionStringDelegate _setOptionString;
    private readonly SetPropertyStringDelegate _setPropertyString;
    private readonly GetPropertyDoubleDelegate _getPropertyDouble;
    private readonly GetPropertyStringDelegate _getPropertyString;
    private readonly CommandDelegate _command;
    private readonly WaitEventDelegate _waitEvent;
    private readonly TerminateDelegate _terminate;
    private readonly FreeDelegate _free;
    private readonly StreamCbAddRoDelegate? _streamCbAddRo;

    // 保持自定义流协议委托引用，防止运行期被 GC 回收。
    private StreamCbOpenDelegate? _drVidOpen;
    private StreamCbReadDelegate? _drVidRead;
    private StreamCbSeekDelegate? _drVidSeek;
    private StreamCbSizeDelegate? _drVidSize;
    private StreamCbCloseDelegate? _drVidClose;
    private bool _drVidRegistered;

    private MpvInterop(IntPtr library)
    {
        _library = library;
        _create = Bind<CreateDelegate>("mpv_create");
        _initialize = Bind<InitializeDelegate>("mpv_initialize");
        _setOptionString = Bind<SetOptionStringDelegate>("mpv_set_option_string");
        _setPropertyString = Bind<SetPropertyStringDelegate>("mpv_set_property_string");
        _getPropertyDouble = Bind<GetPropertyDoubleDelegate>("mpv_get_property");
        _getPropertyString = Bind<GetPropertyStringDelegate>("mpv_get_property");
        _command = Bind<CommandDelegate>("mpv_command");
        _waitEvent = Bind<WaitEventDelegate>("mpv_wait_event");
        _terminate = Bind<TerminateDelegate>("mpv_terminate_destroy");
        _free = Bind<FreeDelegate>("mpv_free");
        if (NativeLibrary.TryGetExport(_library, "mpv_stream_cb_add_ro", out var streamCbPtr))
            _streamCbAddRo = Marshal.GetDelegateForFunctionPointer<StreamCbAddRoDelegate>(streamCbPtr);
    }

    public static MpvInterop? TryLoad(string dllPath)
    {
        if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath)) return null;

        var library = IntPtr.Zero;
        try
        {
            library = NativeLibrary.Load(dllPath);
            return new MpvInterop(library);
        }
        catch
        {
            if (library != IntPtr.Zero) NativeLibrary.Free(library);
            return null;
        }
    }

    private T Bind<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_library, name));

    public bool Create()
    {
        _handle = _create();
        return _handle != IntPtr.Zero;
    }

    public bool Initialize() => _handle != IntPtr.Zero && _initialize(_handle) == Success;

    public bool SetOption(string name, string value) =>
        _handle != IntPtr.Zero && _setOptionString(_handle, name, value) == Success;

    public bool SetProperty(string name, string value) =>
        _handle != IntPtr.Zero && _setPropertyString(_handle, name, value) == Success;

    public bool GetPropertyDouble(string name, out double value)
    {
        value = 0;
        if (_handle == IntPtr.Zero) return false;

        var buffer = Marshal.AllocHGlobal(sizeof(double));
        try
        {
            var result = _getPropertyDouble(_handle, name, FormatDouble, buffer);
            value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(buffer));
            return result == Success;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public string? GetPropertyString(string name)
    {
        if (_handle == IntPtr.Zero) return null;
        var format = 1; // MPV_FORMAT_STRING
        var result = _getPropertyString(_handle, name, format, out var pointer);
        if (result != Success || pointer == IntPtr.Zero) return null;

        try
        {
            return Marshal.PtrToStringUTF8(pointer);
        }
        finally
        {
            _free(pointer);
        }
    }

    /// <summary>执行带参数的命令（路径含空格也安全）。参数不含 NULL 结尾，由这里补。</summary>
    public bool Command(params string[] arguments)
    {
        if (_handle == IntPtr.Zero || arguments.Length == 0) return false;

        var pointers = new IntPtr[arguments.Length + 1];
        try
        {
            for (var i = 0; i < arguments.Length; i++)
                pointers[i] = Marshal.StringToCoTaskMemUTF8(arguments[i]);

            return _command(_handle, pointers) == Success;
        }
        finally
        {
            foreach (var pointer in pointers)
            {
                if (pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pointer);
            }
        }
    }

    /// <summary>清空事件队列，避免 libmpv 内部积压。timeout=0 立即返回。</summary>
    public void DrainEvents()
    {
        if (_handle == IntPtr.Zero) return;

        while (true)
        {
            var eventPtr = _waitEvent(_handle, 0);
            if (eventPtr == IntPtr.Zero) return;
            if (Marshal.ReadInt32(eventPtr) == EventNone) return;
        }
    }

    /// <summary>向当前 libmpv 实例注册只读 drvid:// 流解密协议，视频壁纸全程不落盘。</summary>
    public bool RegisterDrVidStream()
    {
        if (_handle == IntPtr.Zero || _streamCbAddRo is null) return false;
        if (_drVidRegistered) return true;

        _drVidRead ??= DrVidReadCallback;
        _drVidSeek ??= DrVidSeekCallback;
        _drVidSize ??= DrVidSizeCallback;
        _drVidClose ??= DrVidCloseCallback;
        _drVidOpen ??= (IntPtr _, string uri, ref MpvStreamCbInfo info) =>
        {
            const string prefix = "drvid://";
            if (string.IsNullOrWhiteSpace(uri) || !uri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return -1;

            try
            {
                var path = Uri.UnescapeDataString(uri[prefix.Length..]);
                if (!DrVidPackager.IsDrVidFile(path) || !File.Exists(path)) return -1;

                var reader = new DrVidPackager.DrVidReader(path);
                var handle = GCHandle.Alloc(reader);
                info.Cookie = GCHandle.ToIntPtr(handle);
                info.ReadFn = Marshal.GetFunctionPointerForDelegate(_drVidRead);
                info.SeekFn = Marshal.GetFunctionPointerForDelegate(_drVidSeek);
                info.SizeFn = Marshal.GetFunctionPointerForDelegate(_drVidSize);
                info.CloseFn = Marshal.GetFunctionPointerForDelegate(_drVidClose);
                return Success;
            }
            catch (Exception ex)
            {
                RadioLog.Warn($"打开加密视频壁纸失败：{uri}", ex);
                return -1;
            }
        };

        var result = _streamCbAddRo(_handle, "drvid", IntPtr.Zero, _drVidOpen);
        _drVidRegistered = result == Success;
        if (!_drVidRegistered)
            RadioLog.Warn($"libmpv 注册 drvid:// 流协议失败，返回码：{result}");
        return _drVidRegistered;
    }

    private static unsafe long DrVidReadCallback(IntPtr cookie, IntPtr buf, ulong nbytes)
    {
        if (cookie == IntPtr.Zero || buf == IntPtr.Zero) return -1;
        try
        {
            var reader = (DrVidPackager.DrVidReader)GCHandle.FromIntPtr(cookie).Target!;
            var len = (int)Math.Min(nbytes, int.MaxValue);
            if (len <= 0) return 0;
            return reader.Read(new Span<byte>(buf.ToPointer(), len));
        }
        catch (Exception ex)
        {
            RadioLog.Warn("读取加密视频壁纸流失败", ex);
            return -1;
        }
    }

    private static long DrVidSeekCallback(IntPtr cookie, long offset)
    {
        if (cookie == IntPtr.Zero) return -1;
        try
        {
            var reader = (DrVidPackager.DrVidReader)GCHandle.FromIntPtr(cookie).Target!;
            return reader.Seek(offset);
        }
        catch
        {
            return -1;
        }
    }

    private static long DrVidSizeCallback(IntPtr cookie)
    {
        if (cookie == IntPtr.Zero) return -1;
        try
        {
            var reader = (DrVidPackager.DrVidReader)GCHandle.FromIntPtr(cookie).Target!;
            return reader.Length;
        }
        catch
        {
            return -1;
        }
    }

    private static void DrVidCloseCallback(IntPtr cookie)
    {
        if (cookie == IntPtr.Zero) return;
        try
        {
            var handle = GCHandle.FromIntPtr(cookie);
            if (handle.Target is DrVidPackager.DrVidReader reader)
                reader.Dispose();
            if (handle.IsAllocated)
                handle.Free();
        }
        catch
        {
        }
    }

    public void Terminate()
    {
        if (_handle != IntPtr.Zero)
        {
            _terminate(_handle);
            _handle = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        Terminate();
        if (_library != IntPtr.Zero) NativeLibrary.Free(_library);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr CreateDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InitializeDelegate(IntPtr ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetOptionStringDelegate(IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetPropertyStringDelegate(IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetPropertyDoubleDelegate(IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, IntPtr data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetPropertyStringDelegate(IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, out IntPtr data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CommandDelegate(IntPtr ctx, IntPtr[] args);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr WaitEventDelegate(IntPtr ctx, double timeout);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TerminateDelegate(IntPtr ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FreeDelegate(IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct MpvStreamCbInfo
    {
        public IntPtr Cookie;
        public IntPtr ReadFn;
        public IntPtr SeekFn;
        public IntPtr SizeFn;
        public IntPtr CloseFn;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int StreamCbOpenDelegate(IntPtr userData,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string uri, ref MpvStreamCbInfo info);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long StreamCbReadDelegate(IntPtr cookie, IntPtr buf, ulong nbytes);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long StreamCbSeekDelegate(IntPtr cookie, long offset);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long StreamCbSizeDelegate(IntPtr cookie);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void StreamCbCloseDelegate(IntPtr cookie);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int StreamCbAddRoDelegate(IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string protocol,
        IntPtr userData, StreamCbOpenDelegate openFn);
}
