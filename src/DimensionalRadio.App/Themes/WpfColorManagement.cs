using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Wallpaper;
using Microsoft.Win32;

namespace DimensionalRadio.App.Themes;

/// <summary>
/// 主程序 WPF 位图 ICC 色彩管理：缓存当前主屏显示器色彩配置，
/// 系统未开启 HDR / ACM 时将图片转换至显示器 ICC，开启时仅将内嵌广色域源图归一到 sRGB，避免双重色彩管理。
/// </summary>
public static class WpfColorManagement
{
    private static readonly object Gate = new();
    private static readonly ColorContext SrgbContext = new(PixelFormats.Bgra32);

    private static DisplayColorProfileInfo? _cachedInfo;
    private static ColorContext? _cachedDisplayContext;
    private static bool _subscribed;

    public static bool Enabled { get; set; } = true;

    public static ColorContext? TryReadSourceColorContext(Stream stream)
    {
        if (!stream.CanSeek) return null;
        var origin = stream.Position;
        try
        {
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.None);
            return decoder.Frames.Count > 0 ? decoder.Frames[0].ColorContexts?.FirstOrDefault() : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    public static ColorContext? TryReadSourceColorContext(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        try
        {
            using var stream = File.OpenRead(filePath);
            return TryReadSourceColorContext(stream);
        }
        catch
        {
            return null;
        }
    }

    public static BitmapSource Apply(BitmapSource source, ColorContext? sourceContext = null)
    {
        if (!Enabled) return source;

        try
        {
            var (info, displayContext) = GetDisplayProfile();

            if (info.SystemColorManaged)
            {
                if (sourceContext is not null && !IsSrgbContext(sourceContext))
                {
                    var converted = new ColorConvertedBitmap(source, sourceContext, SrgbContext, PixelFormats.Bgra32);
                    converted.Freeze();
                    return converted;
                }
                return source;
            }

            if (displayContext is not null && info.HasCustomIcc)
            {
                var converted = new ColorConvertedBitmap(source, sourceContext ?? SrgbContext, displayContext, PixelFormats.Bgra32);
                converted.Freeze();
                return converted;
            }

            return source;
        }
        catch (Exception exception)
        {
            RadioLog.Warn("WPF ICC 色彩转换失败，已回退原图", exception);
            return source;
        }
    }

    private static (DisplayColorProfileInfo Info, ColorContext? DisplayContext) GetDisplayProfile()
    {
        lock (Gate)
        {
            if (!_subscribed)
            {
                _subscribed = true;
                SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            }

            if (_cachedInfo is not null)
                return (_cachedInfo, _cachedDisplayContext);

            var info = DisplayColorProfile.GetForMonitor(0);
            ColorContext? displayContext = null;
            if (!info.SystemColorManaged && info.HasCustomIcc && !string.IsNullOrWhiteSpace(info.IccProfilePath))
            {
                try
                {
                    displayContext = new ColorContext(new Uri(info.IccProfilePath, UriKind.Absolute));
                }
                catch (Exception exception)
                {
                    RadioLog.Warn($"加载显示器 ICC 文件失败：{info.IccProfilePath}", exception);
                }
            }

            _cachedInfo = info;
            _cachedDisplayContext = displayContext;
            return (info, displayContext);
        }
    }

    private static bool IsSrgbContext(ColorContext context)
    {
        var uri = context.ProfileUri;
        if (uri is null) return false;
        var name = Path.GetFileNameWithoutExtension(uri.LocalPath);
        return name.Contains("sRGB", StringComparison.OrdinalIgnoreCase);
    }

    private static void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        lock (Gate)
        {
            _cachedInfo = null;
            _cachedDisplayContext = null;
        }
    }
}
