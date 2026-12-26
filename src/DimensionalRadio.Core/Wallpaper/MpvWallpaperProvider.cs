using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 壁纸后端门面：勾了几块显示器就起几份 <see cref="MpvScreenRenderer"/>，播放控制和画质设置统一扇出。
/// 进度读写只认第一块有结果的屏，校准 seek 会同时发给每一块，各屏跟着同一条时间轴走。
/// </summary>
public sealed class MpvWallpaperProvider : IWallpaperProvider, IDisposable
{
    private readonly List<MpvScreenRenderer> _screens;

    public MpvWallpaperProvider(string dllPath, IEnumerable<int> monitorIndexes)
    {
        _screens = [.. monitorIndexes.Distinct().Order().Select(index => new MpvScreenRenderer(dllPath, index))];
        if (_screens.Count == 0) _screens.Add(new MpvScreenRenderer(dllPath, 0));
        IsAvailable = _screens.All(screen => screen.IsAvailable);
    }

    public string ProviderName => "libmpv 壁纸";

    public bool IsAvailable { get; }

    public async Task SetSceneAsync(string resourcePath, SceneResourceType resourceType, CancellationToken cancellationToken = default)
    {
        // 几块屏并行切；任何一块抛错都算这次切换失败，不要半屏新半屏旧还当成功。
        await Task.WhenAll(_screens.Select(screen => screen.SetSceneAsync(resourcePath, resourceType, cancellationToken)));
    }

    public async Task SetMonitorScenesAsync(
        IReadOnlyDictionary<int, (string Path, SceneResourceType Type)> scenes,
        CancellationToken cancellationToken = default)
    {
        var tasks = new List<Task>(_screens.Count);
        foreach (var screen in _screens)
        {
            tasks.Add(scenes.TryGetValue(screen.MonitorIndex, out var entry)
                ? screen.SetSceneAsync(entry.Path, entry.Type, cancellationToken)
                : screen.CloseAsync(cancellationToken));
        }
        await Task.WhenAll(tasks);
    }

    public async Task SetPlayingAsync(bool playing, CancellationToken cancellationToken = default)
    {
        await Task.WhenAll(_screens.Select(screen => screen.SetPlayingAsync(playing, cancellationToken)));
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        await Task.WhenAll(_screens.Select(screen => screen.CloseAsync(cancellationToken)));
    }

    public double? ReadPositionSeconds()
    {
        foreach (var screen in _screens)
            if (screen.ReadPositionSeconds() is { } position)
                return position;

        return null;
    }

    public double? ReadDurationSeconds()
    {
        foreach (var screen in _screens)
            if (screen.ReadDurationSeconds() is { } duration)
                return duration;

        return null;
    }

    public bool SeekSeconds(double seconds)
    {
        var ok = true;
        foreach (var screen in _screens) ok &= screen.SeekSeconds(seconds);
        return ok;
    }

    public void UpdateQuality(MpvQualityOptions quality)
    {
        foreach (var screen in _screens) screen.UpdateQuality(quality);
    }

    public void UpdateAudio(bool enabled, double volume)
    {
        // 多屏开启壁纸声音时只让主输出屏出声，避免多路声音叠加回声。
        for (var i = 0; i < _screens.Count; i++)
            _screens[i].UpdateAudio(enabled && i == 0, volume);
    }

    public void UpdateScaleMode(WallpaperScaleMode mode)
    {
        foreach (var screen in _screens) screen.UpdateScaleMode(mode);
    }

    public void UpdateVideoLoadMode(WallpaperVideoLoadMode mode)
    {
        foreach (var screen in _screens) screen.UpdateVideoLoadMode(mode);
    }

    /// <summary>GPU 过载统计只记一份视频源参数，拿第一块有结果的屏。</summary>
    public WallpaperVideoParameters? GetVideoParameters()
    {
        foreach (var screen in _screens)
            if (screen.GetVideoParameters() is { } parameters)
                return parameters;

        return null;
    }

    public IReadOnlyList<IntPtr> GetWindowHandles()
    {
        var handles = new List<IntPtr>(_screens.Count);
        foreach (var screen in _screens)
        {
            var handle = screen.WindowHandle;
            if (handle != IntPtr.Zero) handles.Add(handle);
        }
        return handles;
    }

    public bool TryCaptureFrame(string resourcePath, string imagePath)
    {
        foreach (var screen in _screens)
            if (screen.TryCaptureFrame(resourcePath, imagePath))
                return true;

        return false;
    }

    public void Dispose()
    {
        foreach (var screen in _screens) screen.Dispose();
    }
}