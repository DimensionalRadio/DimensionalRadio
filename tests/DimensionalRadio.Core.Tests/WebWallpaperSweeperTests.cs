using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Tests;

/// <summary>网页壁纸自动清理只删导入登记里过期且未绑定的 WE 副本。</summary>
public class WebWallpaperSweeperTests
{
    [Fact]
    public void 只清过期未绑定的WE副本壁纸中心网页壁纸留下()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dr-web-sweep-{Guid.NewGuid():N}");
        var videoDir = Path.Combine(root, "videos");
        var webDir = Path.Combine(root, "web-wallpapers");
        Directory.CreateDirectory(videoDir);
        Directory.CreateDirectory(webDir);

        try
        {
            var staleWe = WriteProject(videoDir, "stale-we");
            var boundWe = WriteProject(videoDir, "bound-we");
            var freshWe = WriteProject(videoDir, "fresh-we");
            var localWeb = WriteProject(videoDir, "local-web");
            var catalog = WriteProject(webDir, "catalog-web");

            var old = DateTime.UtcNow.AddDays(-4);
            Stamp(staleWe, old);
            Stamp(boundWe, old);
            Stamp(localWeb, old);
            Stamp(catalog, old);

            var deleted = WebWallpaperSweeper.Clean(
                videoDir,
                [staleWe, boundWe, freshWe, catalog],
                [boundWe],
                new Dictionary<string, DateTime>(),
                TimeSpan.FromDays(3),
                webWallpapersDirectory: webDir);

            Assert.Equal([staleWe], deleted);
            Assert.False(File.Exists(staleWe));
            Assert.True(File.Exists(boundWe));
            Assert.True(File.Exists(freshWe));
            Assert.True(File.Exists(localWeb));
            Assert.True(File.Exists(catalog));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string WriteProject(string parent, string name)
    {
        var dir = Path.Combine(parent, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.html"), "<html></html>");
        File.WriteAllText(Path.Combine(dir, "project.json"),
            """
            {"type":"web","title":"demo","file":"index.html"}
            """);
        return Path.Combine(dir, "project.json");
    }

    private static void Stamp(string projectJson, DateTime utc)
    {
        File.SetLastWriteTimeUtc(projectJson, utc);
        var dir = Path.GetDirectoryName(projectJson)!;
        File.SetLastWriteTimeUtc(Path.Combine(dir, "index.html"), utc);
        Directory.SetLastWriteTimeUtc(dir, utc);
    }
}
