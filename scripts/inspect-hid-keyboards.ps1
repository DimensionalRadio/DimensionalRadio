param(
    [switch]$All,
    [switch]$NoPause
)

$ErrorActionPreference = 'Stop'

$cs = @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

public sealed class HidProbeItem
{
    public string VidPid { get; set; }
    public ushort VendorId { get; set; }
    public ushort ProductId { get; set; }
    public int InterfaceNumber { get; set; }
    public ushort UsagePage { get; set; }
    public ushort Usage { get; set; }
    public ushort InputLen { get; set; }
    public ushort OutputLen { get; set; }
    public ushort FeatureLen { get; set; }
    public string Product { get; set; }
    public string Manufacturer { get; set; }
    public string Path { get; set; }
}

public static class HidProbe
{
    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_DEVICEINTERFACE = 0x10;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_SHARE_READ_WRITE = 3;
    private static readonly IntPtr InvalidHandle = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public uint Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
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

    [DllImport("hid.dll")]
    private static extern byte HidD_GetAttributes(IntPtr hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

    [DllImport("hid.dll")]
    private static extern byte HidD_GetPreparsedData(IntPtr hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern byte HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern byte HidD_GetProductString(IntPtr hidDeviceObject, byte[] buffer, uint bufferLength);

    [DllImport("hid.dll")]
    private static extern byte HidD_GetManufacturerString(IntPtr hidDeviceObject, byte[] buffer, uint bufferLength);

    [DllImport("hid.dll")]
    private static extern uint HidP_GetCaps(IntPtr preparsedData, ref HIDP_CAPS capabilities);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll")]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static readonly Regex MiRegex = new Regex(@"mi_([0-9a-fA-F]{2})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string DecodeUtf16Z(byte[] buf)
    {
        if (buf == null || buf.Length < 2) return string.Empty;
        string s = Encoding.Unicode.GetString(buf);
        int z = s.IndexOf('\0');
        return (z >= 0 ? s.Substring(0, z) : s).Trim();
    }

    public static List<HidProbeItem> Enumerate()
    {
        List<HidProbeItem> list = new List<HidProbeItem>();
        Guid hidGuid;
        HidD_GetHidGuid(out hidGuid);

        IntPtr set = SetupDiGetClassDevsW(ref hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == InvalidHandle) return list;

        try
        {
            uint index = 0;
            while (true)
            {
                SP_DEVICE_INTERFACE_DATA data = new SP_DEVICE_INTERFACE_DATA();
                data.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, index, ref data)) break;
                index++;

                uint needed = 0;
                SetupDiGetDeviceInterfaceDetailW(set, ref data, IntPtr.Zero, 0, out needed, IntPtr.Zero);
                if (needed == 0) continue;

                IntPtr buf = Marshal.AllocHGlobal((int)needed);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref data, buf, needed, out needed, IntPtr.Zero)) continue;
                    string path = Marshal.PtrToStringUni(IntPtr.Add(buf, 4));
                    if (string.IsNullOrEmpty(path)) continue;

                    IntPtr handle = CreateFileW(path, 0, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                    if (handle == IntPtr.Zero || handle == InvalidHandle) continue;

                    try
                    {
                        HIDD_ATTRIBUTES attrs = new HIDD_ATTRIBUTES();
                        attrs.Size = (uint)Marshal.SizeOf(typeof(HIDD_ATTRIBUTES));
                        if (HidD_GetAttributes(handle, ref attrs) == 0) continue;

                        IntPtr preparsed;
                        if (HidD_GetPreparsedData(handle, out preparsed) == 0) continue;
                        try
                        {
                            HIDP_CAPS caps = new HIDP_CAPS();
                            if (HidP_GetCaps(preparsed, ref caps) != 0x00110000u) continue;

                            byte[] pBuf = new byte[512];
                            byte[] mBuf = new byte[512];
                            string product = HidD_GetProductString(handle, pBuf, (uint)pBuf.Length) != 0 ? DecodeUtf16Z(pBuf) : string.Empty;
                            string mfg = HidD_GetManufacturerString(handle, mBuf, (uint)mBuf.Length) != 0 ? DecodeUtf16Z(mBuf) : string.Empty;

                            int mi = -1;
                            Match m = MiRegex.Match(path);
                            if (m.Success) mi = Convert.ToInt32(m.Groups[1].Value, 16);

                            HidProbeItem item = new HidProbeItem();
                            item.VendorId = attrs.VendorID;
                            item.ProductId = attrs.ProductID;
                            item.VidPid = string.Format("{0:X4}:{1:X4}", attrs.VendorID, attrs.ProductID);
                            item.InterfaceNumber = mi;
                            item.UsagePage = caps.UsagePage;
                            item.Usage = caps.Usage;
                            item.InputLen = caps.InputReportByteLength;
                            item.OutputLen = caps.OutputReportByteLength;
                            item.FeatureLen = caps.FeatureReportByteLength;
                            item.Product = product;
                            item.Manufacturer = mfg;
                            item.Path = path;
                            list.Add(item);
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
                    Marshal.FreeHGlobal(buf);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }

        return list;
    }
}
'@

if (-not ('HidProbe' -as [type])) {
    Add-Type -TypeDefinition $cs -Language CSharp
}

function Get-ChipHint([string]$vidPid) {
    switch ($vidPid) {
        '258A:010C' { return '[已知] 中颖 SinoWealth 有线公版 (F75/F87/F87Pro/F99)' }
        '3554:FA09' { return '[已知] Compx 2.4G 无线接收器' }
        '372E:103E' { return '[已知] AULA Hero 68 HE Air' }
        '38A6:273B' { return '[已知] AULA Nova98 有线' }
        '0C45:FEFC' { return '[已知] AULA Nova98 2.4G' }
        default {
            if ($vidPid.StartsWith('258A:')) { return '[提示] 中颖 SinoWealth 系' }
            if ($vidPid.StartsWith('0C45:')) { return '[提示] 松翰/V2 系 (常见改款主控)' }
            if ($vidPid.StartsWith('372E:')) { return '[提示] 372E 磁轴/新方案' }
            if ($vidPid.StartsWith('38A6:')) { return '[提示] 38A6 新方案' }
            if ($vidPid.StartsWith('3554:')) { return '[提示] Compx 无线接收器' }
            return ''
        }
    }
}

$items = [HidProbe]::Enumerate()
$groups = $items | Group-Object VidPid | Sort-Object Name

$lines = New-Object System.Collections.Generic.List[string]
$lines.Add("DimensionalRadio HID 硬件 ID 诊断报告 ($(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))")
$lines.Add("==================================================================")

$matchedCount = 0
foreach ($g in $groups) {
    $hasKeyboard = $false
    $hasVendor = $false
    foreach ($it in $g.Group) {
        if ($it.UsagePage -eq 0x0001 -and $it.Usage -eq 0x0006) { $hasKeyboard = $true }
        if ($it.UsagePage -ge 0xFF00) { $hasVendor = $true }
    }

    if (-not $All -and -not ($hasKeyboard -or $hasVendor)) { continue }

    $matchedCount++
    $product = ($g.Group | Where-Object { $_.Product } | Select-Object -First 1).Product
    $mfg = ($g.Group | Where-Object { $_.Manufacturer } | Select-Object -First 1).Manufacturer
    if ([string]::IsNullOrWhiteSpace($product)) { $product = '(无产品名)' }
    $hint = Get-ChipHint $g.Name
    $title = "VID:PID = $($g.Name) | $product"
    if ($mfg) { $title += " ($mfg)" }
    if ($hint) { $title += "  $hint" }
    $lines.Add("")
    $lines.Add($title)

    $sorted = $g.Group | Sort-Object InterfaceNumber, UsagePage, Usage
    foreach ($it in $sorted) {
        $ifStr = if ($it.InterfaceNumber -ge 0) { "MI_$('{0:X2}' -f $it.InterfaceNumber)" } else { "MI_--" }
        $tag = ''
        if ($it.UsagePage -ge 0xFF00) { $tag = '  <-- 厂商/控灯接口' }
        elseif ($it.UsagePage -eq 0x0059) { $tag = '  <-- LampArray' }
        elseif ($it.UsagePage -eq 0x0001 -and $it.Usage -eq 0x0006) { $tag = '  <-- 键盘输入' }
        $lines.Add(("  {0}  UsagePage=0x{1:X4}  Usage=0x{2:X4}  Out={3,3}  Feat={4,3}  In={5,3}{6}" -f `
            $ifStr, $it.UsagePage, $it.Usage, $it.OutputLen, $it.FeatureLen, $it.InputLen, $tag))
    }
}

$lines.Add("")
$lines.Add("==================================================================")
$lines.Add("共显示 $matchedCount 个设备（加 -All 参数可查看全部 HID 设备）。")

$report = $lines -join [Environment]::NewLine
Write-Output $report

try {
    Set-Clipboard -Value $report
    Write-Output ""
    Write-Output ">>> 报告已自动复制到剪贴板，直接粘贴发过来就行！"
} catch {
    # 非交互环境剪贴板不可用时忽略
}

if (-not $NoPause) {
    Write-Host ""
    Read-Host "按回车键退出" | Out-Null
}
