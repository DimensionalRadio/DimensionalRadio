using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Tests;

/// <summary>视频文件被清理时，按 BV 号或路径记住的壁纸偏差和播放时间要一起消失。</summary>
public class VideoMemoryCleanupTests
{
    [Fact]
    public void 偏差键对B站视频取BV号对本地视频取小写路径()
    {
        Assert.Equal("BV1abc", WallpaperOffsetKeys.For(@"C:\videos\BV1abc-123.mp4"));
        Assert.Equal("bv1abc", WallpaperOffsetKeys.For(@"C:\videos\bv1abc-123.mp4"));
        Assert.Equal(@"c:\videos\local.mp4", WallpaperOffsetKeys.For(@"C:\Videos\Local.mp4"));
        Assert.Equal(string.Empty, WallpaperOffsetKeys.BvIdOf(@"C:\videos\local.mp4"));
    }

    [Fact]
    public void 清扫返回真正删掉的文件路径()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"dr-sweep-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);

        try
        {
            var stale = Path.Combine(directory, "old.mp4");
            var bound = Path.Combine(directory, "bound.mp4");
            var fresh = Path.Combine(directory, "fresh.mp4");
            File.WriteAllBytes(stale, [1]);
            File.WriteAllBytes(bound, [2]);
            File.WriteAllBytes(fresh, [3]);

            var old = DateTime.UtcNow.AddDays(-4);
            File.SetLastWriteTimeUtc(stale, old);
            File.SetLastWriteTimeUtc(bound, old);
            File.SetLastWriteTimeUtc(fresh, DateTime.UtcNow);

            var deleted = DownloadSweeper.Clean(directory, [bound],
                new Dictionary<string, DateTime>(), TimeSpan.FromDays(3));

            Assert.Equal([stale], deleted);
            Assert.False(File.Exists(stale));
            Assert.True(File.Exists(bound));
            Assert.True(File.Exists(fresh));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void 自动清理只删B站视频不动壁纸中心视频()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"dr-sweep-bili-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);

        try
        {
            var bili = Path.Combine(directory, "BV1TESTVIDE-123.mp4");
            var catalog = Path.Combine(directory, "genshin-ayaka.mp4");
            File.WriteAllBytes(bili, [1]);
            File.WriteAllBytes(catalog, [2]);

            var old = DateTime.UtcNow.AddDays(-4);
            File.SetLastWriteTimeUtc(bili, old);
            File.SetLastWriteTimeUtc(catalog, old);

            var deleted = DownloadSweeper.Clean(directory, [],
                new Dictionary<string, DateTime>(), TimeSpan.FromDays(3), bilibiliOnly: true);

            Assert.Equal([bili], deleted);
            Assert.False(File.Exists(bili));
            Assert.True(File.Exists(catalog));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void 删除视频记忆会同时清掉偏差和播放时间()
    {
        using var database = new TestDatabase();
        var store = database.Store;
        var now = DateTimeOffset.Now;

        var bvPath = Path.Combine(Path.GetTempPath(), "videos", "BV1TEST-123.mp4");
        var localPath = Path.Combine(Path.GetTempPath(), "videos", "local.mp4");
        var keptPath = Path.Combine(Path.GetTempPath(), "videos", "kept.mp4");

        store.SaveWallpaperOffset(new WallpaperOffset(
            WallpaperOffsetKeys.For(bvPath), "BV1TEST", bvPath, 1.5, now));
        store.SaveWallpaperOffset(new WallpaperOffset(
            WallpaperOffsetKeys.For(localPath), string.Empty, localPath, -0.5, now));
        store.SaveWallpaperOffset(new WallpaperOffset(
            "BV2SEED", "BV2SEED", string.Empty, 2.0, now));
        store.SaveWallpaperOffset(new WallpaperOffset(
            WallpaperOffsetKeys.For(keptPath), string.Empty, keptPath, 0.3, now));

        store.TouchResourcePlayed(bvPath);
        store.TouchResourcePlayed(localPath);
        store.TouchResourcePlayed(keptPath);

        var removed = store.DeleteVideoMemories([bvPath, localPath]);

        Assert.Equal(4, removed);
        Assert.Null(store.GetWallpaperOffset("BV1TEST"));
        Assert.Null(store.GetWallpaperOffset(WallpaperOffsetKeys.For(localPath)));

        // 轻量包预置的 BV 记忆没有视频路径，不能因为清理别的文件被误删。
        Assert.NotNull(store.GetWallpaperOffset("BV2SEED"));
        Assert.NotNull(store.GetWallpaperOffset(WallpaperOffsetKeys.For(keptPath)));

        var usage = store.ReadResourceUsage();
        Assert.False(usage.ContainsKey(bvPath));
        Assert.False(usage.ContainsKey(localPath));
        Assert.True(usage.ContainsKey(keptPath));
    }

    [Fact]
    public void 对账会清掉文件已不存在的记忆并保留轻量包预置记忆()
    {
        using var database = new TestDatabase();
        var store = database.Store;
        var directory = Path.Combine(Path.GetTempPath(), $"dr-reconcile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);

        try
        {
            var keptBv = Path.Combine(directory, "BV1KEEP-1.mp4");
            var keptLocal = Path.Combine(directory, "local.mp4");
            var goneBv = Path.Combine(directory, "BV1GONE-1.mp4");
            var goneLocal = Path.Combine(directory, "gone.mp4");
            File.WriteAllBytes(keptBv, [1]);
            File.WriteAllBytes(keptLocal, [2]);

            var now = DateTimeOffset.Now;
            store.SaveWallpaperOffset(new WallpaperOffset(
                WallpaperOffsetKeys.For(keptBv), "BV1KEEP", keptBv, 1.0, now));
            store.SaveWallpaperOffset(new WallpaperOffset(
                WallpaperOffsetKeys.For(keptLocal), string.Empty, keptLocal, -0.5, now));
            store.SaveWallpaperOffset(new WallpaperOffset(
                WallpaperOffsetKeys.For(goneBv), "BV1GONE", goneBv, 2.0, now));
            store.SaveWallpaperOffset(new WallpaperOffset(
                WallpaperOffsetKeys.For(goneLocal), string.Empty, goneLocal, 0.5, now));
            store.SaveWallpaperOffset(new WallpaperOffset(
                "BV2SEED", "BV2SEED", string.Empty, 3.0, now));

            store.TouchResourcePlayed(keptLocal);
            store.TouchResourcePlayed(goneLocal);

            var result = store.ReconcileVideoMemories(directory);

            Assert.Equal(2, result.RemovedOffsets);
            Assert.Equal(1, result.RemovedUsage);
            Assert.Equal(0, result.RelocatedOffsets);

            Assert.NotNull(store.GetWallpaperOffset(WallpaperOffsetKeys.For(keptBv)));
            Assert.NotNull(store.GetWallpaperOffset(WallpaperOffsetKeys.For(keptLocal)));
            Assert.Null(store.GetWallpaperOffset(WallpaperOffsetKeys.For(goneBv)));
            Assert.Null(store.GetWallpaperOffset(WallpaperOffsetKeys.For(goneLocal)));

            // 空 video_path 的预置记忆是给以后下载准备的，不能因为现在没文件就删。
            Assert.NotNull(store.GetWallpaperOffset("BV2SEED"));

            var usage = store.ReadResourceUsage();
            Assert.True(usage.ContainsKey(keptLocal));
            Assert.False(usage.ContainsKey(goneLocal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void 对账会把同BV视频的偏差和播放时间跟到新路径()
    {
        using var database = new TestDatabase();
        var store = database.Store;
        var directory = Path.Combine(Path.GetTempPath(), $"dr-reconcile-move-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);

        try
        {
            var newPath = Path.Combine(directory, "BV1MOVE-9.mp4");
            var oldPath = Path.Combine(Path.GetTempPath(), $"dr-gone-{Guid.NewGuid():N}", "BV1MOVE-9.mp4");
            File.WriteAllBytes(newPath, [1]);

            store.SaveWallpaperOffset(new WallpaperOffset(
                WallpaperOffsetKeys.For(oldPath), "BV1MOVE", oldPath, 1.25, DateTimeOffset.Now));
            store.TouchResourcePlayed(oldPath);

            var result = store.ReconcileVideoMemories(directory);

            Assert.Equal(1, result.RelocatedOffsets);
            var memory = store.GetWallpaperOffset("BV1MOVE");
            Assert.NotNull(memory);
            Assert.Equal(newPath, memory.VideoPath);
            Assert.Equal(1.25, memory.OffsetSeconds);

            var usage = store.ReadResourceUsage();
            Assert.True(usage.ContainsKey(newPath));
            Assert.False(usage.ContainsKey(oldPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
