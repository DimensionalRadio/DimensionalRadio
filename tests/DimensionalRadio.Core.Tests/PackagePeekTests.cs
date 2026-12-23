using DimensionalRadio.Core.Show;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.Core.Tests;

public class PackagePeekTests
{
    [Fact]
    public void 演出包可以只读出名称作者和版本()
    {
        var path = Path.Combine(Path.GetTempPath(), $"peek-{Guid.NewGuid():N}.drshow");
        try
        {
            var preset = new ShowPreset(
                "custom", "夜航", "Night", "测试说明", "#8B9CF6",
                ShowBackgroundSource.Glass, true, true, true, 1, 1);
            ShowPresetTransfer.Export(preset, path, "测试作者", "1.2.0", "夜航");

            var info = ShowPresetTransfer.Peek(path);

            Assert.Equal("夜航", info.Name);
            Assert.Equal("测试作者", info.Author);
            Assert.Equal("1.2.0", info.Version);
            Assert.Equal("测试说明", info.Description);
            Assert.NotNull(info.Scene);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void 演出包可以只读出内嵌图片()
    {
        var imagePath = Path.Combine(Path.GetTempPath(), $"peek-asset-{Guid.NewGuid():N}.png");
        var packPath = Path.Combine(Path.GetTempPath(), $"peek-{Guid.NewGuid():N}.drshow");
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        try
        {
            File.WriteAllBytes(imagePath, png);
            var scene = ShowScene.CreateDefault();
            scene.Elements.Add(new ShowSceneElement
            {
                Kind = ShowElementKind.Image,
                Name = "贴图",
                ImagePath = imagePath,
                Width = 200,
                Height = 200
            });
            var preset = new ShowPreset(
                "custom", "夜航", "Night", "测试说明", "#8B9CF6",
                ShowBackgroundSource.Glass, true, true, true, 1, 1, Scene: scene);
            ShowPresetTransfer.Export(preset, packPath, "测试作者", "1.2.0", "夜航");

            var info = ShowPresetTransfer.Peek(packPath);
            var asset = Assert.Single(info.Assets!);
            Assert.Equal(png, asset.Value.Bytes);
            Assert.Contains(info.Scene!.Elements, element =>
                element.Kind == ShowElementKind.Image &&
                element.ImagePath is not null &&
                element.ImagePath.StartsWith(ShowPresetTransfer.AssetPrefix, StringComparison.Ordinal));
        }
        finally
        {
            if (File.Exists(imagePath)) File.Delete(imagePath);
            if (File.Exists(packPath)) File.Delete(packPath);
        }
    }

    [Fact]
    public void 网页壁纸包可以只读出标题作者和版本()
    {
        var root = Path.Combine(Path.GetTempPath(), $"peek-web-{Guid.NewGuid():N}");
        var pack = Path.Combine(Path.GetTempPath(), $"peek-{Guid.NewGuid():N}.drweb");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "project.json"),
                """{"title":"测试壁纸","type":"web","file":"index.html","author":"壁纸作者","version":"2.0","preview":"preview.png"}""");
            File.WriteAllText(Path.Combine(root, "index.html"), "<html></html>");
            var preview = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
            File.WriteAllBytes(Path.Combine(root, "preview.png"), preview);
            WebWallpaperPackager.Export(root, pack);

            var info = WebWallpaperPackager.Peek(pack);

            Assert.Equal("测试壁纸", info.Title);
            Assert.Equal("壁纸作者", info.Author);
            Assert.Equal("2.0", info.Version);
            Assert.Equal(preview, info.PreviewBytes);
        }
        finally
        {
            if (File.Exists(pack)) File.Delete(pack);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
