using System.Diagnostics;
using System.IO;
using DimensionalRadio.Core;

namespace DimensionalRadio.App;

/// <summary>
/// 调系统默认程序打开东西。
///
/// 打开网页、打开目录、在资源管理器里选中一个文件 —— 这三件事原来在四个地方各写了一遍，
/// 现在统一到这里。失败只记日志，不弹窗打断用户。
/// </summary>
internal static class Shell
{
    public static void OpenUrl(string target)
    {
        if (string.IsNullOrWhiteSpace(target) ||
            !Uri.TryCreate(target.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            RadioLog.Warn($"拒绝打开不安全的链接：{target}");
            return;
        }

        Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    public static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    public static void RevealFile(string path) =>
        Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });

    private static void Start(ProcessStartInfo info)
    {
        try
        {
            Process.Start(info);
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"打不开：{info.FileName} {info.Arguments}", exception);
        }
    }
}
