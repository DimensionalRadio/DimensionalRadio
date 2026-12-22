using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>当前活动的显示路径。SourceLuid 是桌面合成器使用的显卡，IsInternalPanel 表示这块屏是笔记本内屏。</summary>
internal sealed record DisplayPathInfo(long SourceLuid, bool IsInternalPanel);

/// <summary>
/// CCD / SetupAPI 的最小封装：
/// 用 QueryDisplayConfig 读取当前显示器由哪张卡输出、是不是内屏；
/// 用 SetupDiGetClassDevs 检查系统是否暴露标准 ADS 显示 MUX 设备。
/// </summary>
internal static class DisplayConfigInterop
{
    private const uint QdcOnlyActivePaths = 2;
    private const uint OutputTechnologyLvds = 6;
    private const uint OutputTechnologyDisplayPortEmbedded = 11;
    private const uint OutputTechnologyUdiEmbedded = 13;
    private const uint OutputTechnologyInternal = 0x80000000;
    private const uint DigcfPresent = 0x2;
    private const uint DigcfDeviceInterface = 0x10;
    private static readonly Guid DisplayMuxInterface = new("93c33929-3180-46d3-8aab-008c84ad1e6e");

    /// <summary>按 GDI 设备名（\\.\DISPLAYn）找当前活动的 CCD 路径。失败时返回 null，由调用方退回 WDDM 查询。</summary>
    public static DisplayPathInfo? TryGetActivePath(string? gdiDeviceName)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName))
            return null;

        try
        {
            var status = GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount);
            if (status != 0 || pathCount == 0)
                return null;

            var paths = new DisplayConfigPathInfo[pathCount];
            var modes = new DisplayConfigModeInfo[modeCount];
            status = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (status != 0)
                return null;

            for (var index = 0; index < pathCount; index++)
            {
                ref var path = ref paths[index];

                var source = new DisplayConfigSourceDeviceName
                {
                    Header = new DisplayConfigDeviceInfoHeader
                    {
                        Type = 1, // DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME
                        Size = (uint)Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
                        AdapterId = path.Source.AdapterId,
                        Id = path.Source.Id
                    }
                };

                if (DisplayConfigGetSourceDeviceName(ref source) != 0 ||
                    !string.Equals(source.ViewGdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return new DisplayPathInfo(
                    path.Source.AdapterId.ToLong(),
                    IsInternalTechnology(path.Target.OutputTechnology));
            }

            return null;
        }
        catch (Exception exception)
        {
            RadioLog.Warn("读取 Windows 显示拓扑失败", exception);
            return null;
        }
    }

    /// <summary>查询指定显示器（\\.\DISPLAYn）是否启用了 Windows 高级色彩（HDR 或 Win11 ACM 自动色彩管理）。</summary>
    public static bool IsAdvancedColorEnabled(string? gdiDeviceName)
    {
        try
        {
            var status = GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount);
            if (status != 0 || pathCount == 0)
                return false;

            var paths = new DisplayConfigPathInfo[pathCount];
            var modes = new DisplayConfigModeInfo[modeCount];
            status = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (status != 0)
                return false;

            for (var index = 0; index < pathCount; index++)
            {
                ref var path = ref paths[index];

                if (!string.IsNullOrWhiteSpace(gdiDeviceName))
                {
                    var source = new DisplayConfigSourceDeviceName
                    {
                        Header = new DisplayConfigDeviceInfoHeader
                        {
                            Type = 1, // DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME
                            Size = (uint)Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
                            AdapterId = path.Source.AdapterId,
                            Id = path.Source.Id
                        }
                    };

                    if (DisplayConfigGetSourceDeviceName(ref source) != 0 ||
                        !string.Equals(source.ViewGdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                var info = new DisplayConfigGetAdvancedColorInfo
                {
                    Header = new DisplayConfigDeviceInfoHeader
                    {
                        Type = 9, // DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO
                        Size = (uint)Marshal.SizeOf<DisplayConfigGetAdvancedColorInfo>(),
                        AdapterId = path.Target.AdapterId,
                        Id = path.Target.Id
                    }
                };

                if (DisplayConfigGetAdvancedColor(ref info) != 0)
                    return false;

                // bit 1 = advancedColorEnabled（覆盖 HDR 与 Windows 11 自动色彩管理 ACM）
                return (info.Value & 0x2u) != 0;
            }

            return false;
        }
        catch (Exception exception)
        {
            RadioLog.Warn("查询 Windows 高级色彩（HDR / ACM）状态失败", exception);
            return false;
        }
    }

    /// <summary>系统是否暴露标准 ADS / Display MUX 设备（Win11 24H2+ 或厂商驱动注册的 MUX 接口）。</summary>
    public static bool HasDisplayMuxDevice()
    {
        var interfaceClass = DisplayMuxInterface;
        var set = SetupDiGetClassDevs(ref interfaceClass, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == IntPtr.Zero || set == new IntPtr(-1))
            return false;

        try
        {
            var data = new SpDeviceInterfaceData { cbSize = (uint)Marshal.SizeOf<SpDeviceInterfaceData>() };
            return SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref interfaceClass, 0, ref data);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("枚举显示 MUX 设备失败", exception);
            return false;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static bool IsInternalTechnology(uint technology) =>
        technology is OutputTechnologyLvds
            or OutputTechnologyDisplayPortEmbedded
            or OutputTechnologyUdiEmbedded
            or OutputTechnologyInternal;

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigDeviceInfoHeader
    {
        public uint Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigSourceDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ViewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigRational
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public DisplayConfigRational RefreshRate;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathInfo
    {
        public DisplayConfigPathSourceInfo Source;
        public DisplayConfigPathTargetInfo Target;
        public uint Flags;
    }

    /// <summary>
    /// 只用来给 QueryDisplayConfig 提供输出缓冲区，union 部分不读取。
    /// 原生结构在 64 位下是 64 字节；这里按真实大小声明，API 写入的数组步长才和缓冲区一致。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct DisplayConfigModeInfo
    {
        public uint InfoType;
        public uint Id;
        public Luid AdapterId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigGetAdvancedColorInfo
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint Value;
        public int ColorEncoding;
        public uint BitsPerColorChannel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint pathCount,
        [Out] DisplayConfigPathInfo[] paths, ref uint modeCount,
        [Out] DisplayConfigModeInfo[] modes, IntPtr currentTopologyId);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int DisplayConfigGetSourceDeviceName(ref DisplayConfigSourceDeviceName deviceName);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int DisplayConfigGetAdvancedColor(ref DisplayConfigGetAdvancedColorInfo colorInfo);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator,
        IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData,
        ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
}
