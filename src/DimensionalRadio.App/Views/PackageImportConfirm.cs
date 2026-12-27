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

    public static bool IsDrVidPack(string path) =>
        DrVidPackager.IsDrVidFile(path);

    private const string ExclusiveWallpaperTermsBody =
        "每一张「特供」壁纸都经过筛选、人工精修与无缝循环调校，希望能给你的桌面带来更好的观感。为了保护制作与维护的心血，使用前请确认以下约定：\n\n" +
        "1. 个人桌面欣赏：特供壁纸仅供在「次元电台」内作为个人桌面美化使用。\n" +
        "2. 请勿搬运与商用：请勿通过提取、翻录等方式二次分发、上传至其他平台，或用于任何商业用途。\n" +
        "3. 制作与标识说明：部分特供壁纸采用 AI 辅助生成并结合人工后期精修（页面已标注 AI），画面中可能包含用于版权识别的不可见水印，不影响正常观感。\n" +
        "4. 原素材版权与反馈：相关原素材版权归原作品及权利人所有，当前仅供个人桌面测试与学习交流使用；如存在版权或素材问题，欢迎随时反馈，我们会第一时间核实并下架处理。\n\n" +
        "感谢理解与支持，同意后后续使用特供壁纸将不再重复提示。";

    /// <summary>首次使用/下载/导入特供壁纸时弹一次温和说明，同意后按版本号持久化。</summary>
    public static bool EnsureExclusiveWallpaperTermsAccepted(Window? owner)
    {
        var runtime = App.Runtime;
        if (runtime is not null &&
            string.Equals(
                runtime.Settings.AcceptedExclusiveWallpaperTermsVersion,
                DimensionalRadio.Core.Storage.RadioSettings.CurrentExclusiveWallpaperTermsVersion,
                StringComparison.Ordinal))
        {
            return true;
        }

        var accepted = ConfirmWindow.Show(
            owner,
            "特供壁纸使用说明",
            ExclusiveWallpaperTermsBody,
            confirmText: "同意并继续",
            cancelText: "暂不使用",
            primaryConfirm: true);
        if (!accepted) return false;

        if (runtime is not null)
        {
            var settings = runtime.Settings;
            settings.AcceptedExclusiveWallpaperTermsVersion =
                DimensionalRadio.Core.Storage.RadioSettings.CurrentExclusiveWallpaperTermsVersion;
            runtime.UpdateSettings(settings);
        }

        return true;
    }

    public static bool ConfirmDrVid(Window? owner, string path, out DrVidPackageInfo info)
    {
        if (!EnsureExclusiveWallpaperTermsAccepted(owner))
        {
            info = new DrVidPackageInfo(Path.GetFileNameWithoutExtension(path), string.Empty, string.Empty, 0, 0, 0, 0, false, null);
            return false;
        }

        info = DrVidPackager.Peek(path);
        return PackageImportWindow.Show(
            owner,
            "导入特供视频壁纸",
            info.Title,
            info.Author,
            info.Version,
            BuildDrVidSummary(info),
            info.PreviewBytes);
    }

    public static async Task<(bool Confirmed, DrVidPackageInfo? Info)> ConfirmDrVidAsync(Window? owner, string path)
    {
        if (!EnsureExclusiveWallpaperTermsAccepted(owner))
            return (false, null);

        var info = await Task.Run(() => DrVidPackager.Peek(path));
        var ok = PackageImportWindow.Show(
            owner,
            "导入特供视频壁纸",
            info.Title,
            info.Author,
            info.Version,
            BuildDrVidSummary(info),
            info.PreviewBytes);
        return (ok, ok ? info : null);
    }

    public static string? PrepareUserDrVid(Window? owner, string path)
    {
        if (!ConfirmDrVid(owner, path, out _)) return null;
        return CopyDrVidToManagedDirectory(path);
    }

    public static async Task<(string? Path, DrVidPackageInfo? Info)> PrepareUserDrVidAsync(Window? owner, string path)
    {
        var (confirmed, info) = await ConfirmDrVidAsync(owner, path);
        if (!confirmed || info is null) return (null, null);
        var managed = await Task.Run(() => CopyDrVidToManagedDirectory(path));
        return (managed, info);
    }

    public static async Task ImportConfirmedDrVidAsync(Window? owner, string path)
    {
        var (managedPath, info) = await PrepareUserDrVidAsync(owner, path);
        if (managedPath is null || info is null) return;

        var title = string.IsNullOrWhiteSpace(info.Title)
            ? Path.GetFileNameWithoutExtension(managedPath)
            : info.Title;
        if (App.Runtime is null)
        {
            (owner as MainWindow)?.ShowToast($"已导入特供壁纸「{title}」");
            return;
        }

        var error = await App.Runtime.SetDefaultSceneAsync(managedPath, SceneResourceType.Video, title);
        if (error is null)
            (owner as MainWindow)?.ShowToast($"已导入特供壁纸「{title}」，并设为桌面");
        else
            ConfirmWindow.Alert(owner, "导入失败", error);
    }

    private static string CopyDrVidToManagedDirectory(string sourcePath)
    {
        var full = Path.GetFullPath(sourcePath);
        if (App.Runtime is not { } runtime) return full;

        var targetDir = runtime.Settings.VideoDirectory;
        if (string.IsNullOrWhiteSpace(targetDir) || AppPaths.IsInside(targetDir, full)) return full;

        Directory.CreateDirectory(targetDir);
        var target = Path.Combine(targetDir, Path.GetFileName(full));
        if (!string.Equals(full, Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            File.Copy(full, target, overwrite: true);
        return target;
    }

    private static string BuildDrVidSummary(DrVidPackageInfo info)
    {
        var parts = new List<string>();
        if (info.Width > 0 && info.Height > 0) parts.Add($"{info.Width}×{info.Height}");
        if (info.Fps > 0) parts.Add($"{info.Fps:0.#} fps");
        if (info.DurationSeconds > 0)
        {
            var span = TimeSpan.FromSeconds(info.DurationSeconds);
            parts.Add(span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"mm\:ss"));
        }
        parts.Add("特供壁纸");
        if (info.AiGenerated) parts.Add("AI 辅助生成");
        return string.Join(" · ", parts);
    }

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

    public static async Task<bool> ConfirmWebAsync(Window? owner, string path)
    {
        if (await Task.Run(() => IsTrustedDownload(path))) return true;
        var info = await Task.Run(() => WebWallpaperPackager.Peek(path));
        return PackageImportWindow.Show(
            owner,
            "导入网页壁纸",
            info.Title,
            info.Author,
            info.Version,
            null,
            info.PreviewBytes);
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

    public static async Task<string?> PrepareUserWebPackAsync(Window? owner, string path)
    {
        if (!await ConfirmWebAsync(owner, path)) return null;
        var imported = await Task.Run(() => WebWallpaperPackager.Import(path));
        if (App.Runtime is { } runtime)
            WebWallpaperPackager.TryDeleteInstalledPackage(path, runtime.Settings.VideoDirectory);
        return imported.ProjectJsonPath;
    }

    public static async Task ImportConfirmedWebAsync(Window? owner, string path)
    {
        if (!await ConfirmWebAsync(owner, path)) return;

        var imported = await Task.Run(() => WebWallpaperPackager.Import(path));
        if (App.Runtime is { } runtime)
            WebWallpaperPackager.TryDeleteInstalledPackage(path, runtime.Settings.VideoDirectory);

        if (App.Runtime is null)
        {
            (owner as MainWindow)?.ShowToast($"已导入网页壁纸「{imported.Title}」");
            return;
        }

        var title = string.IsNullOrWhiteSpace(imported.Title)
            ? Path.GetFileNameWithoutExtension(imported.ProjectJsonPath)
            : imported.Title;
        var error = await App.Runtime.SetDefaultSceneAsync(imported.ProjectJsonPath, SceneResourceType.Web, title);
        if (error is null)
            (owner as MainWindow)?.ShowToast($"已导入网页壁纸「{title}」，并设为桌面");
        else
            ConfirmWindow.Alert(owner, "导入失败", error);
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
        (owner as MainWindow)?.ShowToast($"已导入演出「{imported}」");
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
            string? fileSha256 = null;
            foreach (var item in document.RootElement.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.Object) continue;
                if (item.Value.TryGetProperty("path", out var pathNode) &&
                    pathNode.ValueKind == JsonValueKind.String)
                {
                    var rawPath = pathNode.GetString();
                    if (!string.IsNullOrWhiteSpace(rawPath) &&
                        string.Equals(Path.GetFullPath(rawPath), full, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                if (!item.Value.TryGetProperty("sha256", out var shaNode) || shaNode.ValueKind != JsonValueKind.String)
                    continue;
                fileSha256 ??= Sha256Of(full);
                if (string.Equals(shaNode.GetString(), fileSha256, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
