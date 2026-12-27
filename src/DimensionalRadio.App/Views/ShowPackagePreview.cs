using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DimensionalRadio.Core.Show;

namespace DimensionalRadio.App.Views;

/// <summary>按演出包里的版式画一张 16:9 预览，确认窗直接显示这张图。</summary>
internal static class ShowPackagePreview
{
    public static byte[]? Render(ShowPresetTransfer.ShowPresetPackageInfo info)
    {
        string? tempDirectory = null;
        Window? hostWindow = null;
        try
        {
            var scene = (info.Scene ?? ShowScene.CreateDefault()).Clone();
            tempDirectory = MaterializeAssets(scene, info.Assets);

            var stage = new Grid
            {
                Width = ShowSceneView.StageWidth,
                Height = ShowSceneView.StageHeight,
                Background = Backdrop(info.Background)
            };
            var view = new ShowSceneView
            {
                Width = ShowSceneView.StageWidth,
                Height = ShowSceneView.StageHeight,
                UseSampleText = true,
                RenderPluginPlaceholdersAsSample = true
            };
            stage.Children.Add(view);

            hostWindow = new Window
            {
                Content = stage,
                Width = ShowSceneView.StageWidth,
                Height = ShowSceneView.StageHeight,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -20000,
                Top = -20000
            };
            hostWindow.Show();
            view.Scene = scene;
            hostWindow.UpdateLayout();

            const int width = 960;
            const int height = 540;
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle(
                    new VisualBrush(stage) { Stretch = Stretch.Fill },
                    null,
                    new Rect(0, 0, width, height));
            }
            bitmap.Render(visual);
            bitmap.Freeze();

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }
        catch
        {
            return null;
        }
        finally
        {
            hostWindow?.Close();
            if (tempDirectory is not null)
            {
                try { Directory.Delete(tempDirectory, recursive: true); }
                catch { }
            }
        }
    }

    private static string? MaterializeAssets(
        ShowScene scene,
        IReadOnlyDictionary<string, ShowPresetTransfer.ShowPreviewAsset>? assets)
    {
        if (assets is not { Count: > 0 }) return null;

        var directory = Path.Combine(Path.GetTempPath(), "drshow-preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, asset) in assets)
        {
            var safeKey = string.Concat(key.Where(char.IsLetterOrDigit));
            if (safeKey.Length == 0) continue;
            var path = Path.Combine(directory, safeKey + asset.Extension);
            File.WriteAllBytes(path, asset.Bytes);
            paths[key] = path;
        }

        foreach (var element in scene.Elements)
        {
            if (element.Kind != ShowElementKind.Image || string.IsNullOrWhiteSpace(element.ImagePath))
                continue;
            if (!element.ImagePath.StartsWith(ShowPresetTransfer.AssetPrefix, StringComparison.OrdinalIgnoreCase))
            {
                element.ImagePath = string.Empty;
                continue;
            }

            var key = element.ImagePath[ShowPresetTransfer.AssetPrefix.Length..];
            element.ImagePath = paths.TryGetValue(key, out var path) ? path : string.Empty;
        }

        return directory;
    }

    private static Brush Backdrop(ShowBackgroundSource background)
    {
        if (background == ShowBackgroundSource.Wallpaper)
            return new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x24));

        return new LinearGradientBrush(
            Color.FromRgb(0x27, 0x2C, 0x48),
            Color.FromRgb(0x0C, 0x0F, 0x18),
            45);
    }
}
