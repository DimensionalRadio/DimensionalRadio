using System.IO;
using System.Windows;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 全仓统一的壁纸/场景预览入口：按类型分流 WebView2 与 libmpv，
/// 在线解析型来源统一秒弹窗并在窗内异步加载，杜绝各处重复造轮子。
/// </summary>
public static class PreviewLauncher
{
    public static bool ShowLocal(
        Window? owner,
        RadioRuntime runtime,
        string path,
        SceneResourceType type,
        string? title = null,
        string? qualityLabel = null,
        bool loop = false,
        bool modal = false,
        Action<string>? onError = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        if (type == SceneResourceType.Web)
        {
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                ReportError(owner, "网页壁纸路径不存在", onError);
                return false;
            }

            var webWindow = new WebPreviewWindow(path, runtime, title) { Owner = owner };
            if (modal) webWindow.ShowDialog();
            else webWindow.Show();
            return true;
        }

        if (type == SceneResourceType.Image)
        {
            if (!File.Exists(path))
            {
                ReportError(owner, "图片文件不存在", onError);
                return false;
            }

            Shell.OpenUrl(path);
            return true;
        }

        if (!File.Exists(path))
        {
            ReportError(owner, "视频文件不存在", onError);
            return false;
        }

        if (!MpvLibrary.IsAvailable())
        {
            ReportError(owner, "视频引擎缺失，请重新安装次元电台", onError);
            return false;
        }

        var videoWindow = new VideoPreviewWindow(path, qualityLabel, runtime, title: title, loop: loop)
        {
            Owner = owner
        };
        if (modal) videoWindow.ShowDialog();
        else videoWindow.Show();
        return true;
    }

    public static bool ShowStream(
        Window? owner,
        RadioRuntime runtime,
        string title,
        Func<CancellationToken, Task<(string Url, string? Cookie)?>> resolver,
        string? qualityLabel = null,
        bool loop = false,
        bool modal = false,
        Action<string>? onError = null)
    {
        if (!MpvLibrary.IsAvailable())
        {
            ReportError(owner, "视频引擎缺失，请重新安装次元电台", onError);
            return false;
        }

        var videoWindow = new VideoPreviewWindow(resolver, qualityLabel, runtime, title: title, loop: loop)
        {
            Owner = owner
        };
        if (modal) videoWindow.ShowDialog();
        else videoWindow.Show();
        return true;
    }

    public static bool ShowDirectUrl(
        Window? owner,
        RadioRuntime runtime,
        string url,
        string title,
        string? qualityLabel = null,
        bool loop = false,
        string? cookie = null,
        bool modal = false,
        Action<string>? onError = null)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;

        if (!MpvLibrary.IsAvailable())
        {
            ReportError(owner, "视频引擎缺失，请重新安装次元电台", onError);
            return false;
        }

        var videoWindow = new VideoPreviewWindow(url, qualityLabel, runtime, title: title, loop: loop, cookie: cookie)
        {
            Owner = owner
        };
        if (modal) videoWindow.ShowDialog();
        else videoWindow.Show();
        return true;
    }

    private static void ReportError(Window? owner, string message, Action<string>? onError)
    {
        if (onError is not null)
        {
            onError(message);
            return;
        }

        ConfirmWindow.Alert(owner, "无法预览", message);
    }
}
