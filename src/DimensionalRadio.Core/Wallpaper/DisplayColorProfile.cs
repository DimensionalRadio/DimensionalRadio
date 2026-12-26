using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>指定显示器的色彩配置状态：绑定的 ICC/ICM 路径、是否为非默认 sRGB、是否由系统 HDR/ACM 接管。</summary>
public sealed record DisplayColorProfileInfo(
    string? IccProfilePath,
    bool HasCustomIcc,
    bool SystemColorManaged);

/// <summary>
/// 读取 Windows 显示器当前绑定的 ICC/ICM 色彩配置文件路径，并结合 CCD 查询系统是否开启了 HDR 或 Win11 ACM。
/// </summary>
public static class DisplayColorProfile
{
    public static DisplayColorProfileInfo GetForMonitor(int monitorIndex)
    {
        try
        {
            var bounds = Monitors.Of(monitorIndex);
            return GetForDevice(bounds.DeviceName);
        }
        catch
        {
            return GetForDevice(null);
        }
    }

    public static DisplayColorProfileInfo GetForDevice(string? gdiDeviceName)
    {
        var systemColorManaged = DisplayConfigInterop.IsAdvancedColorEnabled(gdiDeviceName);
        string? validPath = null;
        var hasCustomIcc = false;

        var device = string.IsNullOrWhiteSpace(gdiDeviceName) ? null : gdiDeviceName;
        var hdc = CreateDCW("DISPLAY", device, null, IntPtr.Zero);
        if (hdc != IntPtr.Zero)
        {
            try
            {
                uint length = 1024;
                var buffer = new char[length];
                if (GetICMProfileW(hdc, ref length, buffer))
                {
                    var nul = Array.IndexOf(buffer, '\0');
                    var candidate = nul >= 0
                        ? new string(buffer, 0, nul)
                        : new string(buffer, 0, (int)Math.Min(length, (uint)buffer.Length));
                    if (candidate.Length > 0 && File.Exists(candidate))
                    {
                        validPath = candidate;
                        var fileName = Path.GetFileName(candidate);
                        hasCustomIcc = !string.Equals(fileName, "sRGB Color Space Profile.icm", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(Path.GetFileNameWithoutExtension(candidate), "sRGB", StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
            catch (Exception exception)
            {
                RadioLog.Warn("读取显示器 ICC 配置文件失败", exception);
            }
            finally
            {
                DeleteDC(hdc);
            }
        }

        return new DisplayColorProfileInfo(validPath, hasCustomIcc, systemColorManaged);
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDCW(string? pwszDriver, string? pwszDevice, string? pszPort, IntPtr pdm);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetICMProfileW(IntPtr hdc, ref uint pBufSize, [Out] char[] pszFilename);
}
