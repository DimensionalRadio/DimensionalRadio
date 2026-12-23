using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Show;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 用户自己打开的 .drshow / .drweb 先展示包信息并确认。
/// 壁纸中心下载解开的包不走这里。
/// </summary>
internal static class PackageImportConfirm
{
    public static bool IsShowPack(string path) =>
        path.EndsWith(ShowPresetTransfer.FileExtension, StringComparison.OrdinalIgnoreCase);

    public static bool IsWebPack(string path) =>
        path.EndsWith(WebWallpaperPackager.FileExtension, StringComparison.OrdinalIgnoreCase);

    public static bool ConfirmShow(Window? owner, string path)
    {
        if (IsTrustedDownload(path)) return true;
        var info = ShowPresetTransfer.Peek(path);
        return PackageImportWindow.Show(
            owner,
            "导入演出套装",
            info.Name,
            info.Author,
            info.Version,
            info.Description,
            ShowPackagePreview.Render(info));
    }

    public static bool ConfirmWeb(Window? owner, string path)
    {
        if (IsTrustedDownload(path)) return true;
        var info = WebWallpaperPackager.Peek(path);
        return PackageImportWindow.Show(
            owner,
            "导入网页壁纸",
            info.Title,
            info.Author,
            info.Version,
            null,
            info.PreviewBytes);
    }

    /// <summary>
    /// 用户自己选中的 .drweb 先确认再解开。取消返回 null。
    /// 壁纸中心或插件中心下载的包直接解开。
    /// </summary>
    public static string? PrepareUserWebPack(Window? owner, string path)
    {
        if (!ConfirmWeb(owner, path)) return null;
        var imported = WebWallpaperPackager.Import(path);
        if (App.Runtime is { } runtime)
            WebWallpaperPackager.TryDeleteInstalledPackage(path, runtime.Settings.VideoDirectory);
        return imported.ProjectJsonPath;
    }

    public static async Task ImportConfirmedWebAsync(Window? owner, string path)
    {
        if (!ConfirmWeb(owner, path)) return;

        var imported = WebWallpaperPackager.Import(path);
        if (App.Runtime is { } runtime)
            WebWallpaperPackager.TryDeleteInstalledPackage(path, runtime.Settings.VideoDirectory);

        if (App.Runtime is null)
        {
            ConfirmWindow.Alert(owner, "导入完成", $"已导入网页壁纸「{imported.Title}」。");
            return;
        }

        var title = string.IsNullOrWhiteSpace(imported.Title)
            ? Path.GetFileNameWithoutExtension(imported.ProjectJsonPath)
            : imported.Title;
        var error = await App.Runtime.SetDefaultSceneAsync(imported.ProjectJsonPath, SceneResourceType.Web, title);
        ConfirmWindow.Alert(owner, error is null ? "导入完成" : "导入失败",
            error ?? $"已导入网页壁纸「{title}」，并设为桌面。");
    }

    public static void ImportConfirmedShow(Window? owner, string path)
    {
        if (!ConfirmShow(owner, path)) return;
        if (Application.Current.MainWindow?.DataContext is not ViewModels.MainViewModel vm)
        {
            ConfirmWindow.Alert(owner, "导入失败", "演出页还没准备好");
            return;
        }

        var imported = vm.Show.ImportCustomPresetFromFile(path);
        ConfirmWindow.Alert(owner, "导入完成", $"已导入演出「{imported}」。");
    }

    /// <summary>壁纸中心下载索引，或插件目录里的包，打开时不再弹确认。</summary>
    private static bool IsTrustedDownload(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (AppPaths.IsInside(AppPaths.PluginDirectory, full)) return true;

            var indexPath = Path.Combine(AppPaths.Root, "wallpaper-downloads.json");
            if (!File.Exists(indexPath)) return false;

            using var document = JsonDocument.Parse(File.ReadAllText(indexPath));
            string? fileMd5 = null;
            foreach (var item in document.RootElement.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.Object) continue;
                if (item.Value.TryGetProperty("path", out var pathNode) &&
                    pathNode.ValueKind == JsonValueKind.String &&
                    string.Equals(Path.GetFullPath(pathNode.GetString() ?? string.Empty), full, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (!item.Value.TryGetProperty("md5", out var md5Node) || md5Node.ValueKind != JsonValueKind.String)
                    continue;
                fileMd5 ??= Md5Of(full);
                if (string.Equals(md5Node.GetString(), fileMd5, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static string Md5Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(MD5.HashData(stream)).ToLowerInvariant();
    }
}
