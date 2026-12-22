using System.IO;
using System.Text.Json;
using System.Windows;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Telemetry;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App;

/// <summary>
/// GPU 异常占用保底守护器：仅在壁纸或演出实际运行时每 2 秒采样一次当前进程的 GPU 占用；
/// 连续 5 次（约 10 秒）达到 85% 以上时，先暂停壁纸与演出释放显卡，再弹窗交给用户决定下一步。
/// </summary>
internal sealed class GpuOverloadGuard : IDisposable
{
    private const double ThresholdPercent = 85.0;
    private const int ConsecutiveHitsRequired = 5;
    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HistoryWindow = TimeSpan.FromHours(24);
    private static string HistoryPath => Path.Combine(AppPaths.Root, "gpu-overload-history.json");

    private readonly RadioRuntime _runtime;
    private readonly SettingsStore _settings;
    private readonly string _appVersion;
    private readonly ShowViewModel? _show;
    private readonly ProcessGpuMonitor _monitor = new();
    private readonly SystemLoadSampler _load = new();
    private readonly Timer _timer;
    private readonly object _historyLock = new();

    private SystemLoadSnapshot _lastLoad = SystemLoadSnapshot.Empty;
    private int _consecutiveHigh;
    private volatile bool _ignored;
    private volatile bool _promptOpen;
    private volatile bool _disposed;

    public GpuOverloadGuard(
        RadioRuntime runtime,
        SettingsStore settings,
        string appVersion,
        ShowViewModel? show = null)
    {
        _runtime = runtime;
        _settings = settings;
        _appVersion = appVersion;
        _show = show;
        _timer = new Timer(_ => OnSampleTick(), null, SampleInterval, SampleInterval);
    }

    private void OnSampleTick()
    {
        if (_disposed || _ignored || _promptOpen || !_runtime.Settings.GpuOverloadGuardEnabled)
        {
            _consecutiveHigh = 0;
            return;
        }

        // 只在壁纸或歌曲演出实际运行时检测，未开启、已暂停或全屏暂停时不打扰
        var state = _runtime.State;
        var wallpaperActive = state.CurrentScene is not null && !_runtime.IsWallpaperManuallyPaused;
        var showActive = _show?.IsShowActive == true;
        if (!wallpaperActive && !showActive)
        {
            _consecutiveHigh = 0;
            return;
        }

        if (FullscreenDetector.ShouldAutoPause(_runtime.Settings, out _))
        {
            _consecutiveHigh = 0;
            return;
        }

        // CPU / 整机 GPU / 内存按同样的 2 秒节奏采样，触发时拿最近一拍上报，不做额外阻塞。
        _lastLoad = _load.Sample();

        var usage = _monitor.SamplePercent(_runtime.GetWallpaperProcessIds());
        if (usage >= ThresholdPercent)
        {
            _consecutiveHigh++;
            RadioLog.Info($"GPU 占用偏高：{usage:0.#}%（连续 {_consecutiveHigh}/{ConsecutiveHitsRequired}）");
            if (_consecutiveHigh >= ConsecutiveHitsRequired)
            {
                _consecutiveHigh = 0;
                TriggerProtection(usage);
            }
        }
        else
        {
            _consecutiveHigh = 0;
        }
    }

    private void TriggerProtection(double gpuPercent)
    {
        if (_disposed || _promptOpen) return;
        _promptOpen = true;

        var scene = _runtime.State.CurrentScene;
        var pausedWallpaper = scene is not null && !_runtime.IsWallpaperManuallyPaused;
        var showWasActive = _show?.IsShowActive == true;

        var occurrences24h = RecordOccurrence24h();
        ReportGpuOverload(gpuPercent, scene, pausedWallpaper, showWasActive, occurrences24h);

        if (pausedWallpaper) _runtime.SetWallpaperPaused(true);
        RadioLog.Warn($"检测到次元电台持续占用 GPU {gpuPercent:0.#}%（24 小时内第 {occurrences24h} 次），已暂停壁纸播放和歌曲演出");

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            _promptOpen = false;
            return;
        }

        dispatcher.BeginInvoke(async () =>
        {
            try
            {
                if (_disposed) return;

                var pausedShow = _show?.IsShowActive == true;
                if (pausedShow) _show!.SetShowPaused(true);

                var s = _runtime.Settings;
                var hasQualityEnhancement = s.EnableVsr || s.EnableIntelVsr || s.EnableRtxHdr ||
                                            s.EnableFsr || s.EnableAnime4K || s.EnableNis || s.EnableDeband;

                var choice = GpuOverloadWindow.ShowPrompt(
                    Application.Current?.MainWindow,
                    gpuPercent,
                    occurrences24h,
                    hasQualityEnhancement,
                    pausedWallpaper,
                    pausedShow);

                switch (choice)
                {
                    case GpuOverloadChoice.DisableQualityEnhancement:
                    {
                        var updated = s.Clone();
                        updated.EnableVsr = false;
                        updated.EnableIntelVsr = false;
                        updated.EnableRtxHdr = false;
                        updated.EnableFsr = false;
                        updated.EnableAnime4K = false;
                        updated.EnableNis = false;
                        updated.EnableDeband = false;
                        if (pausedWallpaper) _runtime.SetWallpaperPaused(false);
                        _runtime.UpdateSettings(updated);
                        if (pausedShow) _show!.SetShowPaused(false);
                        RadioLog.Info("GPU 保护：已关闭全部画质增强并恢复运行");
                        break;
                    }
                    case GpuOverloadChoice.CloseWallpaper:
                        await _runtime.ExitWallpaperAsync();
                        if (pausedShow) _show!.SetShowPaused(false);
                        RadioLog.Info("GPU 保护：用户选择关闭壁纸");
                        break;
                    case GpuOverloadChoice.CloseShow:
                        _show?.ExitShow();
                        if (pausedWallpaper) _runtime.SetWallpaperPaused(false);
                        RadioLog.Info("GPU 保护：用户选择关闭演出");
                        break;
                    default:
                        _ignored = true;
                        if (pausedWallpaper) _runtime.SetWallpaperPaused(false);
                        if (pausedShow) _show!.SetShowPaused(false);
                        RadioLog.Info("GPU 保护：用户选择忽略本次并恢复运行");
                        break;
                }
            }
            catch (Exception exception)
            {
                RadioLog.Warn("GPU 保护弹窗处理异常", exception);
            }
            finally
            {
                _promptOpen = false;
            }
        });
    }

    private void ReportGpuOverload(
        double gpuPercent,
        Scene? scene,
        bool wallpaperActive,
        bool showActive,
        int occurrences24h)
    {
        try
        {
            var video = wallpaperActive &&
                        scene?.ResourceType == SceneResourceType.Video &&
                        _runtime.Wallpaper is WallpaperEngine engine
                ? engine.GetVideoParameters()
                : null;

            var load = _lastLoad;
            UmamiTelemetry.TrackGpuOverload(_settings, new GpuOverloadReport
            {
                AppVersion = _appVersion,
                ProcessGpuPercent = gpuPercent,
                SystemGpuPercent = load.GpuPercent,
                CpuPercent = load.CpuPercent,
                RamPercent = load.RamPercent,
                RamUsedGb = load.RamUsedGb,
                RamTotalGb = load.RamTotalGb,
                Occurrences24h = occurrences24h,
                WallpaperName = wallpaperActive ? scene?.Name ?? string.Empty : string.Empty,
                WallpaperWork = wallpaperActive ? scene?.WorkName ?? string.Empty : string.Empty,
                VideoResolution = video is null ? string.Empty : $"{video.Width}x{video.Height}",
                VideoFps = video?.Fps ?? 0,
                VideoCodec = video?.Codec ?? string.Empty,
                VideoPixelFormat = video?.PixelFormat ?? string.Empty,
                VideoHwdec = video?.Hwdec ?? string.Empty,
                VideoBitrateMbps = video?.BitrateMbps ?? 0,
                VideoQuality = video?.Quality ?? string.Empty,
                ShowName = showActive ? _show?.ShowName ?? string.Empty : string.Empty
            });
        }
        catch (Exception exception)
        {
            RadioLog.Warn("GPU 过载统计上报失败", exception);
        }
    }

    private int RecordOccurrence24h()
    {
        lock (_historyLock)
        {
            var now = DateTimeOffset.UtcNow;
            var cutoff = now - HistoryWindow;
            var history = LoadHistoryLocked()
                .Where(ts => ts >= cutoff && ts <= now.AddMinutes(1))
                .ToList();
            history.Add(now);
            SaveHistoryLocked(history);
            return history.Count;
        }
    }

    private static List<DateTimeOffset> LoadHistoryLocked()
    {
        try
        {
            if (!File.Exists(HistoryPath)) return [];
            return JsonSerializer.Deserialize<List<DateTimeOffset>>(File.ReadAllText(HistoryPath)) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static void SaveHistoryLocked(List<DateTimeOffset> history)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            var temp = HistoryPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(history));
            File.Move(temp, HistoryPath, overwrite: true);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
        _monitor.Dispose();
        _load.Dispose();
    }
}
