# DimensionalRadio - AULA F87 Pro (258A:010C) RGB 协议交互式诊断脚本
# 特点：零依赖、无需管理员权限、绝不写 0x04 持久配置、只读配置 + 易失性亮灯测试。
# 用法：powershell -NoProfile -ExecutionPolicy Bypass -File .\test-aula-f87-rgb.ps1

$ErrorActionPreference = "Stop"

$csharp = @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

public sealed class F87HidEndpoint
{
    public string Path;
    public string Name;
    public ushort VendorId;
    public ushort ProductId;
    public ushort UsagePage;
    public ushort Usage;
    public int InterfaceNumber;
    public int Collection;
    public int InputLength;
    public int OutputLength;
    public int FeatureLength;
}

public static class F87HidProbe
{
    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_DEVICEINTERFACE = 0x10;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint SHARE_READ_WRITE = 0x03;
    private const uint OPEN_EXISTING = 3;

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
        public ushort R0, R1, R2, R3, R4, R5, R6, R7;
        public ushort R8, R9, R10, R11, R12, R13, R14, R15, R16;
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
    private static extern byte HidD_GetPreparsedData(IntPtr handle, out IntPtr preparsed);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern byte HidD_FreePreparsedData(IntPtr preparsed);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern byte HidD_GetAttributes(IntPtr handle, ref HIDD_ATTRIBUTES attrs);

    [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern byte HidD_GetProductString(IntPtr handle, [Out] byte[] buffer, uint length);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern byte HidD_SetFeature(IntPtr handle, [In] byte[] buffer, uint length);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern byte HidD_GetFeature(IntPtr handle, [Out] byte[] buffer, uint length);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsed, ref HIDP_CAPS caps);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devData, ref Guid guid, uint index, ref SP_DEVICE_INTERFACE_DATA data);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, uint detailSize, out uint required, IntPtr devInfo);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr CreateFileW(string path, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public static List<F87HidEndpoint> Enumerate(ushort vid, ushort pid)
    {
        List<F87HidEndpoint> list = new List<F87HidEndpoint>();
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Guid guid;
        HidD_GetHidGuid(out guid);
        IntPtr set = SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return list;

        try
        {
            for (uint i = 0; ; i++)
            {
                SP_DEVICE_INTERFACE_DATA data = new SP_DEVICE_INTERFACE_DATA();
                data.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref data)) break;

                uint needed = 0;
                SetupDiGetDeviceInterfaceDetailW(set, ref data, IntPtr.Zero, 0, out needed, IntPtr.Zero);
                if (needed == 0) continue;

                IntPtr buf = Marshal.AllocHGlobal((int)needed);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    uint ignored = 0;
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref data, buf, needed, out ignored, IntPtr.Zero)) continue;
                    string path = Marshal.PtrToStringUni(IntPtr.Add(buf, 4));
                    if (string.IsNullOrEmpty(path) || !seen.Add(path)) continue;

                    IntPtr h = CreateFileW(path, 0, SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                    if (h == IntPtr.Zero || h == new IntPtr(-1)) continue;
                    try
                    {
                        HIDD_ATTRIBUTES attrs = new HIDD_ATTRIBUTES();
                        attrs.Size = (uint)Marshal.SizeOf(typeof(HIDD_ATTRIBUTES));
                        if (HidD_GetAttributes(h, ref attrs) == 0) continue;
                        if (attrs.VendorID != vid || attrs.ProductID != pid) continue;

                        IntPtr pp;
                        if (HidD_GetPreparsedData(h, out pp) == 0) continue;
                        try
                        {
                            HIDP_CAPS caps = new HIDP_CAPS();
                            if ((uint)HidP_GetCaps(pp, ref caps) != 0x00110000) continue;

                            byte[] nameBuf = new byte[512];
                            string name = "";
                            if (HidD_GetProductString(h, nameBuf, (uint)nameBuf.Length) != 0)
                            {
                                name = Encoding.Unicode.GetString(nameBuf);
                                int z = name.IndexOf('\0');
                                if (z >= 0) name = name.Substring(0, z);
                                name = name.Trim();
                            }

                            F87HidEndpoint ep = new F87HidEndpoint();
                            ep.Path = path;
                            ep.Name = name;
                            ep.VendorId = attrs.VendorID;
                            ep.ProductId = attrs.ProductID;
                            ep.UsagePage = caps.UsagePage;
                            ep.Usage = caps.Usage;
                            ep.InterfaceNumber = ParseHexTag(path, "&mi_", false);
                            ep.Collection = ParseHexTag(path, "&col", true);
                            ep.InputLength = caps.InputReportByteLength;
                            ep.OutputLength = caps.OutputReportByteLength;
                            ep.FeatureLength = caps.FeatureReportByteLength;
                            list.Add(ep);
                        }
                        finally { HidD_FreePreparsedData(pp); }
                    }
                    finally { CloseHandle(h); }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }

        return list;
    }

    public static IntPtr Open(string path, out int lastError)
    {
        IntPtr h = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h == IntPtr.Zero || h == new IntPtr(-1))
        {
            lastError = Marshal.GetLastWin32Error();
            return IntPtr.Zero;
        }
        lastError = 0;
        return h;
    }

    public static void Close(IntPtr h)
    {
        if (h != IntPtr.Zero && h != new IntPtr(-1)) CloseHandle(h);
    }

    public static bool SetFeature(IntPtr h, byte[] buffer, out int lastError)
    {
        if (HidD_SetFeature(h, buffer, (uint)buffer.Length) != 0)
        {
            lastError = 0;
            return true;
        }
        lastError = Marshal.GetLastWin32Error();
        return false;
    }

    public static bool GetFeature(IntPtr h, byte[] buffer, out int lastError)
    {
        if (HidD_GetFeature(h, buffer, (uint)buffer.Length) != 0)
        {
            lastError = 0;
            return true;
        }
        lastError = Marshal.GetLastWin32Error();
        return false;
    }

    private static int ParseHexTag(string path, string marker, bool oneBased)
    {
        int idx = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0 || idx + marker.Length + 2 > path.Length) return -1;
        string hex = path.Substring(idx + marker.Length, 2);
        int val;
        if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out val)) return -1;
        return oneBased ? Math.Max(0, val - 1) : val;
    }
}
'@

Add-Type -TypeDefinition $csharp -Language CSharp

function Format-Hex([byte[]]$bytes, [int]$offset, [int]$count) {
    $parts = @()
    for ($i = 0; $i -lt $count; $i++) {
        if ($offset + $i -lt $bytes.Length) {
            $parts += ("{0:X2}" -f $bytes[$offset + $i])
        }
    }
    return ($parts -join " ")
}

function Ask-Result([string]$prompt) {
    $ans = Read-Host "$prompt (输入 y=有效 / n=没反应 / 其他备注)"
    if ([string]::IsNullOrWhiteSpace($ans)) { return "未填写" }
    return $ans.Trim()
}

$report = New-Object System.Collections.Generic.List[string]
function Log-Both([string]$line, [ConsoleColor]$color = "Gray") {
    Write-Host $line -ForegroundColor $color
    $script:report.Add($line) | Out-Null
}

$now = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
Log-Both "==================================================================" "Cyan"
Log-Both "DimensionalRadio AULA F87 Pro (258A:010C) RGB 协议实测报告 ($now)" "Cyan"
Log-Both "说明：本脚本只做只读配置检测 + 易失性亮灯测试，绝不写入 0x04 配置。" "DarkGray"
Log-Both "==================================================================" "Cyan"
Log-Both ""

# 冲突进程检测
$conflictNames = @("DimensionalRadio", "SignalRgb", "AULA", "AULA_F87", "AULA_F75", "AULA_F99", "OemDrv", "KeyboardDriver")
$runningConflicts = @()
foreach ($n in $conflictNames) {
    $p = Get-Process -Name $n -ErrorAction SilentlyContinue
    if ($p) { $runningConflicts += $n }
}
if ($runningConflicts.Count -gt 0) {
    Log-Both ("[警告] 检测到可能抢占 HID 的进程：{0}" -f ($runningConflicts -join ", ")) "Yellow"
    Log-Both "       建议先完全退出以上程序（包括托盘）后再继续。" "Yellow"
    $null = Read-Host "按回车继续测试（或 Ctrl+C 退出去关进程）"
} else {
    Log-Both "[检查] 未检测到常见冲突进程。" "Green"
}
Log-Both ""

# 枚举 258A:010C
$endpoints = [F87HidProbe]::Enumerate(0x258A, 0x010C)
if ($endpoints.Count -eq 0) {
    Log-Both "[失败] 未检测到 258A:010C 有线键盘。请确认已插 Type-C 数据线并拨到有线模式。" "Red"
    $outFile = Join-Path $PSScriptRoot "f87-rgb-test-report.txt"
    $report | Set-Content -Path $outFile -Encoding UTF8
    exit 1
}

Log-Both "枚举到 $($endpoints.Count) 个 258A:010C HID 集合：" "Cyan"
foreach ($ep in $endpoints) {
    $mi = if ($ep.InterfaceNumber -ge 0) { "MI_{0:X2}" -f $ep.InterfaceNumber } else { "MI_--" }
    $col = if ($ep.Collection -ge 0) { "Col{0:X2}" -f $ep.Collection } else { "Col--" }
    Log-Both ("  {0} {1} UP=0x{2:X4} U=0x{3:X4} Feat={4} Out={5} In={6} | {7}" -f $mi, $col, $ep.UsagePage, $ep.Usage, $ep.FeatureLength, $ep.OutputLength, $ep.InputLength, $ep.Name)
}
Log-Both ""

$otherVendor = $endpoints | Where-Object { $_.UsagePage -eq 0xFF00 -and $_.FeatureLength -lt 520 }
if ($otherVendor) {
    Log-Both "备注：还存在 $($otherVendor.Count) 个其他 0xFF00 短报告集合（Feat < 520），本脚本不会向它们盲发。" "DarkGray"
}

$target = $endpoints | Where-Object { $_.UsagePage -eq 0xFF00 -and $_.FeatureLength -ge 520 } | Select-Object -First 1
if (-not $target) {
    Log-Both "[失败] 未找到 UP=0xFF00 且 Feat>=520 的控灯集合。" "Red"
    $outFile = Join-Path $PSScriptRoot "f87-rgb-test-report.txt"
    $report | Set-Content -Path $outFile -Encoding UTF8
    exit 1
}

$err = 0
$handle = [F87HidProbe]::Open($target.Path, [ref]$err)
if ($handle -eq [IntPtr]::Zero) {
    Log-Both "[失败] 无法打开控灯接口，Win32 错误码=$err。" "Red"
    $outFile = Join-Path $PSScriptRoot "f87-rgb-test-report.txt"
    $report | Set-Content -Path $outFile -Encoding UTF8
    exit 1
}

try {
    $reportLen = [Math]::Max(520, $target.FeatureLength)
    Log-Both ("已打开控灯接口：MI_{0:X2} Col{1:X2} Feat={2}（缓冲={3}）" -f $target.InterfaceNumber, $target.Collection, $target.FeatureLength, $reportLen) "Green"
    Log-Both ""

    # 只读 0x84 配置块
    Log-Both "=== [只读] 读取 0x84 配置块（绝不写入 0x04） ===" "Cyan"
    $readCmd = New-Object byte[] $reportLen
    $readCmd[0] = 0x06; $readCmd[1] = 0x84; $readCmd[4] = 0x01; $readCmd[6] = 0x80; $readCmd[7] = 0x00
    $setOk = [F87HidProbe]::SetFeature($handle, $readCmd, [ref]$err)
    Log-Both "  SetFeature(0x84): ok=$setOk err=$err"

    $sigOk = $false
    $cfgResp = $null
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        Start-Sleep -Milliseconds 20
        $buf = New-Object byte[] $reportLen
        $buf[0] = 0x06
        $getOk = [F87HidProbe]::GetFeature($handle, $buf, [ref]$err)
        if ($getOk -and $buf.Length -ge 136 -and $buf[8 + 126] -eq 0x5A -and $buf[8 + 127] -eq 0xA5) {
            $sigOk = $true
            $cfgResp = $buf
            Log-Both "  GetFeature(attempt=$attempt): ok=True 签名=5A A5 有效" "Green"
            break
        } else {
            Log-Both ("  GetFeature(attempt=$attempt): ok=$getOk err=$err head=" + (Format-Hex $buf 0 12) + " tail=" + (Format-Hex $buf (8 + 126) 2)) "Yellow"
        }
    }

    if ($sigOk -and $cfgResp) {
        $b9 = $cfgResp[8 + 9]; $b10 = $cfgResp[8 + 10]; $b59 = $cfgResp[8 + 59]
        Log-Both ("  关键字节：cfg[9]=0x{0:X2}, cfg[10]=0x{1:X2}, cfg[59]=0x{2:X2}" -f $b9, $b10, $b59) "Green"
        Log-Both ("  cfg[0..15] : " + (Format-Hex $cfgResp 8 16))
        Log-Both ("  cfg[56..75]: " + (Format-Hex $cfgResp (8 + 56) 20))
    }
    Log-Both ""
    Write-Host "请先确认键盘已按 Fn+W（Windows 模式），并且 Fn+↑ 把按键背光亮度调高。" -ForegroundColor Yellow
    $null = Read-Host "准备好后按回车开始 5 项亮灯测试"
    Log-Both ""

    # 测试 1：0x06 0x08 20Hz 持续流（126 槽位，左红/中绿/右蓝，3 秒）
    Log-Both "=== [测试 1] 0x06 0x08 持续实时流 20Hz（126 槽位：左红 / 中绿 / 右蓝，持续 3 秒） ===" "Cyan"
    $okCount = 0; $failCount = 0; $lastErr = 0
    for ($f = 0; $f -lt 60; $f++) {
        $pkt = New-Object byte[] $reportLen
        $pkt[0] = 0x06; $pkt[1] = 0x08; $pkt[4] = 0x01; $pkt[6] = 0x7A; $pkt[7] = 0x01
        for ($idx = 0; $idx -lt 126; $idx++) {
            $off = 8 + $idx * 3
            if ($idx -lt 42) { $pkt[$off] = 255; $pkt[$off + 1] = 0; $pkt[$off + 2] = 0 }
            elseif ($idx -lt 84) { $pkt[$off] = 0; $pkt[$off + 1] = 255; $pkt[$off + 2] = 0 }
            else { $pkt[$off] = 0; $pkt[$off + 1] = 0; $pkt[$off + 2] = 255 }
        }
        if ([F87HidProbe]::SetFeature($handle, $pkt, [ref]$err)) { $okCount++ } else { $failCount++; $lastErr = $err }
        Start-Sleep -Milliseconds 50
    }
    Log-Both "  发送统计：成功=$okCount 失败=$failCount 最后错误码=$lastErr"
    $r1 = Ask-Result "  [测试 1] 键盘按键区有没有变成「左红 / 中绿 / 右蓝」？"
    Log-Both "  肉眼反馈：$r1" "White"
    Log-Both ""

    # 测试 2：0x06 0x08 20Hz 持续流（仅前 102 槽位，左红/中绿/右蓝，3 秒）
    Log-Both "=== [测试 2] 0x06 0x08 持续实时流 20Hz（仅填前 102 槽位：左红 / 中绿 / 右蓝，持续 3 秒） ===" "Cyan"
    $okCount = 0; $failCount = 0; $lastErr = 0
    for ($f = 0; $f -lt 60; $f++) {
        $pkt = New-Object byte[] $reportLen
        $pkt[0] = 0x06; $pkt[1] = 0x08; $pkt[4] = 0x01; $pkt[6] = 0x7A; $pkt[7] = 0x01
        for ($idx = 0; $idx -lt 102; $idx++) {
            $off = 8 + $idx * 3
            if ($idx -lt 34) { $pkt[$off] = 255; $pkt[$off + 1] = 0; $pkt[$off + 2] = 0 }
            elseif ($idx -lt 68) { $pkt[$off] = 0; $pkt[$off + 1] = 255; $pkt[$off + 2] = 0 }
            else { $pkt[$off] = 0; $pkt[$off + 1] = 0; $pkt[$off + 2] = 255 }
        }
        if ([F87HidProbe]::SetFeature($handle, $pkt, [ref]$err)) { $okCount++ } else { $failCount++; $lastErr = $err }
        Start-Sleep -Milliseconds 50
    }
    Log-Both "  发送统计：成功=$okCount 失败=$failCount 最后错误码=$lastErr"
    $r2 = Ask-Result "  [测试 2] 键盘按键区有没有变成「左红 / 中绿 / 右蓝」？"
    Log-Both "  肉眼反馈：$r2" "White"
    Log-Both ""

    # 测试 3：0x06 0x08 移动扫描光带（20Hz，3 秒）
    Log-Both "=== [测试 3] 0x06 0x08 动态逐列白青扫光（20Hz，持续 3 秒） ===" "Cyan"
    $okCount = 0; $failCount = 0; $lastErr = 0
    for ($f = 0; $f -lt 60; $f++) {
        $activeCol = $f % 18
        $pkt = New-Object byte[] $reportLen
        $pkt[0] = 0x06; $pkt[1] = 0x08; $pkt[4] = 0x01; $pkt[6] = 0x7A; $pkt[7] = 0x01
        for ($col = 0; $col -lt 21; $col++) {
            $dist = [Math]::Abs($col - $activeCol)
            if ($dist -le 1) {
                $rVal = if ($dist -eq 0) { 255 } else { 0 }
                $gVal = 255
                $bVal = 255
                for ($row = 0; $row -lt 6; $row++) {
                    $idx = $col * 6 + $row
                    $off = 8 + $idx * 3
                    $pkt[$off] = $rVal; $pkt[$off + 1] = $gVal; $pkt[$off + 2] = $bVal
                }
            }
        }
        if ([F87HidProbe]::SetFeature($handle, $pkt, [ref]$err)) { $okCount++ } else { $failCount++; $lastErr = $err }
        Start-Sleep -Milliseconds 50
    }
    Log-Both "  发送统计：成功=$okCount 失败=$failCount 最后错误码=$lastErr"
    $r3 = Ask-Result "  [测试 3] 键盘上有没有看到一条亮青/白色光带从左往右移动？"
    Log-Both "  肉眼反馈：$r3" "White"
    Log-Both ""

    # 测试 4：0x06 0x06 Planar 静态逐键（仅发 1 帧，停 2 秒）
    Log-Both "=== [测试 4] 0x06 0x06 Planar 静态逐键（仅发 1 帧：前红 / 中绿 / 后蓝，停 2 秒） ===" "Cyan"
    $pkt = New-Object byte[] $reportLen
    $pkt[0] = 0x06; $pkt[1] = 0x06; $pkt[4] = 0x01; $pkt[6] = 0x80; $pkt[7] = 0x01
    for ($idx = 0; $idx -lt 126; $idx++) {
        if ($idx -lt 42) { $pkt[8 + $idx] = 255 }
        elseif ($idx -lt 84) { $pkt[8 + 126 + $idx] = 255 }
        else { $pkt[8 + 252 + $idx] = 255 }
    }
    $ok4 = [F87HidProbe]::SetFeature($handle, $pkt, [ref]$err)
    Log-Both "  SetFeature(0x06): ok=$ok4 err=$err"
    Start-Sleep -Seconds 2
    $r4 = Ask-Result "  [测试 4] 键盘按键区有没有变成「红 / 绿 / 蓝」分段？"
    Log-Both "  肉眼反馈：$r4" "White"
    Log-Both ""

    # 测试 5：0x06 0x0A 整盘纯色洋红（仅发 1 帧，停 2 秒）
    Log-Both "=== [测试 5] 0x06 0x0A 整盘纯色洋红（仅发 1 帧，停 2 秒） ===" "Cyan"
    $pkt = New-Object byte[] $reportLen
    $pkt[0] = 0x06; $pkt[1] = 0x0A; $pkt[4] = 0x01; $pkt[6] = 0x00; $pkt[7] = 0x02
    for ($idx = 0; $idx -lt 170; $idx++) {
        $off = 8 + $idx * 3
        if ($off + 2 -lt $reportLen) {
            $pkt[$off] = 255; $pkt[$off + 1] = 0; $pkt[$off + 2] = 255
        }
    }
    $ok5 = [F87HidProbe]::SetFeature($handle, $pkt, [ref]$err)
    Log-Both "  SetFeature(0x0A): ok=$ok5 err=$err"
    Start-Sleep -Seconds 2
    $r5 = Ask-Result "  [测试 5] 键盘有没有整体变成洋红色（粉紫色）？"
    Log-Both "  肉眼反馈：$r5" "White"
    Log-Both ""

    Log-Both "==================================================================" "Cyan"
    Log-Both "测试全部完成！把下面生成的文件内容发回来就行：" "Green"
}
finally {
    [F87HidProbe]::Close($handle)
}

$outFile = Join-Path $PSScriptRoot "f87-rgb-test-report.txt"
$report | Set-Content -Path $outFile -Encoding UTF8
Write-Host "报告已保存到：$outFile" -ForegroundColor Green
Write-Host "（如需恢复原背光，按一下键盘 Fn+方向键 或重新插拔一次即可。）" -ForegroundColor DarkGray
