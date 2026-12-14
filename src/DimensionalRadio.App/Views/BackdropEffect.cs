using System.Numerics;
using System.Runtime.InteropServices;

namespace DimensionalRadio.App.Views;

/// <summary>
/// GPU 合成时的底：遮桌面、玻璃底、暗角。
///
/// 层序改动前这三样画在 WPF 表面里，特效只能压在最上层；现在背景整层剥出来由这趟
/// 全屏 Pass 画，特效夹在背景和文字之间，字就压不住了。
/// Artwork 底要封面原图，D3D 这边拿不到，那种情况仍然走 WPF 背景。
/// </summary>
internal sealed class BackdropEffect : IStageEffect
{
    private const string Hlsl = """
        cbuffer GlobalFrame : register(b0)
        {
            float2 uViewportSize;
            float  uAspect;
            float  uTime;
            float  uLow;
            float  uMid;
            float  uHigh;
            float  uBeat;
            float3 uDominantRgb;
            float  uIntensity;
            float4 uSpectrum[4];
        };

        cbuffer ScreenFx : register(b1)
        {
            float4 uFx0;
            float4 uFx1;
            float4 uFx2;
            float4 uFx3;
            float4 uFx4;
            float4 uFx5;
        };

        struct FSOut
        {
            float4 pos : SV_POSITION;
            float2 uv  : TEXCOORD0;
        };

        FSOut VSMain(uint id : SV_VertexID)
        {
            float2 p = float2((id << 1) & 2, id & 2);
            FSOut o;
            o.pos = float4(p * 2.0 - 1.0, 0, 1);
            o.pos.y = -o.pos.y;
            o.uv = p;
            return o;
        }

        float4 PSBackdrop(FSOut i) : SV_TARGET
        {
            float2 uv = saturate(i.uv);

            float block = uFx0.x;
            float glass = uFx0.y;
            float bgOpacity = uFx0.z;
            float vigAmt = uFx0.w;

            float3 rgb = 0.0;
            float a = 0.0;

            // 遮桌面：先铺一块实底
            if (block > 0.5)
            {
                rgb = float3(0x0B, 0x0E, 0x16) / 255.0;
                a = 1.0;
            }

            // 玻璃底：左上到右下三段渐变，跟 WPF 那条 LinearGradientBrush 对位
            if (glass > 0.5)
            {
                float t = saturate((uv.x + uv.y) * 0.5);
                float3 c0 = float3(0x0B, 0x0E, 0x16) / 255.0;
                float3 c1 = float3(0x14, 0x1B, 0x2B) / 255.0;
                float3 c2 = float3(0x09, 0x0B, 0x12) / 255.0;
                float3 glassRgb = t < 0.52 ? lerp(c0, c1, t / 0.52) : lerp(c1, c2, (t - 0.52) / 0.48);
                float glassA = t < 0.52 ? lerp(0.949, 0.851, t / 0.52) : lerp(0.851, 0.949, (t - 0.52) / 0.48);
                glassRgb *= bgOpacity;
                glassA *= bgOpacity;
                rgb = glassRgb + rgb * (1.0 - glassA);
                a = glassA + a * (1.0 - glassA);
            }

            // 暗角：中心 (0.42, 0.46)，半径 0.9，边缘压到 0.4 黑
            float2 d = (uv - float2(0.42, 0.46)) * float2(uAspect, 1.0) / 0.9;
            float vig = saturate(length(d));
            float vigA = vig * vigAmt;
            rgb *= 1.0 - vigA;
            a = a + vigA * (1.0 - a);

            // 背景独立吃 StageOpacity（uFx1.x），不随切歌特效淡入 uIntensity 闪变
            return float4(rgb, a) * uFx1.x;
        }
        """;

    private IntPtr _vertexShader;
    private IntPtr _pixelShader;

    public bool IsActive => _pixelShader != IntPtr.Zero && (BlockDesktop || Glass);

    // 每帧由 channel 从舞台帧里灌进来
    public float StageOpacity = 1f;
    public float BackgroundOpacity = 1f;
    public bool Glass;
    public bool BlockDesktop;
    public bool Vignette;

    public void OnInit(StageContext ctx)
    {
        _vertexShader = ShaderCompiler.CompileVertex(ctx.Device, Hlsl);
        _pixelShader = ShaderCompiler.CompilePixel(ctx.Device, Hlsl, "PSBackdrop");
    }

    public void OnUpdate(float delta, in StageFrame frame) { }

    public void OnDraw(StageDrawContext draw)
    {
        if (!IsActive || _pixelShader == IntPtr.Zero) return;
        if (!BlockDesktop && !Glass) return;

        draw.UsePremultiplied();
        draw.SetScreenFx(
            new Vector4(BlockDesktop ? 1f : 0f, Glass ? 1f : 0f,
                Math.Clamp(BackgroundOpacity, 0f, 1f), Vignette ? 0.4f : 0f),
            new Vector4(Math.Clamp(StageOpacity, 0f, 1f), 0f, 0f, 0f),
            Vector4.Zero, Vector4.Zero, Vector4.Zero, Vector4.Zero);
        draw.DrawFullscreen(_vertexShader, _pixelShader);
    }

    public void Dispose()
    {
        if (_vertexShader != IntPtr.Zero) Marshal.Release(_vertexShader);
        if (_pixelShader != IntPtr.Zero) Marshal.Release(_pixelShader);
        _vertexShader = IntPtr.Zero;
        _pixelShader = IntPtr.Zero;
    }
}
