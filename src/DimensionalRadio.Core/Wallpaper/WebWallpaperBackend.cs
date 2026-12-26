using System.Text.Json;
using System.Text.Json.Nodes;
using DimensionalRadio.Core.Lighting;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 多屏网页壁纸后端：每块勾选的显示器各起一个 WebView2 渲染器，
/// 统一转发播放状态，并把频谱和媒体信息喂给注册了监听的 Wallpaper Engine 页面。
/// </summary>
internal sealed class WebWallpaperBackend : IDisposable
{
    private static readonly string[] MediaKinds = ["status", "properties", "thumbnail", "playback", "timeline"];

    private readonly List<WebScreenRenderer> _screens;
    private readonly DesktopMouseForwarder _mouseForwarder;
    private readonly CancellationTokenSource _audioLoopCancel = new();
    private readonly object _mediaGate = new();
    private readonly object _propertyGate = new();
    private readonly Dictionary<string, string> _lastPayloads = new(StringComparer.Ordinal);

    private JsonObject? _properties;
    private WebScreenRenderer? _mouseTarget;
    private WebScreenRenderer? _dragTarget;
    private volatile string? _currentPath;

    private WallpaperSpectrumReader? _spectrumReader;
    private WallpaperMediaState? _media;
    private WallpaperLyricsState? _lyrics;
    private IReadOnlyList<WallpaperLyricLine>? _lastLyricLines;
    private IReadOnlyList<WallpaperLyricWord>? _lastLyricWordsRef;
    private object[] _lastLyricWordsJson = Array.Empty<object>();
    private string? _lastLyricsLinesPayload;
    private string? _lastLyricsPayload;
    private byte[]? _lastArtwork;
    private string? _thumbnailPayload;
    private bool _pageWantsMedia;
    private bool _mediaTakeoverNotified;
    private volatile bool _playing = true;
    private volatile bool _lightingEnabled;
    private bool _disposed;

    /// <summary>网页壁纸页面注册了媒体监听，并且当前确实有媒体信息可喂给它。</summary>
    public event Action? MediaTakenOver;

    /// <summary>页面请求回写属性，参数是当前网页资源路径和页面发来的键值表。</summary>
    public event Action<string, JsonObject>? PropertyUpdateRequested;

    /// <summary>页面推上来的一帧灯效。</summary>
    public event Action<WebLedFrame>? LedFrameRequested;

    /// <summary>页面经 window.cue 发来的请求。</summary>
    public event Action<WebCueRequest>? CueRequested;

    /// <summary>网页壁纸是否订阅了实时歌词（任意屏幕调用 dradio.onLyrics 时为 true）。</summary>
    public event Action<bool>? LyricsSubscriptionChanged;

    /// <summary>当前是否有任意屏幕已订阅实时歌词。</summary>
    public bool HasLyricsSubscriber => _screens.Any(screen => screen.WantsMedia("lyrics"));

    /// <summary>网页壁纸发起的双向播控指令。</summary>
    public event Action<WebPlaybackCommand>? PlaybackCommandRequested;

    /// <summary>网页壁纸发起的系统文件选择请求。</summary>
    public event Action<WebPickFileRequest>? PickFileRequested;

    /// <summary>网页壁纸引擎运行异常（stage, errorType, message, webViewVersion）。</summary>
    public event Action<string, string, string, string>? EngineErrorOccurred;

    public WebWallpaperBackend(IEnumerable<int> monitorIndexes)
    {
        var indexes = monitorIndexes.Distinct().Order().ToList();
        if (indexes.Count == 0) indexes.Add(0);

        _screens = [.. indexes.Select(index => new WebScreenRenderer(index))];
        foreach (var screen in _screens)
        {
            screen.ListenerActivated += OnListenerActivated;
            screen.EngineErrorOccurred += (stage, errorType, message, webViewVersion) =>
                EngineErrorOccurred?.Invoke(stage, errorType, message, webViewVersion);
            screen.PropertyUpdateRequested += OnScreenPropertyUpdate;
            screen.LedFrameRequested += OnScreenLedFrame;
            screen.CueRequested += OnScreenCueRequest;
            screen.PlaybackCommandRequested += cmd => PlaybackCommandRequested?.Invoke(cmd);
            screen.PickFileRequested += req => PickFileRequested?.Invoke(req);
        }

        _mouseForwarder = new DesktopMouseForwarder(OnDesktopMouse);
        _ = Task.Run(() => AudioLoopAsync(_audioLoopCancel.Token));
    }

    public string ProviderName => "WebView2 网页壁纸";

    public bool IsAvailable => _screens.Count > 0 && _screens.All(screen => screen.IsAvailable);

    /// <summary>收集所有活跃 WebView2 浏览器主进程及其子进程（含 GPU 进程）的 PID。</summary>
    public IReadOnlyList<int> GetBrowserProcessTreeIds()
    {
        var roots = new HashSet<int>();
        foreach (var screen in _screens)
        {
            var pid = screen.BrowserProcessId;
            if (pid > 0) roots.Add(pid);
        }
        if (roots.Count == 0) return [];

        return ExpandProcessTree(roots);
    }

    private static List<int> ExpandProcessTree(HashSet<int> roots)
    {
        var children = new Dictionary<int, List<int>>();
        var snapshot = CreateToolhelp32Snapshot(0x00000002 /* TH32CS_SNAPPROCESS */, 0);
        if (snapshot != IntPtr.Zero && snapshot != new IntPtr(-1))
        {
            try
            {
                var entry = new ProcessEntry32 { DwSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<ProcessEntry32>() };
                if (Process32FirstW(snapshot, ref entry))
                {
                    do
                    {
                        var pid = unchecked((int)entry.Th32ProcessID);
                        var parentPid = unchecked((int)entry.Th32ParentProcessID);
                        if (!children.TryGetValue(parentPid, out var list))
                        {
                            list = [];
                            children[parentPid] = list;
                        }
                        list.Add(pid);
                    } while (Process32NextW(snapshot, ref entry));
                }
            }
            finally
            {
                CloseHandle(snapshot);
            }
        }

        var result = new List<int>(roots);
        var queue = new Queue<int>(roots);
        var visited = new HashSet<int>(roots);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!children.TryGetValue(current, out var list)) continue;
            foreach (var child in list)
            {
                if (!visited.Add(child)) continue;
                result.Add(child);
                queue.Enqueue(child);
            }
        }
        return result;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint DwSize;
        public uint CntUsage;
        public uint Th32ProcessID;
        public IntPtr Th32DefaultHeapID;
        public uint Th32ModuleID;
        public uint CntThreads;
        public uint Th32ParentProcessID;
        public int PcPriClassBase;
        public uint DwFlags;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 260)]
        public string SzExeFile;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public async Task SetSceneAsync(string resourcePath, CancellationToken cancellationToken = default)
    {
        _mouseForwarder.SetEnabled(false);
        _mouseTarget = null;
        _dragTarget = null;
        lock (_mediaGate)
        {
            _lastLyricLines = null;
            _lastLyricsLinesPayload = null;
            _lastLyricsPayload = null;
            _pageWantsMedia = false;
            _mediaTakeoverNotified = false;
        }
        LyricsSubscriptionChanged?.Invoke(false);

        JsonObject? properties;
        lock (_propertyGate) properties = _properties?.DeepClone() as JsonObject;
        _currentPath = resourcePath;
        try
        {
            await Task.WhenAll(_screens.Select(screen => screen.SetSceneAsync(resourcePath, properties, cancellationToken)));
        }
        catch
        {
            _currentPath = null;
            throw;
        }
        _mouseForwarder.SetEnabled(true);
    }

    public async Task SetMonitorScenesAsync(
        IReadOnlyDictionary<int, string> pathsByMonitor,
        CancellationToken cancellationToken = default)
    {
        _mouseForwarder.SetEnabled(false);
        _mouseTarget = null;
        _dragTarget = null;
        lock (_mediaGate)
        {
            _lastLyricLines = null;
            _lastLyricsLinesPayload = null;
            _lastLyricsPayload = null;
            _pageWantsMedia = false;
            _mediaTakeoverNotified = false;
        }
        LyricsSubscriptionChanged?.Invoke(false);

        JsonObject? properties;
        lock (_propertyGate) properties = _properties?.DeepClone() as JsonObject;
        _currentPath = pathsByMonitor.Values.FirstOrDefault();
        try
        {
            var tasks = new List<Task>(_screens.Count);
            foreach (var screen in _screens)
            {
                tasks.Add(pathsByMonitor.TryGetValue(screen.MonitorIndex, out var path)
                    ? screen.SetSceneAsync(path, properties, cancellationToken)
                    : screen.CloseAsync(cancellationToken));
            }
            await Task.WhenAll(tasks);
        }
        catch
        {
            _currentPath = null;
            throw;
        }
        _mouseForwarder.SetEnabled(pathsByMonitor.Count > 0);
    }

    private void OnScreenPropertyUpdate(JsonObject values)
    {
        var path = _currentPath;
        if (_disposed || string.IsNullOrWhiteSpace(path)) return;
        PropertyUpdateRequested?.Invoke(path, values);
    }

    private void OnScreenLedFrame(WebLedFrame frame)
    {
        if (_disposed) return;
        LedFrameRequested?.Invoke(frame);
    }

    private void OnScreenCueRequest(WebCueRequest request)
    {
        if (_disposed) return;
        CueRequested?.Invoke(request);
    }

    public void SetLightingEnabled(bool enabled)
    {
        if (_disposed || _lightingEnabled == enabled) return;
        _lightingEnabled = enabled;
        foreach (var screen in _screens) screen.SetLightingEnabled(enabled);
    }

    public void PushCueResult(string json)
    {
        if (_disposed) return;
        foreach (var screen in _screens) screen.PushWebMessage(json);
    }

    public void SendPickFileResult(int requestId, WebPickedFile? file)
    {
        if (_disposed) return;
        var payload = JsonSerializer.Serialize(new
        {
            kind = "pickFileResult",
            requestId,
            file = file is null ? null : new { url = file.Url, name = file.Name, kind = file.Kind }
        });
        foreach (var screen in _screens) screen.PushRawMessage(payload);
    }

    private void OnDesktopMouse(DesktopMouseAction action, int x, int y, int delta)
    {
        if (_disposed) return;

        WebScreenRenderer? target = null;
        foreach (var screen in _screens)
        {
            if (!screen.ContainsPoint(x, y)) continue;
            target = screen;
            break;
        }

        if (action == DesktopMouseAction.Leave)
        {
            if (_dragTarget is not null || _mouseTarget is null) return;
            _mouseTarget.ForwardMouseLeave();
            _mouseTarget = null;
            return;
        }

        if (action == DesktopMouseAction.Wheel)
        {
            if (_dragTarget is not null) return;
            target?.ForwardMouse(action, x, y, delta);
            return;
        }

        if (action == DesktopMouseAction.LeftDown)
        {
            if (target is null) return;
            if (!ReferenceEquals(target, _mouseTarget))
            {
                _mouseTarget?.ForwardMouseLeave();
                _mouseTarget = target;
            }
            _dragTarget = target;
            target.ForwardMouse(action, x, y, 0);
            return;
        }

        if (action == DesktopMouseAction.LeftUp)
        {
            // 用按下时的显示器收尾，拖动中鼠标滑出桌面或换屏也不会把网页卡在按住状态。
            var upTarget = _dragTarget ?? _mouseTarget ?? target;
            _dragTarget = null;
            _mouseTarget = null;
            upTarget?.ForwardMouse(action, x, y, 0);
            return;
        }

        if (_dragTarget is not null)
        {
            _dragTarget.ForwardMouse(action, x, y, 0);
            return;
        }

        if (!ReferenceEquals(target, _mouseTarget))
        {
            _mouseTarget?.ForwardMouseLeave();
            _mouseTarget = target;
        }

        target?.ForwardMouse(action, x, y, 0);
    }

    /// <summary>
    /// 记下当前生效的属性表，并推给已经加载好的页面。
    /// changedKey 为空时推整张表（切场景/恢复默认），否则只推改的那一条。
    /// </summary>
    public void SetProperties(JsonObject? properties, string? changedKey = null)
    {
        if (_disposed) return;

        JsonObject data;
        lock (_propertyGate)
        {
            _properties = properties?.DeepClone() as JsonObject;
            if (changedKey is not null && properties?[changedKey] is { } changed)
                data = new JsonObject { [changedKey] = changed.DeepClone() };
            else
                data = properties?.DeepClone() as JsonObject ?? [];
        }

        var payload = JsonSerializer.Serialize(new { kind = "properties", data });
        foreach (var screen in _screens) screen.PushWebProperties(payload);
    }

    public async Task SetPlayingAsync(bool playing, CancellationToken cancellationToken = default)
    {
        _playing = playing;
        await Task.WhenAll(_screens.Select(screen => screen.SetPlayingAsync(playing, cancellationToken)));
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        _mouseForwarder.SetEnabled(false);
        _mouseTarget = null;
        _dragTarget = null;
        _currentPath = null;
        lock (_mediaGate)
        {
            _lastLyricLines = null;
            _lastLyricsLinesPayload = null;
            _lastLyricsPayload = null;
            _pageWantsMedia = false;
            _mediaTakeoverNotified = false;
        }
        LyricsSubscriptionChanged?.Invoke(false);

        await Task.WhenAll(_screens.Select(screen => screen.CloseAsync(cancellationToken)));
    }

    public void SetSpectrumReader(WallpaperSpectrumReader? reader) => Volatile.Write(ref _spectrumReader, reader);

    public void UpdateAudio(bool enabled, double volume)
    {
        // 多屏开启壁纸声音时只让主输出屏出声，避免多路声音叠加回声。
        for (var i = 0; i < _screens.Count; i++)
            _screens[i].UpdateAudio(enabled && i == 0, volume);
    }

    public void UpdateMedia(WallpaperMediaState? media)
    {
        if (_disposed) return;
        bool takenOver;
        lock (_mediaGate)
        {
            _media = media;
            PushMediaLocked();
            takenOver = MarkMediaTakenOverLocked();
        }

        if (takenOver) MediaTakenOver?.Invoke();
    }

    public void UpdateLyrics(WallpaperLyricsState? lyrics)
    {
        if (_disposed) return;
        lock (_mediaGate)
        {
            _lyrics = lyrics;
            PushLyricsLocked(forceLines: false);
        }
    }

    private void PushLyricsLocked(bool forceLines)
    {
        if (!_screens.Any(screen => screen.WantsMedia("lyrics"))) return;

        var lyrics = _lyrics;
        var lines = lyrics?.Lines;
        if (forceLines || !ReferenceEquals(_lastLyricLines, lines) || _lastLyricsLinesPayload is null)
        {
            _lastLyricLines = lines;
            var lineItems = lines is null
                ? Array.Empty<object>()
                : lines.Select(line => (object)new
                {
                    time = Math.Round(Math.Max(0, line.TimeSeconds), 3),
                    text = line.Text ?? string.Empty,
                    translation = line.Translation ?? string.Empty,
                    romanization = line.Romanization ?? string.Empty
                }).ToArray();
            _lastLyricsLinesPayload = JsonSerializer.Serialize(new { kind = "lyricsLines", lines = lineItems });
            foreach (var screen in _screens) screen.PushMessage(_lastLyricsLinesPayload, "lyrics");
        }

        var words = lyrics?.Words;
        if (!ReferenceEquals(_lastLyricWordsRef, words))
        {
            _lastLyricWordsRef = words;
            _lastLyricWordsJson = words is { Count: > 0 }
                ? words.Select(word => (object)new
                {
                    start = Math.Round(Math.Max(0, word.StartSeconds), 3),
                    duration = Math.Round(Math.Max(0, word.DurationSeconds), 3),
                    text = word.Text ?? string.Empty
                }).ToArray()
                : Array.Empty<object>();
        }

        var payload = JsonSerializer.Serialize(new
        {
            kind = "lyrics",
            data = new
            {
                hasLyrics = lyrics?.HasLyrics == true,
                playing = lyrics?.Playing == true,
                text = lyrics?.Text ?? string.Empty,
                translation = lyrics?.Translation ?? string.Empty,
                romanization = lyrics?.Romanization ?? string.Empty,
                lineElapsed = Math.Round(Math.Max(0, lyrics?.LineElapsed ?? 0), 3),
                lineDuration = Math.Round(Math.Max(0, lyrics?.LineDuration ?? 0), 3),
                position = Math.Round(Math.Max(0, lyrics?.PositionSeconds ?? 0), 3),
                activeIndex = lyrics?.ActiveIndex ?? -1,
                words = _lastLyricWordsJson
            }
        });

        if (payload == _lastLyricsPayload) return;
        _lastLyricsPayload = payload;
        foreach (var screen in _screens) screen.PushMessage(payload, "lyrics");
    }

    private void OnListenerActivated(string kind)
    {
        if (_disposed || kind == "audio") return;
        if (kind == "lyrics")
        {
            lock (_mediaGate)
            {
                _lastLyricsPayload = null;
                PushLyricsLocked(forceLines: true);
            }
            LyricsSubscriptionChanged?.Invoke(true);
            return;
        }
        bool takenOver;
        lock (_mediaGate)
        {
            _pageWantsMedia = true;
            // 页面晚注册监听时把对应通道的旧快照作废，强制补发一次当前值。
            _lastPayloads.Remove(kind);
            PushMediaLocked();
            takenOver = MarkMediaTakenOverLocked();
        }

        if (takenOver) MediaTakenOver?.Invoke();
    }

    private bool MarkMediaTakenOverLocked()
    {
        if (_mediaTakeoverNotified || !_pageWantsMedia || _media is not { Enabled: true }) return false;
        _mediaTakeoverNotified = true;
        return true;
    }

    private void PushMediaLocked()
    {
        var media = _media;
        foreach (var kind in MediaKinds)
        {
            var payload = BuildPayload(kind, media);
            if (_lastPayloads.TryGetValue(kind, out var previous) && previous == payload) continue;

            _lastPayloads[kind] = payload;
            foreach (var screen in _screens) screen.PushMessage(payload, kind);
        }
    }

    private string BuildPayload(string kind, WallpaperMediaState? media)
    {
        if (kind == "thumbnail")
        {
            if (ReferenceEquals(_lastArtwork, media?.Artwork) && _thumbnailPayload is not null)
                return _thumbnailPayload;

            var thumbnail = BuildThumbnail(media?.Artwork);
            var payload = JsonSerializer.Serialize(new { kind = "media", media = kind, data = thumbnail });
            _lastArtwork = media?.Artwork;
            _thumbnailPayload = payload;
            return payload;
        }

        object data = kind switch
        {
            "status" => new { enabled = media?.Enabled == true },
            "properties" => new
            {
                title = media?.Title ?? string.Empty,
                artist = media?.Artist ?? string.Empty,
                subTitle = string.Empty,
                albumTitle = media?.Album ?? string.Empty,
                albumArtist = media?.AlbumArtist ?? string.Empty,
                genres = string.Empty,
                contentType = string.Empty,
                workName = media?.WorkName ?? string.Empty,
                workKind = media?.WorkKind ?? string.Empty
            },
            "playback" => new
            {
                state = media is null || !media.Enabled ? 0 : media.IsPlaying ? 1 : 2,
                canSeek = media?.CanSeek == true,
                canSeekBackward = media?.CanSeekBackward == true
            },
            "timeline" => new
            {
                position = Math.Round(Math.Max(0, media?.PositionSeconds ?? 0), 3),
                duration = Math.Round(Math.Max(0, media?.DurationSeconds ?? 0), 3),
                positionMs = (long)Math.Max(0, Math.Round((media?.PositionSeconds ?? 0) * 1000.0)),
                durationMs = (long)Math.Max(0, Math.Round((media?.DurationSeconds ?? 0) * 1000.0))
            },
            _ => new { }
        };

        return JsonSerializer.Serialize(new { kind = "media", media = kind, data });
    }

    private static object BuildThumbnail(byte[]? artwork)
    {
        if (artwork is null || artwork.Length == 0) return EmptyThumbnail();

        var mime = artwork.Length >= 12 &&
                   artwork[0] == 0x52 && artwork[1] == 0x49 && artwork[2] == 0x46 && artwork[3] == 0x46 &&
                   artwork[8] == 0x57 && artwork[9] == 0x45 && artwork[10] == 0x42 && artwork[11] == 0x50
            ? "image/webp"
            : artwork.Length >= 4 && artwork[0] == 0x89 && artwork[1] == 0x50 && artwork[2] == 0x4E && artwork[3] == 0x47
                ? "image/png"
                : artwork.Length >= 3 && artwork[0] == 0x47 && artwork[1] == 0x49 && artwork[2] == 0x46
                    ? "image/gif"
                    : "image/jpeg";
        var palette = ExtractThumbnailPalette(artwork);
        return new
        {
            thumbnail = $"data:{mime};base64,{Convert.ToBase64String(artwork)}",
            primaryColor = palette.Primary,
            secondaryColor = palette.Secondary,
            tertiaryColor = palette.Tertiary,
            textColor = palette.Text,
            highContrastColor = palette.HighContrast
        };
    }

    private readonly record struct ThumbnailPalette(
        string Primary,
        string Secondary,
        string Tertiary,
        string Text,
        string HighContrast);

    /// <summary>
    /// 从封面字节流里用 WinRT BitmapDecoder 缩到 ≤48px，通过 4-bit 量化 RGB 直方图提取前 3 个主色。
    /// 不依赖 WPF，Core 可直接调用；解码失败时退回默认深色主题色。
    /// </summary>
    private static ThumbnailPalette ExtractThumbnailPalette(byte[] artwork)
    {
        try
        {
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            using (var writer = new Windows.Storage.Streams.DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(artwork);
                writer.StoreAsync().AsTask().GetAwaiter().GetResult();
                writer.FlushAsync().AsTask().GetAwaiter().GetResult();
                writer.DetachStream();
            }

            stream.Seek(0);
            var decoder = Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream).AsTask().GetAwaiter().GetResult();
            var srcW = decoder.PixelWidth;
            var srcH = decoder.PixelHeight;
            if (srcW == 0 || srcH == 0) return DefaultPalette();

            const uint maxSide = 48;
            var scale = Math.Min(1.0, (double)maxSide / Math.Max(srcW, srcH));
            var outW = Math.Max(1u, (uint)Math.Round(srcW * scale));
            var outH = Math.Max(1u, (uint)Math.Round(srcH * scale));

            var transform = new Windows.Graphics.Imaging.BitmapTransform
            {
                ScaledWidth = outW,
                ScaledHeight = outH,
                InterpolationMode = Windows.Graphics.Imaging.BitmapInterpolationMode.Linear
            };

            var pixelData = decoder.GetPixelDataAsync(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Straight,
                transform,
                Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
                Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage)
                .AsTask().GetAwaiter().GetResult();

            var bytes = pixelData.DetachPixelData();
            return ComputePaletteFromBgra(bytes);
        }
        catch
        {
            return DefaultPalette();
        }
    }

    private static ThumbnailPalette ComputePaletteFromBgra(byte[] bgra)
    {
        const int bins = 16;
        var histogram = new double[bins * bins * bins];
        double sumR = 0, sumG = 0, sumB = 0;
        int count = 0;

        for (var i = 0; i + 3 < bgra.Length; i += 4)
        {
            var a = bgra[i + 3];
            if (a < 128) continue;

            var b = bgra[i];
            var g = bgra[i + 1];
            var r = bgra[i + 2];

            sumR += r;
            sumG += g;
            sumB += b;
            count++;

            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            var chroma = max - min;
            if (max < 24 || (min > 235 && chroma < 20)) continue;

            var weight = 1.0 + (chroma * chroma) / 255.0;
            var ri = r >> 4;
            var gi = g >> 4;
            var bi = b >> 4;
            histogram[(ri * bins + gi) * bins + bi] += weight;
        }

        if (count == 0) return DefaultPalette();

        var ranked = new List<(int R, int G, int B, double Weight)>(32);
        for (var ri = 0; ri < bins; ri++)
        {
            for (var gi = 0; gi < bins; gi++)
            {
                for (var bi = 0; bi < bins; bi++)
                {
                    var w = histogram[(ri * bins + gi) * bins + bi];
                    if (w <= 0) continue;
                    ranked.Add((ri * 16 + 8, gi * 16 + 8, bi * 16 + 8, w));
                }
            }
        }

        ranked.Sort((x, y) => y.Weight.CompareTo(x.Weight));

        var avgR = (int)Math.Clamp(Math.Round(sumR / count), 0, 255);
        var avgG = (int)Math.Clamp(Math.Round(sumG / count), 0, 255);
        var avgB = (int)Math.Clamp(Math.Round(sumB / count), 0, 255);

        var picked = new List<(int R, int G, int B)>(3);
        foreach (var candidate in ranked)
        {
            if (picked.Count == 0 || picked.All(p => ColorDistanceSq(p, (candidate.R, candidate.G, candidate.B)) > 48 * 48))
            {
                picked.Add((candidate.R, candidate.G, candidate.B));
                if (picked.Count >= 3) break;
            }
        }

        (int R, int G, int B) primary = picked.Count > 0 ? picked[0] : (avgR, avgG, avgB);
        var secondary = picked.Count > 1 ? picked[1] : LiftColor(primary, 0.25);
        var tertiary = picked.Count > 2 ? picked[2] : LiftColor(primary, -0.2);

        var luminance = 0.299 * primary.R + 0.587 * primary.G + 0.114 * primary.B;
        var textColor = luminance > 150 ? "#111111" : "#FFFFFF";
        var highContrast = ToHex(LiftColor(primary, luminance > 150 ? -0.35 : 0.45));

        return new ThumbnailPalette(ToHex(primary), ToHex(secondary), ToHex(tertiary), textColor, highContrast);
    }

    private static int ColorDistanceSq((int R, int G, int B) a, (int R, int G, int B) b)
    {
        var dr = a.R - b.R;
        var dg = a.G - b.G;
        var db = a.B - b.B;
        return dr * dr + dg * dg + db * db;
    }

    private static (int R, int G, int B) LiftColor((int R, int G, int B) c, double amount)
    {
        if (amount >= 0)
        {
            return (
                (int)Math.Clamp(Math.Round(c.R + (255 - c.R) * amount), 0, 255),
                (int)Math.Clamp(Math.Round(c.G + (255 - c.G) * amount), 0, 255),
                (int)Math.Clamp(Math.Round(c.B + (255 - c.B) * amount), 0, 255));
        }
        var factor = 1.0 + amount;
        return (
            (int)Math.Clamp(Math.Round(c.R * factor), 0, 255),
            (int)Math.Clamp(Math.Round(c.G * factor), 0, 255),
            (int)Math.Clamp(Math.Round(c.B * factor), 0, 255));
    }

    private static string ToHex((int R, int G, int B) c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private static ThumbnailPalette DefaultPalette() => new("#5BA6FF", "#8C6BFF", "#38BDF8", "#FFFFFF", "#DCEBFF");

    private static object EmptyThumbnail() => new
    {
        thumbnail = "",
        primaryColor = "#000000",
        secondaryColor = "#000000",
        tertiaryColor = "#000000",
        textColor = "#FFFFFF",
        highContrastColor = "#FFFFFF"
    };

    private async Task AudioLoopAsync(CancellationToken token)
    {
        var raw = new float[64];
        var values = new double[128];

        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(33, token);
                if (_disposed || !_playing) continue;

                var wantsAudio = false;
                foreach (var screen in _screens)
                {
                    if (screen.WantsAudio)
                    {
                        wantsAudio = true;
                        break;
                    }
                }
                if (!wantsAudio) continue;

                Array.Clear(values);
                var reader = Volatile.Read(ref _spectrumReader);
                if (reader is not null && reader(raw))
                {
                    for (var index = 0; index < raw.Length; index++)
                    {
                        var level = Math.Clamp(raw[index], 0f, 1f);
                        values[index] = level;
                        values[raw.Length + index] = level;
                    }
                }

                var json = JsonSerializer.Serialize(new { kind = "audio", data = values });
                foreach (var screen in _screens)
                    if (screen.WantsAudio) screen.PushMessage(json, "audio");
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出。
        }
    }

    public IReadOnlyList<IntPtr> GetWindowHandles()
    {
        if (_disposed) return [];
        var handles = new List<IntPtr>(_screens.Count);
        foreach (var screen in _screens)
        {
            var handle = screen.WindowHandle;
            if (handle != IntPtr.Zero) handles.Add(handle);
        }
        return handles;
    }

    /// <summary>抓当前网页画面存成图，首页拿去当场景预览；优先第一块屏。</summary>
    public bool TryCaptureFrame(string resourcePath, string imagePath)
    {
        if (_disposed) return false;
        foreach (var screen in _screens)
        {
            if (screen.TryCapture(resourcePath, imagePath)) return true;
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _audioLoopCancel.Cancel();
        _mouseForwarder.Dispose();
        _mouseTarget = null;
        _dragTarget = null;

        _currentPath = null;
        foreach (var screen in _screens)
        {
            screen.ListenerActivated -= OnListenerActivated;
            screen.PropertyUpdateRequested -= OnScreenPropertyUpdate;
            screen.LedFrameRequested -= OnScreenLedFrame;
            screen.CueRequested -= OnScreenCueRequest;
            screen.Dispose();
        }

        _audioLoopCancel.Dispose();
    }
}