using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 图片 / GIF 读取器。普通图片直接冻结成位图，多帧 GIF 按帧延迟自己合成到 WriteableBitmap 里循环播放；
/// WPF 原生 Image 只会停在 GIF 第一帧，所以帧偏移、透明和处置方式都得自己处理。
/// </summary>
internal sealed class GifPlayback : IDisposable
{
    private sealed class FrameInfo
    {
        public required BitmapFrame Frame;
        public int Left;
        public int Top;
        public int DelayMs;
        public int Disposal;
        public int PixelWidth;
        public int PixelHeight;
        public byte[]? Pixels;
    }

    private int _width;
    private int _height;
    private byte[] _canvas = [];
    private byte[]? _restoreBefore;
    private FrameInfo[] _frames = [];
    private WriteableBitmap? _bitmap;
    private DispatcherTimer? _timer;
    private int _current;

    public ImageSource Image { get; private set; } = null!;
    public bool IsAnimated => _timer is not null;

    public GifPlayback(string path)
    {
        if (string.Equals(Path.GetExtension(path), ".gif", StringComparison.OrdinalIgnoreCase) && TryLoadGif(path))
        {
            DrawFrame(0);
            _timer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(_frames[0].DelayMs)
            };
            _timer.Tick += OnTick;
            _timer.Start();
            return;
        }

        Image = LoadStatic(path);
    }

    private static BitmapImage LoadStatic(string path)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.UriSource = new Uri(path, UriKind.Absolute);
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private bool TryLoadGif(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 13 || bytes[0] != (byte)'G' || bytes[1] != (byte)'I' || bytes[2] != (byte)'F')
                return false;

            var width = BitConverter.ToUInt16(bytes, 6);
            var height = BitConverter.ToUInt16(bytes, 8);
            if (width < 1 || height < 1 || width > 4096 || height > 4096 || (long)width * height * 4 > 64L * 1024 * 1024)
                return false;

            using var stream = new MemoryStream(bytes);
            var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count <= 1) return false;
            if ((long)width * height * 4 * decoder.Frames.Count > 256L * 1024 * 1024) return false;

            var frames = new FrameInfo[decoder.Frames.Count];
            for (var index = 0; index < frames.Length; index++)
            {
                var frame = decoder.Frames[index];
                var delay = ReadMetaInt(frame, "/grctlext/Delay", 10) * 10;
                if (delay <= 0) delay = 100;
                frames[index] = new FrameInfo
                {
                    Frame = frame,
                    Left = Math.Max(0, ReadMetaInt(frame, "/imgdesc/Left", 0)),
                    Top = Math.Max(0, ReadMetaInt(frame, "/imgdesc/Top", 0)),
                    DelayMs = Math.Clamp(delay, 20, 2000),
                    Disposal = ReadMetaInt(frame, "/grctlext/Disposal", 0)
                };
            }

            _width = width;
            _height = height;
            _canvas = new byte[width * height * 4];
            _frames = frames;
            _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Pbgra32, null);
            Image = _bitmap;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int ReadMetaInt(BitmapFrame frame, string query, int fallback)
    {
        try
        {
            var value = (frame.Metadata as BitmapMetadata)?.GetQuery(query);
            return value switch
            {
                byte b => b,
                sbyte sb => sb,
                ushort us => us,
                short s => s,
                int i => i,
                uint ui => (int)ui,
                double d => (int)d,
                _ => fallback
            };
        }
        catch
        {
            return fallback;
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_frames.Length == 0) return;

        ApplyDisposal(_frames[_current]);
        var next = (_current + 1) % _frames.Length;
        DrawFrame(next);
        if (_timer is not null)
            _timer.Interval = TimeSpan.FromMilliseconds(_frames[next].DelayMs);
    }

    private void DrawFrame(int index)
    {
        var info = _frames[index];
        _current = index;
        _restoreBefore = info.Disposal == 3 ? (byte[])_canvas.Clone() : null;

        var pixels = DecodeFrame(info, out var frameWidth, out var frameHeight);
        var copyWidth = Math.Min(frameWidth, _width - info.Left);
        var copyHeight = Math.Min(frameHeight, _height - info.Top);
        if (copyWidth <= 0 || copyHeight <= 0) return;
        for (var y = 0; y < copyHeight; y++)
        {
            var sourceRow = y * frameWidth * 4;
            var targetRow = ((info.Top + y) * _width + info.Left) * 4;
            for (var x = 0; x < copyWidth; x++)
            {
                var source = sourceRow + x * 4;
                var target = targetRow + x * 4;
                var alpha = pixels[source + 3];
                if (alpha == 0) continue;
                if (alpha == 255)
                {
                    _canvas[target] = pixels[source];
                    _canvas[target + 1] = pixels[source + 1];
                    _canvas[target + 2] = pixels[source + 2];
                    _canvas[target + 3] = 255;
                    continue;
                }

                var inverse = 255 - alpha;
                _canvas[target] = (byte)Math.Min(255, pixels[source] + _canvas[target] * inverse / 255);
                _canvas[target + 1] = (byte)Math.Min(255, pixels[source + 1] + _canvas[target + 1] * inverse / 255);
                _canvas[target + 2] = (byte)Math.Min(255, pixels[source + 2] + _canvas[target + 2] * inverse / 255);
                _canvas[target + 3] = (byte)Math.Min(255, alpha + _canvas[target + 3] * inverse / 255);
            }
        }

        _bitmap?.WritePixels(new Int32Rect(0, 0, _width, _height), _canvas, _width * 4, 0);
    }

    private byte[] DecodeFrame(FrameInfo info, out int width, out int height)
    {
        if (info.Pixels is { } cached)
        {
            width = info.PixelWidth;
            height = info.PixelHeight;
            return cached;
        }

        var converted = new FormatConvertedBitmap(info.Frame, PixelFormats.Pbgra32, null, 0);
        width = converted.PixelWidth;
        height = converted.PixelHeight;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);
        info.PixelWidth = width;
        info.PixelHeight = height;
        info.Pixels = pixels;
        return pixels;
    }

    private void ApplyDisposal(FrameInfo info)
    {
        if (info.Disposal == 3 && _restoreBefore is not null)
        {
            Buffer.BlockCopy(_restoreBefore, 0, _canvas, 0, _canvas.Length);
            return;
        }

        if (info.Disposal != 2) return;

        // 背景处置：这一步占的区域清回透明，别把上一帧的残图留在底上
        var frameWidth = info.Frame.PixelWidth;
        var frameHeight = info.Frame.PixelHeight;
        var clearWidth = Math.Min(frameWidth, _width - info.Left);
        var clearHeight = Math.Min(frameHeight, _height - info.Top);
        if (clearWidth <= 0 || clearHeight <= 0) return;
        for (var y = 0; y < clearHeight; y++)
        {
            var offset = ((info.Top + y) * _width + info.Left) * 4;
            Array.Clear(_canvas, offset, clearWidth * 4);
        }
    }

    public void Dispose()
    {
        if (_timer is not null)
        {
            _timer.Stop();
            _timer.Tick -= OnTick;
            _timer = null;
        }
        _frames = [];
        _canvas = [];
        _restoreBefore = null;
        _bitmap = null;
        Image = null!;
    }
}