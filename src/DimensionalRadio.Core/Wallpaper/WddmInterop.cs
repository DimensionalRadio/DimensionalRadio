using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// WDDM 适配器类型标记（D3DKMT_ADAPTERTYPE）。只保留和显卡分工、联卡判断相关的位。
/// </summary>
[Flags]
public enum GpuAdapterType : uint
{
    None = 0,
    RenderSupported = 1u << 0,
    DisplaySupported = 1u << 1,
    SoftwareDevice = 1u << 2,
    PostDevice = 1u << 3,
    HybridDiscrete = 1u << 4,
    HybridIntegrated = 1u << 5,
    IndirectDisplayDevice = 1u << 6,
    Paravirtualized = 1u << 7
}

internal readonly record struct WddmAdapterInfo(GpuAdapterType Type, uint PhysicalAdapterCount);

/// <summary>
/// WDDM 的只读查询封装：适配器类型、物理节点数，以及显示器实际由哪张卡扫描输出。
/// 这些信息 DXGI 不完整暴露，尤其是 SLI / CrossFire 的 LDA 物理节点数和混合显卡标记。
/// </summary>
internal static class WddmInterop
{
    private const int KmtQueryAdapterType = 15;
    private const int KmtQueryPhysicalAdapterCount = 30;

    /// <summary>查询一个 DXGI LUID 对应的 WDDM 适配器标记。失败时返回默认值，不影响调用方继续判断。</summary>
    public static WddmAdapterInfo QueryAdapter(long luid)
    {
        var open = new D3DkmtOpenAdapterFromLuid { AdapterLuid = Luid.FromLong(luid) };
        try
        {
            if (D3DKMTOpenAdapterFromLuid(ref open) != 0 || open.hAdapter == 0)
                return default;

            var type = TryQuery(open.hAdapter, KmtQueryAdapterType, out uint typeValue)
                ? (GpuAdapterType)typeValue
                : GpuAdapterType.None;
            var count = TryQuery(open.hAdapter, KmtQueryPhysicalAdapterCount, out uint countValue)
                ? countValue
                : 0;

            return new WddmAdapterInfo(type, count);
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"查询显卡 LUID 0x{luid:X} 的 WDDM 类型失败", exception);
            return default;
        }
        finally
        {
            if (open.hAdapter != 0)
            {
                var close = new D3DkmtCloseAdapter { hAdapter = open.hAdapter };
                D3DKMTCloseAdapter(ref close);
            }
        }
    }

    /// <summary>
    /// 问 WDDM 这块显示器到底由哪张卡扫描输出。
    /// DXGI 的 EnumOutputs 在 Optimus 机器上偶尔会把屏幕算到独显头上，这里返回的是显示通路的真实 LUID。
    /// </summary>
    public static long? QueryDisplayAdapterLuid(string? gdiDeviceName)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName))
            return null;

        var data = new D3DkmtOpenAdapterFromGdiDisplayName { DeviceName = gdiDeviceName };
        try
        {
            if (D3DKMTOpenAdapterFromGdiDisplayName(ref data) != 0 || data.hAdapter == 0)
                return null;

            return data.AdapterLuid.ToLong();
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"查询显示器 {gdiDeviceName} 的输出显卡失败", exception);
            return null;
        }
        finally
        {
            if (data.hAdapter != 0)
            {
                var close = new D3DkmtCloseAdapter { hAdapter = data.hAdapter };
                D3DKMTCloseAdapter(ref close);
            }
        }
    }

    private static bool TryQuery<T>(uint hAdapter, int type, out T value) where T : struct
    {
        var size = Marshal.SizeOf<T>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            var query = new D3DkmtQueryAdapterInfo
            {
                hAdapter = hAdapter,
                Type = type,
                pPrivateDriverData = buffer,
                PrivateDriverDataSize = (uint)size
            };

            if (D3DKMTQueryAdapterInfo(ref query) != 0)
            {
                value = default;
                return false;
            }

            value = Marshal.PtrToStructure<T>(buffer);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DkmtOpenAdapterFromLuid
    {
        public Luid AdapterLuid;
        public uint hAdapter;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct D3DkmtOpenAdapterFromGdiDisplayName
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public uint hAdapter;
        public Luid AdapterLuid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DkmtCloseAdapter
    {
        public uint hAdapter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DkmtQueryAdapterInfo
    {
        public uint hAdapter;
        public int Type;
        public IntPtr pPrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTOpenAdapterFromLuid(ref D3DkmtOpenAdapterFromLuid data);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern int D3DKMTOpenAdapterFromGdiDisplayName(ref D3DkmtOpenAdapterFromGdiDisplayName data);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTQueryAdapterInfo(ref D3DkmtQueryAdapterInfo data);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTCloseAdapter(ref D3DkmtCloseAdapter data);
}

/// <summary>LUID 在原生结构里是 4 字节对齐的，不能直接用 long，否则字段会错位。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Luid
{
    public uint LowPart;
    public int HighPart;

    public static Luid FromLong(long value) => new()
    {
        LowPart = (uint)value,
        HighPart = (int)(value >> 32)
    };

    public readonly long ToLong() => ((long)HighPart << 32) | LowPart;
}
