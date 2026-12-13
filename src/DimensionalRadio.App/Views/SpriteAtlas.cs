using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DimensionalRadio.Core;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 把 WPF 的矢量视觉烘焙成一张 BGRA 图集，供 D3D 粒子通道按 UV 取样。
/// Pbgra32 和 DXGI_FORMAT_B8G8R8A8_UNORM 的字节序、预乘语义完全一致，不需要转换。
/// 烘焙在独立 STA 线程里做完，只把像素搬回来，跟宿主线程的单元状态解耦。
/// </summary>
internal sealed class SpriteAtlas : IDisposable
{
    // 图元槽位。新增形状往后加，别插队，UV 表按下标取。
    public const int WingLeft = 0;
    public const int WingRight = 1;
    public const int Stamp01 = 2;
    public const int Stamp02 = 3;
    public const int Stamp03 = 4;
    public const int SlotCount = 5;

    /// <summary>烘焙分辨率倍数。2x 超采样，采样时靠线性过滤缩回去。</summary>
    private const double BakeScale = 2.0;

    /// <summary>图元四周留的透明边，防止线性采样把隔壁图元串进来。</summary>
    private const int Padding = 4;

    private readonly Vector4[] _uv = new Vector4[SlotCount];
    private readonly IntPtr _texture;
    private readonly IntPtr _view;
    private readonly IntPtr _sampler;
    private bool _disposed;

    public IntPtr Texture => _texture;
    public IntPtr View => _view;
    public IntPtr Sampler => _sampler;

    public bool IsReady => _texture != IntPtr.Zero && _view != IntPtr.Zero && _sampler != IntPtr.Zero;

    public Vector4 Uv(int slot) => _uv[slot];

    private SpriteAtlas(IntPtr device, Baked baked)
    {
        baked.Uv.CopyTo(_uv, 0);

        _texture = D3D11.CreateTexture2D(device, baked.Width, baked.Height, baked.Pixels);
        _view = D3D11.CreateTextureView(device, _texture);
        _sampler = D3D11.CreateLinearSampler(device);

        RadioLog.Info($"图集：{baked.Width}×{baked.Height} 贴图={_texture != IntPtr.Zero} " +
                      $"视图={_view != IntPtr.Zero} 采样器={_sampler != IntPtr.Zero}");
    }

    public static SpriteAtlas? TryBake(IntPtr device)
    {
        Baked? baked = null;
        Exception? failure = null;

        // RenderTargetBitmap 要 STA。宿主不一定在单元线程上调进来，自己开一个最省事
        var thread = new Thread(() =>
        {
            try
            {
                baked = BakePixels();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        })
        {
            IsBackground = true,
            Name = "图集烘焙"
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            RadioLog.Warn("图集：烘焙失败", failure);
            return null;
        }

        if (baked is null)
        {
            RadioLog.Warn("图集：烘焙没有产物");
            return null;
        }

        try
        {
            return new SpriteAtlas(device, baked);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("图集：上传失败", exception);
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_sampler != IntPtr.Zero) Marshal.Release(_sampler);
        if (_view != IntPtr.Zero) Marshal.Release(_view);
        if (_texture != IntPtr.Zero) Marshal.Release(_texture);
    }

    // ---------------------------------------------------------------- 烘焙

    private sealed class Baked
    {
        public int Width;
        public int Height;
        public byte[] Pixels = [];
        public Vector4[] Uv = new Vector4[SlotCount];
    }

    private static Baked BakePixels()
    {
        var specs = BuildSpecs();
        var placements = new (int X, int Y, int Size)[specs.Length];

        var cursor = Padding;
        var tallest = 0;
        for (var index = 0; index < specs.Length; index++)
        {
            var px = (int)Math.Ceiling(specs[index].LogicalSize * BakeScale);
            placements[index] = (cursor, Padding, px);
            cursor += px + Padding * 2;
            tallest = Math.Max(tallest, px);
        }

        var width = cursor + Padding;
        var height = tallest + Padding * 2;
        var pixels = new byte[width * height * 4];
        var baked = new Baked { Width = width, Height = height, Pixels = pixels };

        for (var index = 0; index < specs.Length; index++)
        {
            var (x, y, size) = placements[index];
            var bitmap = Render(specs[index]);

            var stride = size * 4;
            var buffer = new byte[stride * size];
            bitmap.CopyPixels(buffer, stride, 0);

            for (var row = 0; row < size; row++)
                Buffer.BlockCopy(buffer, row * stride, pixels, ((y + row) * width + x) * 4, stride);

            baked.Uv[index] = new Vector4(
                (float)x / width,
                (float)y / height,
                (float)(x + size) / width,
                (float)(y + size) / height);
        }

        return baked;
    }

    private readonly record struct SpriteSpec(string Name, double LogicalSize, Action<DrawingContext> Draw);

    private static SpriteSpec[] BuildSpecs() =>
    [
        new("wing.left", 48, DrawWingLeft),
        new("wing.right", 48, DrawWingRight),
        new("stamp.01", 128, dc => DrawStamp(dc, "01", Color.FromRgb(0xFF, 0x2E, 0x6A))),
        new("stamp.02", 128, dc => DrawStamp(dc, "02", Color.FromRgb(0x39, 0xC5, 0xBB))),
        new("stamp.03", 128, dc => DrawStamp(dc, "03", Color.FromRgb(0xFF, 0xB2, 0x00)))
    ];

    private static BitmapSource Render(SpriteSpec spec)
    {
        var px = (int)Math.Ceiling(spec.LogicalSize * BakeScale);
        var visual = new DrawingVisual();

        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(BakeScale, BakeScale));
            spec.Draw(dc);
            dc.Pop();
        }

        var bitmap = new RenderTargetBitmap(px, px, 96 * BakeScale, 96 * BakeScale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        return bitmap;
    }

    // 路径直接搬 SongEmblemEffects 的原数据，别改控制点
    private const string LeftWingPath =
        "M 24,20 C 18,4 2,2 3,16 C 4,24 12,26 17,27 C 9,30 7,41 15,43 C 21,44 23,36 24,29 Z";

    private const string RightWingPath =
        "M 24,20 C 30,4 46,2 45,16 C 44,24 36,26 31,27 C 39,30 41,41 33,43 C 27,44 25,36 24,29 Z";

    private const string CrownPath =
        "M 0.08,0.85 L 0.02,0.28 L 0.28,0.52 L 0.50,0.10 L 0.72,0.52 L 0.98,0.28 L 0.92,0.85 Z";

    private static void DrawWingLeft(DrawingContext dc) => DrawWing(dc, LeftWingPath, true);

    private static void DrawWingRight(DrawingContext dc) => DrawWing(dc, RightWingPath, false);

    private static void DrawWing(DrawingContext dc, string path, bool withBody)
    {
        var wing = Geometry.Parse(path);
        wing.Freeze();

        var fill = new LinearGradientBrush(
            Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0xC8, 0x7D, 0xD3, 0xFC), 1);
        fill.Freeze();

        var stroke = new Pen(new SolidColorBrush(Color.FromArgb(0xD0, 0xE0, 0xF2, 0xFE)), 0.8);
        stroke.Freeze();

        dc.DrawGeometry(fill, stroke, wing);

        // 身体中线只画一片，左右都画会在重叠处叠亮
        if (!withBody) return;

        var body = new Pen(Brushes.White, 1.6)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        body.Freeze();
        dc.DrawLine(body, new Point(24, 15), new Point(24, 34));
    }

    private static void DrawStamp(DrawingContext dc, string number, Color tint)
    {
        const double size = 128;

        var plateFill = new SolidColorBrush(Color.FromArgb(0xEA, tint.R, tint.G, tint.B));
        plateFill.Freeze();
        var plate = new Rect(0, 0, size, size);
        dc.DrawRoundedRectangle(plateFill, null, plate, 12, 12);

        var outer = new Pen(new SolidColorBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF)), 2.4);
        outer.Freeze();
        dc.DrawRoundedRectangle(null, outer, plate, 12, 12);

        var innerRect = new Rect(5, 5, size - 10, size - 10);
        var inner = new Pen(new SolidColorBrush(Color.FromArgb(0xAA, 0xFF, 0xFF, 0xFF)), 1.2);
        inner.Freeze();
        dc.DrawRoundedRectangle(null, inner, innerRect, 7, 7);

        var crown = Geometry.Parse(CrownPath);
        crown.Freeze();
        var crownFill = new SolidColorBrush(Color.FromArgb(0xF0, 0xFF, 0xF5, 0xCC));
        crownFill.Freeze();

        dc.PushTransform(new TranslateTransform(size / 2 - 15, 34));
        dc.PushTransform(new ScaleTransform(30, 18));
        dc.DrawGeometry(crownFill, null, crown);
        dc.Pop();
        dc.Pop();

        var face = new Typeface(new FontFamily("Segoe UI, Consolas"), FontStyles.Normal,
            FontWeights.Black, FontStretches.Normal);
        var text = new FormattedText(number, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            face, 48, Brushes.White, 1.0);

        dc.DrawText(text, new Point((size - text.Width) / 2, 54));
    }
}
