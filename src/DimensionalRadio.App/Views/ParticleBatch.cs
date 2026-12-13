using System.Numerics;
using System.Runtime.InteropServices;
using DimensionalRadio.Core;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 一个粒子在 GPU 上的布局，64 字节，16 对齐。
/// Color 的 W 用来区分混合桶：1 走预乘，0 走加色。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GpuParticle
{
    public Vector2 Position;   // 屏幕像素坐标，左上原点
    public float Size;         // 半径，像素
    public float Rotation;     // 弧度
    public Vector4 Color;      // 线性色，W 在 Emit 时被桶覆写
    public float Shape;        // 0 圆点 1 六角 2 光条 3 花瓣 4 圆环 5 星芒 6 方块 7 菱形 8 心 9 八边环 10 图集贴图
    public float Param0;       // 拉伸比 / 压扁比 / 环宽
    public float Fade;         // 0..1
    public float Param1;       // 柔化度 / 张角
    public Vector4 Padding;    // Shape=10 时放图集 UVRect（u0,v0,u1,v1）
}

/// <summary>
/// 全通道共用的一份粒子提交器。特效只负责 Emit，宿主帧末统一 Flush。
/// 半透明主体和纯发光层分两个桶，最多两次 DrawCall。
/// </summary>
internal sealed class ParticleBatch : IDisposable
{
    public const int Capacity = 4096;
    private const int Half = Capacity / 2;
    private const int Stride = 64;

    private readonly IntPtr _buffer;
    private readonly IntPtr _view;
    private readonly IntPtr _vertexShader;
    private readonly IntPtr _pixelShader;
    private readonly SpriteAtlas? _atlas;
    private readonly byte[] _upload = new byte[Capacity * Stride];
    private readonly GpuParticle[] _premul = new GpuParticle[Half];
    private readonly GpuParticle[] _additive = new GpuParticle[Half];

    private int _premulCount;
    private int _additiveCount;
    private bool _probed;
    private bool _disposed;

    public ParticleBatch(IntPtr device, SpriteAtlas? atlas = null)
    {
        _atlas = atlas;
        _buffer = D3D11.CreateStructuredBuffer(device, Stride, Capacity);
        _view = D3D11.CreateStructuredBufferView(device, _buffer, Capacity);
        _vertexShader = ShaderCompiler.CompileVertex(device, Hlsl);
        _pixelShader = ShaderCompiler.CompilePixel(device, Hlsl);

        RadioLog.Info($"粒子批：缓冲={_buffer != IntPtr.Zero} 视图={_view != IntPtr.Zero} " +
                      $"VS={_vertexShader != IntPtr.Zero} PS={_pixelShader != IntPtr.Zero} " +
                      $"结构={Marshal.SizeOf<GpuParticle>()} 图集={_atlas?.IsReady == true}");
    }

    public bool IsReady => _buffer != IntPtr.Zero && _view != IntPtr.Zero &&
                           _vertexShader != IntPtr.Zero && _pixelShader != IntPtr.Zero;

    /// <summary>每帧开头清桶。</summary>
    public void Begin()
    {
        _premulCount = 0;
        _additiveCount = 0;
    }

    /// <summary>半透明主体，按预乘 Alpha 混。</summary>
    public void EmitPremul(in GpuParticle particle)
    {
        if (_premulCount >= Half) return;
        var copy = particle;
        copy.Color.W = 1f;
        _premul[_premulCount++] = copy;
    }

    /// <summary>纯发光，RGB 直接相加。</summary>
    public void EmitAdditive(in GpuParticle particle)
    {
        if (_additiveCount >= Half) return;
        var copy = particle;
        copy.Color.W = 0f;
        _additive[_additiveCount++] = copy;
    }

    /// <summary>半透明主体，采样图集贴图。uv 来自 SpriteAtlas.Uv(slot)。</summary>
    public void EmitPremulSprite(in GpuParticle particle, Vector4 uv)
    {
        if (_premulCount >= Half) return;
        var copy = particle;
        copy.Color.W = 1f;
        copy.Shape = 10f;
        copy.Padding = uv;
        _premul[_premulCount++] = copy;
    }

    /// <summary>发光桶里的贴图粒子，比如星星、光晕贴片。</summary>
    public void EmitAdditiveSprite(in GpuParticle particle, Vector4 uv)
    {
        if (_additiveCount >= Half) return;
        var copy = particle;
        copy.Color.W = 0f;
        copy.Shape = 10f;
        copy.Padding = uv;
        _additive[_additiveCount++] = copy;
    }

    /// <summary>帧末统一提交，先半透明后加色，两次 DrawCall。</summary>
    public void Flush(StageDrawContext draw)
    {
        if (_disposed || !IsReady) return;

        var total = _premulCount + _additiveCount;
        if (total == 0) return;

        MemoryMarshal.AsBytes(_premul.AsSpan(0, _premulCount)).CopyTo(_upload);

        if (_additiveCount > 0)
            MemoryMarshal.AsBytes(_additive.AsSpan(0, _additiveCount))
                .CopyTo(_upload.AsSpan(_premulCount * Stride));

        if (!D3D11.UpdateBuffer(draw.Context, _buffer, _upload, total * Stride))
        {
            if (!_probed) { _probed = true; RadioLog.Warn("粒子批：上传失败"); }
            return;
        }

        if (!_probed)
        {
            _probed = true;
            RadioLog.Info($"粒子批首绘：预乘={_premulCount} 加色={_additiveCount} " +
                          $"视口={draw.Width}×{draw.Height}");
        }

        D3D11.BindVertexResource(draw.Context, _view);

        // 图集常驻 t1 / s0，这一帧有没有 sprite 都绑着，省一次分支
        if (_atlas is not null && _atlas.IsReady)
        {
            D3D11.SetPixelResource(draw.Context, 1, _atlas.View);
            D3D11.SetPixelSampler(draw.Context, 0, _atlas.Sampler);
        }

        if (_premulCount > 0)
        {
            draw.UsePremultiplied();
            draw.DrawVertices(_vertexShader, _pixelShader, _premulCount * 6);
        }

        if (_additiveCount > 0)
        {
            draw.UseAdditiveGlow();
            draw.DrawVertices(_vertexShader, _pixelShader, _additiveCount * 6, _premulCount * 6);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_vertexShader != IntPtr.Zero) Marshal.Release(_vertexShader);
        if (_pixelShader != IntPtr.Zero) Marshal.Release(_pixelShader);
        if (_view != IntPtr.Zero) Marshal.Release(_view);
        if (_buffer != IntPtr.Zero) Marshal.Release(_buffer);
    }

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
        };

        struct GpuParticle
        {
            float2 Position;
            float  Size;
            float  Rotation;
            float4 Color;
            float  Shape;
            float  Param0;
            float  Fade;
            float  Param1;
            float4 Padding;
        };

        StructuredBuffer<GpuParticle> gParticles : register(t0);
        Texture2D gAtlas : register(t1);
        SamplerState gAtlasSampler : register(s0);

        struct VSOut
        {
            float4 pos     : SV_POSITION;
            float2 uv      : TEXCOORD0;
            float4 color   : TEXCOORD2;
            float3 meta    : TEXCOORD3;   // x 形状, y 参数0, z 参数1
            float4 atlasUv : TEXCOORD4;   // 图集 UVRect，只要 shape=10
            float  fade    : TEXCOORD5;
        };

        VSOut VSMain(uint id : SV_VertexID)
        {
            uint index = id / 6;
            uint corner = id % 6;

            GpuParticle p = gParticles[index];

            float x = (corner == 0 || corner == 1 || corner == 3) ? -1.0 : 1.0;
            float y = (corner == 0 || corner == 3 || corner == 5) ? -1.0 : 1.0;
            float2 c = float2(x, y);

            // 坐标只能这么写：先把 p.Position 转成 NDC，再把按视口折算好的偏移加上去。
            // 换成「先加像素、再统一除以视口」会把 c.y 的符号翻一次，四边形镜像成逆时针，
            // 撞上默认的背面剔除，顶点和 DrawCall 全对却整片被剔掉。
            float2 ndc = p.Position / uViewportSize * 2.0 - 1.0;
            ndc.y = -ndc.y;

            // Size 是基准边长，Param0 拉横、Param1 拉竖。谱带柱靠这两个压成细长条
            float2 local = c * p.Size * float2(1.0 + p.Param0, 1.0 + p.Param1);

            float s = sin(p.Rotation);
            float co = cos(p.Rotation);
            float2 rotated = float2(local.x * co - local.y * s, local.x * s + local.y * co);

            float2 extent = float2(rotated.x / uViewportSize.x * 2.0,
                                   rotated.y / uViewportSize.y * 2.0);

            VSOut o;
            o.pos = float4(ndc + extent, 0, 1);
            o.uv = c;
            o.color = p.Color;
            o.meta = float3(p.Shape, p.Param0, p.Param1);
            o.atlasUv = p.Padding;
            o.fade = p.Fade * uIntensity;
            return o;
        }

        float4 PSMain(VSOut i) : SV_TARGET
        {
            float2 uv = i.uv;
            float radius = length(uv);
            float shape = i.meta.x;
            float param0 = i.meta.y;

            if (shape > 9.5)
            {
                // 图集贴图：WPF 烘焙出来就是预乘 BGRA，这里只乘 tint 和淡出
                float2 auv = lerp(i.atlasUv.xy, i.atlasUv.zw, uv * 0.5 + 0.5);
                float4 tex = gAtlas.Sample(gAtlasSampler, auv);
                return float4(tex.rgb * i.color.rgb * i.fade, tex.a * i.fade);
            }

            float alpha;

            if (shape < 0.5)
            {
                // 柔光圆点
                float edge = fwidth(radius) * 1.2;
                alpha = 1.0 - smoothstep(1.0 - edge - 0.05, 1.0, radius);
                alpha *= alpha;
            }
            else if (shape < 1.5)
            {
                // 六角冰晶：三条辐条 + 中心柔光
                float angle = atan2(uv.y, uv.x);
                float spokes = abs(cos(angle * 3.0));
                float dist = abs(radius * spokes * 3.0);
                float width = max(fwidth(dist) * 1.2, 0.025);
                float stroke = 1.0 - smoothstep(0.0, width, dist);
                float falloff = 1.0 - smoothstep(0.55, 1.0, radius);
                float core = saturate(1.0 - radius);
                alpha = max(stroke * falloff, core * core * 0.35);
            }
            else if (shape < 2.5)
            {
                // 速度拉伸光条：+x 是头，-x 拖尾渐隐。长宽比走 Param0/Param1，这里不碰
                float taper = saturate(1.0 - (uv.x * 0.5 + 0.5) * 0.9);
                float body = 1.0 - smoothstep(0.0, max(fwidth(uv.y) * 3.0, 0.06), abs(uv.y));
                alpha = body * taper;
                alpha *= alpha;
            }
            else if (shape < 3.5)
            {
                // 花瓣：椭圆压扁，一端收尖
                float2 q = uv;
                q.y /= max(param0, 0.25);
                float body = 1.0 - smoothstep(0.7, 1.0, length(q));
                float tip = smoothstep(-1.0, 0.6, uv.x);
                alpha = body * tip;
                alpha *= alpha;
            }
            else if (shape < 4.5)
            {
                // 空心圆环，param0 是线宽
                float w = max(param0, 0.02);
                float edge = max(fwidth(radius) * 1.2, 0.02);
                alpha = 1.0 - smoothstep(0.0, edge, abs(radius - (1.0 - w)));
            }
            else if (shape < 5.5)
            {
                // 四角星芒
                float2 q = abs(uv);
                float beams = max(1.0 - smoothstep(0.0, 0.09, q.x),
                                  1.0 - smoothstep(0.0, 0.09, q.y));
                float falloff = 1.0 - smoothstep(0.0, 1.0, radius);
                alpha = beams * falloff;
                alpha *= alpha;
            }
            else if (shape < 6.5)
            {
                // 方块，带一点圆角，像素块的描边感靠这个撑住
                float2 q = abs(uv) - 0.82;
                float d = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - 0.14;
                alpha = 1.0 - smoothstep(0.0, max(fwidth(d) * 1.5, 0.02), d);
            }
            else if (shape < 7.5)
            {
                // 菱形：曼哈顿距离的等值线
                float d = abs(uv.x) + abs(uv.y) - 0.98;
                alpha = 1.0 - smoothstep(0.0, max(fwidth(d) * 1.5, 0.03), d);
            }
            else if (shape < 8.5)
            {
                // 心形隐式场 (x^2+y^2-a)^3 - x^2*y^3 < 0，尖角朝下
                float2 q = float2(uv.x, -uv.y) * 1.32;
                float a = q.x * q.x + q.y * q.y - 0.40;
                float d = a * a * a - q.x * q.x * q.y * q.y * q.y;
                alpha = 1.0 - smoothstep(0.0, max(fwidth(d) * 6.0, 0.02), d);
            }
            else
            {
                // 八边形环，param0 是线宽。AT 力场、时钟刻度都用这个
                float2 q = abs(uv);
                float oct = max(max(q.x, q.y), (q.x + q.y) * 0.7071);
                float w = max(param0, 0.02);
                float edge = max(fwidth(oct) * 1.2, 0.02);
                alpha = 1.0 - smoothstep(0.0, edge, abs(oct - (1.0 - w)));
            }

            return float4(i.color.rgb * alpha * i.fade, i.color.a * alpha * i.fade);
        }
        """;
}
