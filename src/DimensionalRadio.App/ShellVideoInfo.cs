using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App;

/// <summary>
/// 调用 Windows 资源管理器原生 Shell 接口读取视频缩略图与分辨率（宽×高）。
/// 零 FFmpeg / 第三方库依赖，直接复用系统解码器与缩略图缓存；建议在 STA 线程上调用。
/// </summary>
internal static class ShellVideoInfo
{
    private static readonly Guid IidShellItemImageFactory = new("BCC18B79-BA16-442F-80C4-8A59C30C463B");
    private static readonly Guid IidShellItem2 = new("7E9FB0D3-919F-4307-AB2E-9B1860310C93");

    // System.Video.FrameWidth / FrameHeight / FrameRate / EncodingBitrate / System.Media.Duration（资源管理器“详细信息”同款属性键）
    private static readonly PropertyKey PkeyVideoFrameWidth = new(new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), 3);
    private static readonly PropertyKey PkeyVideoFrameHeight = new(new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), 4);
    private static readonly PropertyKey PkeyVideoFrameRate = new(new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), 6);
    private static readonly PropertyKey PkeyVideoEncodingBitrate = new(new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), 8);
    private static readonly PropertyKey PkeyMediaDuration = new(new Guid("64440490-4C8B-11D1-8B70-080036B11A03"), 3);

    public static ImageSource? TryGetThumbnail(string filePath, int width = 240, int height = 136)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;

        // .drvid / .drweb 是私有容器，资源管理器无法出缩略图，直接读取内嵌加密/打包封面。
        if (DrVidPackager.IsDrVidFile(filePath))
        {
            try
            {
                var info = DrVidPackager.Peek(filePath);
                return DecodeEmbeddedImage(info.PreviewBytes, Math.Max(width, 480));
            }
            catch
            {
                return null;
            }
        }

        if (filePath.EndsWith(WebWallpaperPackager.FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var info = WebWallpaperPackager.Peek(filePath);
                return DecodeEmbeddedImage(info.PreviewBytes, Math.Max(width, 480));
            }
            catch
            {
                return null;
            }
        }

        IShellItemImageFactory? factory = null;
        var hBitmap = IntPtr.Zero;
        try
        {
            var hr = SHCreateItemFromParsingName(filePath, IntPtr.Zero, IidShellItemImageFactory, out var unk);
            if (hr != 0 || unk is null) return null;

            factory = (IShellItemImageFactory)unk;
            // SIIGBF_THUMBNAILONLY (0x08) | SIIGBF_BIGGERSIZEOK (0x01)：只取真实缩略图，避免返回通用文件图标。
            hr = factory.GetImage(new NativeSize(width, height), 0x09, out hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero) return null;

            var source = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (factory is not null) Marshal.ReleaseComObject(factory);
        }
    }

    public static string? TryGetResolution(string filePath) => TryGetMediaInfo(filePath).Resolution;

    public static (string? Resolution, string? Duration) TryGetMediaInfo(string filePath)
    {
        var details = TryGetMediaDetails(filePath);
        return (details.Resolution, details.Duration);
    }

    public static (string? Resolution, string? Duration, int Fps, long BitrateBps) TryGetMediaDetails(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return (null, null, 0, 0);

        if (DrVidPackager.IsDrVidFile(filePath))
        {
            try
            {
                var info = DrVidPackager.Peek(filePath);
                var res = info.Width > 0 && info.Height > 0
                    ? FormatQualityLabel((uint)info.Width, (uint)info.Height)
                    : null;
                var dur = info.DurationSeconds > 0
                    ? FormatDuration(TimeSpan.FromSeconds(info.DurationSeconds))
                    : null;
                var fps = info.Fps > 0 ? (int)Math.Round(info.Fps) : 0;
                long bitrate = 0;
                if (info.DurationSeconds > 0)
                    bitrate = (long)(new FileInfo(filePath).Length * 8.0 / info.DurationSeconds);
                return (res, dur, fps, bitrate);
            }
            catch
            {
                return (null, null, 0, 0);
            }
        }

        IShellItem2? item = null;
        try
        {
            var hr = SHCreateItemFromParsingName(filePath, IntPtr.Zero, IidShellItem2, out var unk);
            if (hr != 0 || unk is null) return (null, null, 0, 0);

            item = (IShellItem2)unk;
            string? resolution = null;
            var keyW = PkeyVideoFrameWidth;
            var keyH = PkeyVideoFrameHeight;
            if (item.GetUInt32(ref keyW, out var w) == 0 && w > 0 &&
                item.GetUInt32(ref keyH, out var h) == 0 && h > 0)
            {
                resolution = FormatQualityLabel(w, h);
            }

            string? duration = null;
            double durationSeconds = 0;
            var keyDur = PkeyMediaDuration;
            if (item.GetUInt64(ref keyDur, out var ticks100ns) == 0 && ticks100ns > 0)
            {
                var span = TimeSpan.FromTicks((long)ticks100ns);
                duration = FormatDuration(span);
                durationSeconds = span.TotalSeconds;
            }

            var fps = 0;
            var keyFps = PkeyVideoFrameRate;
            if (item.GetUInt32(ref keyFps, out var millifps) == 0 && millifps > 0)
                fps = (int)Math.Round(millifps / 1000.0);

            long bitrate = 0;
            var keyBitrate = PkeyVideoEncodingBitrate;
            if (item.GetUInt32(ref keyBitrate, out var bps) == 0 && bps > 0)
                bitrate = bps;
            else if (durationSeconds > 0)
                bitrate = (long)(new FileInfo(filePath).Length * 8.0 / durationSeconds);

            return (resolution, duration, fps, bitrate);
        }
        catch
        {
            return (null, null, 0, 0);
        }
        finally
        {
            if (item is not null) Marshal.ReleaseComObject(item);
        }
    }

    /// <summary>拼接直观的码率与高帧率信息，帮助区分同为 1080P 的普通/高码率/60fps 规格。</summary>
    public static string FormatStreamSpec(int fps, long bitrateBps)
    {
        var parts = new List<string>(2);
        if (fps >= 45) parts.Add($"{fps}fps");
        if (bitrateBps >= 1_000_000) parts.Add($"{bitrateBps / 1_000_000.0:F1} Mbps");
        else if (bitrateBps > 0) parts.Add($"{bitrateBps / 1000} kbps");
        return string.Join(" · ", parts);
    }

    private static BitmapImage? DecodeEmbeddedImage(byte[]? bytes, int decodeWidth)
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

    private static string FormatDuration(TimeSpan span) =>
        span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"mm\:ss");

    /// <summary>按视频短边像素折算为直观清晰度档位，兼容横屏与竖屏。</summary>
    private static string FormatQualityLabel(uint width, uint height)
    {
        var shortEdge = Math.Min(width, height);
        return shortEdge switch
        {
            >= 2000 => "4K",
            >= 1350 => "2K",
            >= 1000 => "1080P",
            >= 680 => "720P",
            >= 440 => "480P",
            >= 320 => "360P",
            _ => "240P"
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeSize(int cx, int cy)
    {
        public readonly int Cx = cx;
        public readonly int Cy = cy;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey(Guid fmtid, uint pid)
    {
        public Guid Fmtid = fmtid;
        public uint Pid = pid;
    }

    [ComImport]
    [Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, int flags, out IntPtr phbm);
    }

    [ComImport]
    [Guid("7E9FB0D3-919F-4307-AB2E-9B1860310C93")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem2
    {
        void BindToHandler();
        void GetParent();
        void GetDisplayName();
        void GetAttributes();
        void Compare();
        void GetPropertyStore();
        void GetPropertyStoreWithCreateObject();
        void GetPropertyStoreForKeys();
        void GetPropertyDescriptionList();
        void Update();
        void GetProperty();
        void GetCLSID();
        void GetFileTime();
        void GetInt32();
        void GetString();

        [PreserveSig]
        int GetUInt32(ref PropertyKey key, out uint value);

        [PreserveSig]
        int GetUInt64(ref PropertyKey key, out ulong value);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        IntPtr pbc,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
