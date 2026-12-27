using System.IO;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 视频列表的视口元数据加载器。只为视口附近的条目取缩略图和分辨率，
/// 离屏立刻释放缩略图并让排队任务作废；Shell 调用在后台 STA 线程上串行执行。
/// </summary>
internal sealed class VideoMetadataViewportLoader : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly HashSet<VideoItemVm> _active = [];
    private readonly Queue<Job> _queue = new();
    private readonly object _sync = new();
    private Thread? _thread;
    private bool _disposed;

    private readonly record struct Job(VideoItemVm Item, int Generation, bool LoadResolution);

    public VideoMetadataViewportLoader(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    /// <summary>UI 线程调用：把可见集合更新为 items[first..last]，离屏条目当场释放。</summary>
    public void UpdateVisibleRange(IReadOnlyList<VideoItemVm> items, int first, int last)
    {
        if (first < 0) first = 0;
        if (last >= items.Count) last = items.Count - 1;
        if (first > last)
        {
            first = 0;
            last = -1;
        }

        var next = new HashSet<VideoItemVm>();
        for (var i = first; i <= last; i++) next.Add(items[i]);

        foreach (var item in _active)
        {
            if (!next.Contains(item)) ReleaseItem(item);
        }

        _active.Clear();
        foreach (var item in next) _active.Add(item);

        if (_disposed || next.Count == 0) return;

        lock (_sync)
        {
            if (_disposed) return;

            for (var i = first; i <= last; i++)
            {
                var item = items[i];
                if (item.Thumbnail is not null && (item.IsWeb || !string.IsNullOrEmpty(item.Resolution))) continue;
                if (item.MetadataLoading || item.MetadataAttempted) continue;

                item.MetadataLoading = true;
                item.MetadataAttempted = true;
                _queue.Enqueue(new Job(item, item.MetadataGeneration,
                    string.IsNullOrEmpty(item.Resolution) || string.IsNullOrEmpty(item.StreamSpecText)));
                EnsureWorkerLocked();
            }

            if (_queue.Count > 0) Monitor.PulseAll(_sync);
        }
    }

    /// <summary>刷新列表前调用：旧条目全部作废，排队任务清空。</summary>
    public void Reset()
    {
        foreach (var item in _active) ReleaseItem(item);
        _active.Clear();

        lock (_sync) _queue.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var item in _active) ReleaseItem(item);
        _active.Clear();

        lock (_sync)
        {
            _queue.Clear();
            Monitor.PulseAll(_sync);
        }
    }

    private void EnsureWorkerLocked()
    {
        if (_thread is not null) return;

        _thread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "次元电台视频缩略图",
            Priority = ThreadPriority.BelowNormal
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    private void WorkerLoop()
    {
        while (true)
        {
            Job job;
            lock (_sync)
            {
                while (_queue.Count == 0 && !_disposed) Monitor.Wait(_sync);
                if (_disposed) return;
                job = _queue.Dequeue();
            }

            var item = job.Item;
            if (Volatile.Read(ref item.MetadataGeneration) != job.Generation) continue;

            ImageSource? thumb = null;
            string? resolution = null;
            string? duration = null;
            string? streamSpec = null;
            try
            {
                if (item.IsWeb)
                {
                    if (!string.IsNullOrEmpty(item.PreviewPath))
                        thumb = LoadBitmap(item.PreviewPath, 480);
                    else if (PackageImportConfirm.IsWebPack(item.FullPath))
                    {
                        try
                        {
                            var webInfo = WebWallpaperPackager.Peek(item.FullPath);
                            thumb = LoadBitmap(webInfo.PreviewBytes, 480);
                        }
                        catch
                        {
                        }
                    }
                }
                else if (DrVidPackager.IsDrVidFile(item.FullPath))
                {
                    try
                    {
                        var info = DrVidPackager.Peek(item.FullPath);
                        thumb = LoadBitmap(info.PreviewBytes, 480);
                        if (info.Width > 0 && info.Height > 0)
                            resolution = $"{info.Width}×{info.Height}";
                        if (info.DurationSeconds > 0)
                        {
                            var span = TimeSpan.FromSeconds(info.DurationSeconds);
                            duration = span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"mm\:ss");
                        }
                    }
                    catch
                    {
                    }
                }
                else
                {
                    if (item.FirstSceneId is { } sceneId)
                    {
                        var sceneThumb = Path.Combine(AppPaths.ThumbnailDirectory, $"scene-{sceneId}.jpg");
                        if (File.Exists(sceneThumb)) thumb = LoadBitmap(sceneThumb);
                    }

                    thumb ??= ShellVideoInfo.TryGetThumbnail(item.FullPath);
                    if (job.LoadResolution || string.IsNullOrEmpty(item.Duration) || string.IsNullOrEmpty(item.StreamSpecText))
                    {
                        var info = ShellVideoInfo.TryGetMediaDetails(item.FullPath);
                        resolution = info.Resolution;
                        duration = info.Duration;
                        streamSpec = ShellVideoInfo.FormatStreamSpec(info.Fps, info.BitrateBps);
                    }
                }
            }
            catch (Exception exception)
            {
                RadioLog.Warn($"读取视频缩略图失败：{item.FileName}", exception);
            }

            // 离屏或刷新后这一代已作废，结果直接丢，不往 UI 线程送。
            if (Volatile.Read(ref item.MetadataGeneration) != job.Generation) continue;
            if (_dispatcher.HasShutdownStarted) return;

            var thumbResult = thumb;
            var resolutionResult = resolution;
            var durationResult = duration;
            var streamSpecResult = streamSpec;
            _dispatcher.BeginInvoke(new Action(() =>
                ApplyResult(item, job.Generation, thumbResult, resolutionResult, durationResult, streamSpecResult)));
        }
    }

    private void ApplyResult(VideoItemVm item, int generation, ImageSource? thumb, string? resolution, string? duration, string? streamSpec)
    {
        if (_disposed) return;
        if (Volatile.Read(ref item.MetadataGeneration) != generation) return;

        item.MetadataLoading = false;
        if (thumb is not null) item.Thumbnail = thumb;
        if (!string.IsNullOrEmpty(resolution)) item.Resolution = resolution;
        if (!string.IsNullOrEmpty(duration)) item.Duration = duration;
        if (!string.IsNullOrEmpty(streamSpec)) item.StreamSpecText = streamSpec;
    }

    private static void ReleaseItem(VideoItemVm item)
    {
        Interlocked.Increment(ref item.MetadataGeneration);
        item.MetadataLoading = false;
        item.MetadataAttempted = false;
        if (item.Thumbnail is not null) item.Thumbnail = null;
    }

    private static BitmapImage? LoadBitmap(byte[]? bytes, int decodeWidth = 480)
    {
        if (bytes is null || bytes.Length == 0) return null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapImage? LoadBitmap(string path, int decodeWidth = 240)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
