using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Wallpaper;

public static class GpuVendors
{
    public const uint Nvidia = 0x10DE;
    public const uint Amd = 0x1002;
    public const uint Intel = 0x8086;
}

/// <summary>DXGI 里的一块显卡。LUID 是这块卡在本机上的唯一标识，DXGI、WDDM 和系统设置共用同一套。</summary>
public sealed record GpuAdapterInfo(
    string Name,
    uint VendorId,
    uint DeviceId,
    uint SubSysId,
    long Luid,
    IReadOnlyList<GpuOutputInfo> Outputs,
    GpuAdapterType Type = GpuAdapterType.None,
    uint PhysicalAdapterCount = 0)
{
    public bool HasOutputs => Outputs.Count > 0;

    public bool IsNvidia => VendorId == GpuVendors.Nvidia;

    public bool IsAmd => VendorId == GpuVendors.Amd;

    public bool IsHybridDiscrete => (Type & GpuAdapterType.HybridDiscrete) != 0;

    public bool IsHybridIntegrated => (Type & GpuAdapterType.HybridIntegrated) != 0;

    /// <summary>
    /// 是否是可以参与渲染/显示分工的实体显卡。WDDM 查询失败时 Type 为 None，按实体卡处理，
    /// 避免因为一次查询失败把正常显卡从判断里丢掉。
    /// </summary>
    public bool IsPhysicalGpu => Type == GpuAdapterType.None ||
        (Type & (GpuAdapterType.SoftwareDevice | GpuAdapterType.IndirectDisplayDevice)) == 0;

    /// <summary>WDDM LDA 联卡（SLI / CrossFire）时，一个逻辑适配器会包含多个物理节点。</summary>
    public bool IsLinkedMultiGpu => PhysicalAdapterCount > 1;

    /// <summary>
    /// 同一块物理显卡的标识。Windows 10/11 在部分多显卡机器上会把同一块卡枚举两次，
    /// 两次只有 LUID 不同（输出卡一次、渲染卡一次），靠 PCI 身份把它们认回同一块。
    /// </summary>
    public string PhysicalKey => $"{VendorId:X4}:{DeviceId:X4}:{SubSysId:X8}";

    public bool SamePhysicalGpu(GpuAdapterInfo other) => PhysicalKey == other.PhysicalKey;
}

/// <summary>DXGI 枚举到的一个桌面输出（这张卡扫描输出的一块屏），坐标是桌面虚拟坐标。</summary>
public sealed record GpuOutputInfo(int Left, int Top, int Right, int Bottom)
{
    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}

/// <summary>
/// DXGI / D3D11 的最小 COM 封装：枚举显卡和输出、查询当前进程实际使用的默认显卡。
/// 只用 vtable 调 COM，不引入 Vortice 这类整套绑定，和项目里其他 DXGI 代码保持同一种写法。
/// </summary>
internal static class DxgiInterop
{
    private const uint DxgiAdapterFlagSoftware = 2;
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const int D3DDriverTypeHardware = 1;
    private const int D3D11SdkVersion = 7;

    /// <summary>枚举所有硬件显卡（跳过 WARP 之类的软件适配器）及其接着的输出。</summary>
    public static IReadOnlyList<GpuAdapterInfo> EnumerateAdapters()
    {
        var adapters = new List<GpuAdapterInfo>();
        IntPtr factory = IntPtr.Zero;
        try
        {
            var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
            if (CreateDXGIFactory1(ref iid, out factory) < 0 || factory == IntPtr.Zero)
                return adapters;

            var enumAdapters1 = GetVTableDelegate<EnumAdapters1Delegate>(factory, 12);
            for (uint index = 0; ; index++)
            {
                var hr = enumAdapters1(factory, index, out var adapter);
                if (hr == DxgiErrorNotFound || hr < 0 || adapter == IntPtr.Zero)
                    break;

                try
                {
                    var getDesc1 = GetVTableDelegate<GetDesc1Delegate>(adapter, 10);
                    if (getDesc1(adapter, out var desc) < 0)
                        continue;

                    if ((desc.Flags & DxgiAdapterFlagSoftware) != 0)
                        continue;

                    var name = desc.Description?.Trim() ?? string.Empty;
                    if (name.Length == 0)
                        continue;

                    var wddm = WddmInterop.QueryAdapter(desc.AdapterLuid);
                    adapters.Add(new GpuAdapterInfo(
                        name,
                        desc.VendorId,
                        desc.DeviceId,
                        desc.SubSysId,
                        desc.AdapterLuid,
                        EnumerateOutputs(adapter),
                        wddm.Type,
                        wddm.PhysicalAdapterCount));
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }
        }
        catch (Exception exception)
        {
            RadioLog.Warn("DXGI 显卡枚举失败", exception);
        }
        finally
        {
            if (factory != IntPtr.Zero) Marshal.Release(factory);
        }

        return adapters;
    }

    /// <summary>
    /// 建一次默认适配器的 D3D11 设备再问它是哪张卡。
    /// 不传 adapter 时驱动按 Windows 图形设置里的进程偏好选卡，所以查到的就是壁纸和演出实际会用的那张。
    /// </summary>
    public static long? QueryDefaultAdapterLuid()
    {
        IntPtr device = IntPtr.Zero;
        IntPtr context = IntPtr.Zero;
        try
        {
            var hr = D3D11CreateDevice(IntPtr.Zero, D3DDriverTypeHardware, IntPtr.Zero, 0,
                IntPtr.Zero, 0, D3D11SdkVersion, out device, out _, out context);
            if (hr < 0 || device == IntPtr.Zero)
                return null;

            var dxgiIid = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C"); // IDXGIDevice
            if (Marshal.QueryInterface(device, in dxgiIid, out var dxgiDevice) != 0 || dxgiDevice == IntPtr.Zero)
                return null;

            try
            {
                var getAdapter = GetVTableDelegate<GetAdapterDelegate>(dxgiDevice, 7);
                if (getAdapter(dxgiDevice, out var adapter) < 0 || adapter == IntPtr.Zero)
                    return null;

                try
                {
                    var getDesc1 = GetVTableDelegate<GetDesc1Delegate>(adapter, 10);
                    return getDesc1(adapter, out var desc) >= 0 ? desc.AdapterLuid : null;
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }
            finally
            {
                Marshal.Release(dxgiDevice);
            }
        }
        catch (Exception exception)
        {
            RadioLog.Warn("查询进程默认显卡失败", exception);
            return null;
        }
        finally
        {
            if (context != IntPtr.Zero) Marshal.Release(context);
            if (device != IntPtr.Zero) Marshal.Release(device);
        }
    }

    private static IReadOnlyList<GpuOutputInfo> EnumerateOutputs(IntPtr adapter)
    {
        var outputs = new List<GpuOutputInfo>();
        var enumOutputs = GetVTableDelegate<EnumOutputsDelegate>(adapter, 7);

        for (uint index = 0; ; index++)
        {
            var hr = enumOutputs(adapter, index, out var output);
            if (hr == DxgiErrorNotFound || hr < 0 || output == IntPtr.Zero)
                break;

            try
            {
                var getDesc = GetVTableDelegate<GetOutputDescDelegate>(output, 7);
                if (getDesc(output, out var desc) >= 0 && desc.AttachedToDesktop != 0)
                    outputs.Add(new GpuOutputInfo(desc.Left, desc.Top, desc.Right, desc.Bottom));
            }
            finally
            {
                Marshal.Release(output);
            }
        }

        return outputs;
    }

    private static T GetVTableDelegate<T>(IntPtr comObject, int slot) where T : Delegate
    {
        var vtable = Marshal.ReadIntPtr(comObject);
        var fnPtr = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr factory, uint index, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumOutputsDelegate(IntPtr adapter, uint index, out IntPtr output);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr adapter, out DxgiAdapterDesc1 desc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetOutputDescDelegate(IntPtr output, out DxgiOutputDesc desc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAdapterDelegate(IntPtr dxgiDevice, out IntPtr adapter);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiOutputDesc
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software,
        int flags, IntPtr featureLevels, int featureLevelCount, int sdkVersion,
        out IntPtr device, out int featureLevel, out IntPtr context);
}
