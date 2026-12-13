using System.Numerics;
using System.Runtime.InteropServices;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 每帧算一包状态，所有效果共用。效果别自己去翻播放器，宿主统一喂。
/// </summary>
public readonly struct StageFrame
{
    public readonly float Time;
    public readonly float SongProgress;
    public readonly float BeatEnergy;
    public readonly float LowEnergy;
    public readonly float MidEnergy;
    public readonly float HighEnergy;
    public readonly float Intensity;
    public readonly Vector2 ViewportSize;
    public readonly Vector4 DominantColor;
    public readonly string Title;
    public readonly string Lyric;

    /// <summary>切句计数，每换一句歌词自增 1。PV 的弹入、扫过、闪光都靠比它触发。</summary>
    public readonly int LyricGeneration;

    /// <summary>当前这句已经唱了多少秒。</summary>
    public readonly float LyricAge;

    /// <summary>16 段对数频谱，0 是低频、15 是高频。没有就为 null。</summary>
    public readonly float[]? Spectrum;

    public StageFrame(float time, float songProgress, float beatEnergy, float lowEnergy, float midEnergy,
        float highEnergy, float intensity, Vector2 viewportSize, Vector4 dominantColor,
        string title = "", string lyric = "", int lyricGeneration = 0, float lyricAge = 0f,
        float[]? spectrum = null)
    {
        Time = time;
        SongProgress = songProgress;
        BeatEnergy = beatEnergy;
        LowEnergy = lowEnergy;
        MidEnergy = midEnergy;
        HighEnergy = highEnergy;
        Intensity = intensity;
        ViewportSize = viewportSize;
        DominantColor = dominantColor;
        Title = title;
        Lyric = lyric;
        LyricGeneration = lyricGeneration;
        LyricAge = lyricAge;
        Spectrum = spectrum;
    }

    public static StageFrame Empty(Vector2 viewportSize, float time) =>
        new(time, 0f, 0f, 0f, 0f, 0f, 1f, viewportSize, Vector4.Zero);

    /// <summary>有没有歌在放。没歌时特效层该收干净，别在桌面上一直飘雪。</summary>
    public bool HasSong => !string.IsNullOrEmpty(Title);
}

/// <summary>效果初始化时拿到的环境。以后要借离屏纹理也从这儿开口子。</summary>
public sealed class StageContext
{
    public IntPtr Device { get; init; }
    public IntPtr Context { get; init; }
    public int Width { get; internal set; }
    public int Height { get; internal set; }

    /// <summary>全通道共用的粒子提交器，效果只往这里 Emit，不自己建缓冲。</summary>
    internal ParticleBatch? Particles { get; init; }

    /// <summary>从原 WPF 矢量视觉烘出来的图集，贴图粒子靠它取图元。</summary>
    internal SpriteAtlas? Atlas { get; init; }
}

/// <summary>
/// 绘制期能碰的东西。混合状态只给预设，免得一个效果改完另一个画出来全乱。
/// </summary>
public sealed class StageDrawContext
{
    private readonly byte[] _screenFx = new byte[96];

    public IntPtr Device { get; init; }
    public IntPtr Context { get; init; }
    public int Width { get; internal set; }
    public int Height { get; internal set; }

    internal IntPtr PremultipliedBlend { get; init; }
    internal IntPtr AdditiveBlend { get; init; }
    internal IntPtr ScreenFxBuffer { get; init; }

    /// <summary>普通半透明，RGB 和 Alpha 都按预乘算。</summary>
    public void UsePremultiplied() => D3D11.SetBlendState(Context, PremultipliedBlend);

    /// <summary>发光叠加：RGB 直接加，Alpha 不写。粒子、光束、扫光都用这个。</summary>
    public void UseAdditiveGlow() => D3D11.SetBlendState(Context, AdditiveBlend);

    /// <summary>
    /// 全屏特效的私有参数，写 b1 并绑上。效果之间串行绘制，共用一份缓冲不会打架。
    /// 96 字节，六个 float4，留给参数化的全屏 Pass 统一排布。
    /// </summary>
    public void SetScreenFx(Vector4 a, Vector4 b, Vector4 c, Vector4 d, Vector4 e, Vector4 f)
    {
        if (ScreenFxBuffer == IntPtr.Zero) return;

        MemoryMarshal.Write(_screenFx.AsSpan(0), in a);
        MemoryMarshal.Write(_screenFx.AsSpan(16), in b);
        MemoryMarshal.Write(_screenFx.AsSpan(32), in c);
        MemoryMarshal.Write(_screenFx.AsSpan(48), in d);
        MemoryMarshal.Write(_screenFx.AsSpan(64), in e);
        MemoryMarshal.Write(_screenFx.AsSpan(80), in f);
        D3D11.UpdateConstantBuffer(Context, ScreenFxBuffer, _screenFx);
        D3D11.BindPixelConstantBuffer(Context, 1, ScreenFxBuffer);
    }

    /// <summary>全屏三角形铺一遍，顶点靠 SV_VertexID 生成。</summary>
    public void DrawFullscreen(IntPtr vertexShader, IntPtr pixelShader) =>
        D3D11.DrawFullscreen(Context, vertexShader, pixelShader, Width, Height);

    /// <summary>按顶点数直接画，不绑顶点缓冲。粒子桶走这个。</summary>
    public void DrawVertices(IntPtr vertexShader, IntPtr pixelShader, int vertexCount, int startVertex = 0) =>
        D3D11.DrawVertices(Context, vertexShader, pixelShader, vertexCount, Width, Height, startVertex);
}

/// <summary>一个演出特效。宿主管管线、清屏和提交，效果只算状态、发 DrawCall。</summary>
public interface IStageEffect : IDisposable
{
    /// <summary>这帧有没有东西要画。全是 false 时宿主清一次透明就停绘，不空转。</summary>
    bool IsActive => true;

    void OnInit(StageContext ctx);

    /// <summary>尺寸变了。只有持有跟屏幕大小绑死的私有资源的效才需要覆写。</summary>
    void OnResize(int width, int height) { }

    /// <summary>纯 CPU 逻辑，不许碰 GPU。</summary>
    void OnUpdate(float dt, in StageFrame frame);

    /// <summary>往当前绑好的目标提交绘制。只许用 StageDrawContext 给的预设状态。</summary>
    void OnDraw(StageDrawContext draw);
}
