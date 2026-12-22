using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace DimensionalRadio.Core.Lighting;

internal readonly record struct HidInterfaceInfo(
    string Path,
    string Name,
    ushort VendorId,
    ushort ProductId,
    ushort UsagePage,
    ushort Usage,
    int InterfaceNumber,
    int Collection,
    int InputReportLength,
    int OutputReportLength,
    int FeatureReportLength);

/// <summary>
/// 国产主板灯控共用的 HID 枚举和读写封装。
/// 只保留直接开设备、读写报告需要的最小接口，不依赖 hidapi 或 libusb。
/// </summary>
internal static class HidDeviceApi
{
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint ShareReadWrite = 0x00000001 | 0x00000002;
    public const uint OpenExisting = 3;
    public const uint FileFlagOverlapped = 0x40000000;

    private const uint DigcfPresent = 0x02;
    private const uint DigcfDeviceInterface = 0x10;
    private const int ErrorIoPending = 997;
    private const uint WaitObject0 = 0;

    public static List<HidInterfaceInfo> Enumerate()
    {
        var results = new List<HidInterfaceInfo>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        HidD_GetHidGuid(out var hidGuid);
        var set = SetupDiGetClassDevsW(ref hidGuid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return results;

        try
        {
            for (uint index = 0; ; index++)
            {
                var data = new SpDeviceInterfaceData { cbSize = (uint)Marshal.SizeOf<SpDeviceInterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, index, ref data)) break;

                SetupDiGetDeviceInterfaceDetailW(set, ref data, IntPtr.Zero, 0, out var needed, IntPtr.Zero);
                if (needed == 0) continue;

                var buffer = Marshal.AllocHGlobal((int)needed);
                try
                {
                    Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref data, buffer, needed, out _, IntPtr.Zero)) continue;
                    var path = Marshal.PtrToStringUni(IntPtr.Add(buffer, 4));
                    if (string.IsNullOrEmpty(path) || !seenPaths.Add(path)) continue;

                    var handle = CreateFileW(path, 0, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                    if (handle == new IntPtr(-1) || handle == IntPtr.Zero) continue;
                    try
                    {
                        if (HidD_GetPreparsedData(handle, out var preparsed) == 0) continue;
                        try
                        {
                            var caps = new HidpCaps();
                            if (!IsHidpOk(HidP_GetCaps(preparsed, ref caps))) continue;

                            var attributes = new HidAttributes { Size = (uint)Marshal.SizeOf<HidAttributes>() };
                            if (HidD_GetAttributes(handle, ref attributes) == 0) continue;

                            var nameBuffer = new byte[512];
                            var name = HidD_GetProductString(handle, nameBuffer, (uint)nameBuffer.Length) != 0
                                ? DecodeProductName(nameBuffer)
                                : string.Empty;
                            results.Add(new HidInterfaceInfo(
                                path,
                                string.IsNullOrWhiteSpace(name) ? "HID 设备" : name,
                                attributes.VendorID,
                                attributes.ProductID,
                                caps.UsagePage,
                                caps.Usage,
                                ParseInterfaceNumber(path),
                                ParseCollectionNumber(path),
                                caps.InputReportByteLength,
                                caps.OutputReportByteLength,
                                caps.FeatureReportByteLength));
                        }
                        finally
                        {
                            HidD_FreePreparsedData(preparsed);
                        }
                    }
                    finally
                    {
                        CloseHandle(handle);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }

        return results;
    }

    public static IntPtr Open(string path, bool overlapped)
    {
        var handle = CreateFileW(
            path,
            GenericRead | GenericWrite,
            ShareReadWrite,
            IntPtr.Zero,
            OpenExisting,
            overlapped ? FileFlagOverlapped : 0,
            IntPtr.Zero);
        if (handle == new IntPtr(-1) || handle == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法打开 HID 设备");
        return handle;
    }

    public static void Write(IntPtr handle, byte[] buffer, int length)
    {
        if (!WriteFile(handle, buffer, (uint)length, out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "写入 HID 报告失败");
    }

    public static void SetFeature(IntPtr handle, byte[] buffer, int length)
    {
        if (HidD_SetFeature(handle, buffer, (uint)length) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "写入 HID 特性报告失败");
    }

    public static bool GetFeature(IntPtr handle, byte[] buffer, int length) =>
        HidD_GetFeature(handle, buffer, (uint)length) != 0;

    public static void WriteOverlapped(IntPtr handle, byte[] buffer, int length, int timeoutMs)
    {
        WithEvent(eventHandle =>
        {
            var bufferPin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            var overlappedPtr = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
            try
            {
                var overlapped = new NativeOverlapped { EventHandle = eventHandle };
                Marshal.StructureToPtr(overlapped, overlappedPtr, false);

                if (WriteFile(handle, bufferPin.AddrOfPinnedObject(), (uint)length, out _, overlappedPtr)) return;
                var error = Marshal.GetLastWin32Error();
                if (error != ErrorIoPending) throw new Win32Exception(error, "写入 HID 报告失败");
                if (WaitForSingleObject(eventHandle, (uint)Math.Max(0, timeoutMs)) != WaitObject0)
                {
                    CancelIoEx(handle, overlappedPtr);
                    // Windows 要求取消后必须等到内核完成收尾，否则释放 OVERLAPPED/缓冲会破坏堆或栈。
                    GetOverlappedResult(handle, overlappedPtr, out _, true);
                    throw new TimeoutException("写入 HID 报告超时");
                }
                if (!GetOverlappedResult(handle, overlappedPtr, out _, false))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "写入 HID 报告失败");
            }
            finally
            {
                Marshal.FreeHGlobal(overlappedPtr);
                bufferPin.Free();
            }
        });
    }

    public static int ReadOverlapped(IntPtr handle, byte[] buffer, int length, int timeoutMs)
    {
        var bytesRead = 0;
        WithEvent(eventHandle =>
        {
            var bufferPin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            var overlappedPtr = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
            try
            {
                var overlapped = new NativeOverlapped { EventHandle = eventHandle };
                Marshal.StructureToPtr(overlapped, overlappedPtr, false);

                if (ReadFile(handle, bufferPin.AddrOfPinnedObject(), (uint)length, out bytesRead, overlappedPtr)) return;
                var error = Marshal.GetLastWin32Error();
                if (error != ErrorIoPending) throw new Win32Exception(error, "读取 HID 报告失败");
                if (WaitForSingleObject(eventHandle, (uint)Math.Max(0, timeoutMs)) != WaitObject0)
                {
                    CancelIoEx(handle, overlappedPtr);
                    GetOverlappedResult(handle, overlappedPtr, out _, true);
                    bytesRead = 0;
                    return;
                }
                if (!GetOverlappedResult(handle, overlappedPtr, out bytesRead, false))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "读取 HID 报告失败");
            }
            finally
            {
                Marshal.FreeHGlobal(overlappedPtr);
                bufferPin.Free();
            }
        });
        return bytesRead;
    }

    public static void Close(IntPtr handle)
    {
        if (handle != IntPtr.Zero && handle != new IntPtr(-1)) CloseHandle(handle);
    }

    private static void WithEvent(Action<IntPtr> action)
    {
        var eventHandle = CreateEventW(IntPtr.Zero, true, false, null);
        if (eventHandle == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "创建 HID 等待事件失败");
        try
        {
            action(eventHandle);
        }
        finally
        {
            CloseHandle(eventHandle);
        }
    }

    private static string DecodeProductName(byte[] buffer)
    {
        var text = Encoding.Unicode.GetString(buffer);
        var end = text.IndexOf('\0');
        if (end >= 0) text = text[..end];
        return text.Trim();
    }

    // HID 接口路径形如 \\?\hid#vid_2f4c&pid_1018&mi_02&col01#...，从中取 mi_XX 的接口号。
    private static int ParseInterfaceNumber(string path)
    {
        var marker = path.IndexOf("&mi_", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return 0;
        var start = marker + 4;
        if (start + 2 > path.Length) return 0;
        return int.TryParse(path.AsSpan(start, 2), System.Globalization.NumberStyles.HexNumber, null, out var value)
            ? value
            : 0;
    }

    // HID 接口路径里的 colXX 是从 1 开始的顶层集合序号，SignalRGB 脚本里的 collection 从 0 开始。
    private static int ParseCollectionNumber(string path)
    {
        var marker = path.IndexOf("&col", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return 0;
        var start = marker + 4;
        if (start + 2 > path.Length) return 0;
        return int.TryParse(path.AsSpan(start, 2), System.Globalization.NumberStyles.HexNumber, null, out var value)
            ? Math.Max(0, value - 1)
            : 0;
    }

    private static bool IsHidpOk(int status) => (uint)status == 0x00110000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidAttributes
    {
        public uint Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        public ushort Reserved0, Reserved1, Reserved2, Reserved3, Reserved4, Reserved5, Reserved6, Reserved7;
        public ushort Reserved8, Reserved9, Reserved10, Reserved11, Reserved12, Reserved13, Reserved14, Reserved15, Reserved16;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern byte HidD_GetPreparsedData(IntPtr hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern byte HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern byte HidD_GetAttributes(IntPtr hidDeviceObject, ref HidAttributes attributes);

    [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern byte HidD_GetProductString(IntPtr hidDeviceObject, [Out] byte[] buffer, uint bufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern byte HidD_SetFeature(IntPtr hidDeviceObject, [In] byte[] reportBuffer, uint reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern byte HidD_GetFeature(IntPtr hidDeviceObject, [Out] byte[] reportBuffer, uint reportBufferLength);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsedData, ref HidpCaps capabilities);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex,
        ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr CreateEventW(IntPtr eventAttributes, bool manualReset, bool initialState, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        IntPtr file, [In] byte[] buffer, uint bytesToWrite, out uint bytesWritten, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        IntPtr file, IntPtr buffer, uint bytesToWrite, out uint bytesWritten, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(
        IntPtr file, IntPtr buffer, uint bytesToRead, out int bytesRead, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(
        IntPtr file, IntPtr overlapped, out int bytesTransferred, bool wait);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(IntPtr file, IntPtr overlapped);

    /// <summary>枚举当前已连接的键盘、LampArray 与厂商自定义 HID 接口，生成可直接贴入反馈的诊断报告。</summary>
    public static string BuildDiagnosticReport()
    {
        try
        {
            var items = Enumerate();
            var sb = new StringBuilder();
            var groups = items
                .GroupBy(it => $"{it.VendorId:X4}:{it.ProductId:X4}")
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

            var count = 0;
            foreach (var group in groups)
            {
                var hasKeyboard = group.Any(it => it.UsagePage == 0x0001 && it.Usage == 0x0006);
                var hasLamp = group.Any(it => it.UsagePage == 0x0059);
                var hasVendor = group.Any(it => it.UsagePage >= 0xFF00);
                if (!hasKeyboard && !hasLamp && !hasVendor) continue;

                count++;
                var name = group.Select(it => it.Name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? "(无产品名)";
                var hint = GetChipHint(group.Key);
                sb.AppendLine(string.IsNullOrEmpty(hint)
                    ? $"VID:PID={group.Key} | {name}"
                    : $"VID:PID={group.Key} | {name}  {hint}");

                foreach (var it in group.OrderBy(x => x.InterfaceNumber).ThenBy(x => x.UsagePage).ThenBy(x => x.Usage))
                {
                    var mi = it.InterfaceNumber >= 0 ? $"MI_{it.InterfaceNumber:X2}" : "MI_--";
                    var tag = it.UsagePage >= 0xFF00 ? "  [厂商/控灯]"
                        : it.UsagePage == 0x0059 ? "  [LampArray]"
                        : it.UsagePage == 0x0001 && it.Usage == 0x0006 ? "  [键盘输入]"
                        : string.Empty;
                    sb.AppendLine($"  {mi} UP=0x{it.UsagePage:X4} U=0x{it.Usage:X4} Out={it.OutputReportLength} Feat={it.FeatureReportLength} In={it.InputReportLength}{tag}");
                }
            }

            if (count == 0) return "未检测到键盘、LampArray 或厂商控灯 HID 接口。";
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"检测 HID 硬件信息失败：{ex.Message}";
        }
    }

    private static string GetChipHint(string vidPid) => vidPid switch
    {
        "258A:010C" => "[中颖 SinoWealth 有线]",
        "3554:FA09" => "[Compx 2.4G]",
        "372E:103E" => "[AULA Hero 68 HE Air]",
        "38A6:273B" => "[AULA Nova98 有线]",
        "0C45:FEFC" => "[AULA Nova98 2.4G]",
        _ when vidPid.StartsWith("258A:", StringComparison.OrdinalIgnoreCase) => "[中颖 SinoWealth 系]",
        _ when vidPid.StartsWith("0C45:", StringComparison.OrdinalIgnoreCase) => "[松翰/V2 系]",
        _ when vidPid.StartsWith("372E:", StringComparison.OrdinalIgnoreCase) => "[372E 系]",
        _ when vidPid.StartsWith("38A6:", StringComparison.OrdinalIgnoreCase) => "[38A6 系]",
        _ when vidPid.StartsWith("3554:", StringComparison.OrdinalIgnoreCase) => "[Compx 无线]",
        _ => string.Empty
    };

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
}