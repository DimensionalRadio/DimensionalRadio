using System.Numerics;
using System.Runtime.InteropServices;

namespace DimensionalRadio.App.Views;

/// <summary>带编排的整场演出，不是单块图形。</summary>
internal enum PvShowStyle
{
    HoloScope,   // 全息：发光大环 + 目标刻度 + 顶部光斑
    CrimeScene   // 警戒线：黄黑警戒带横移 + 网点 + 重暗角
}

/// <summary>
/// pv-tool 里那几个能整场跑的模板，搬成带编排的演出：
/// 慢包络管基础亮度，鼓点推行进脉冲，切句触发刻度转头和扫光。
/// 两套各一个像素入口，共用一趟全屏 Pass。
/// </summary>
internal sealed class PvShowEffect : IStageEffect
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

        // 全息：主环和刻度归 WPF 画（和封面同一个 Grid，绝不偏心），这里只留光斑和切句扩散
        float4 PSHolo(FSOut i) : SV_TARGET
        {
            float2 uv = saturate(i.uv);
            float2 d = (uv - uFx0.xy) * float2(uAspect, 1.0);
            float r = length(d);

            // 顶部光斑，像幕布上方打下来的一束
            float2 spot = (uv - float2(0.5, uFx4.z)) * float2(uAspect, 1.0);
            float spotMask = exp(-dot(spot, spot) * 22.0) * uFx4.y;

            // 切句：从中心往外扩散的一道亮环，半径由 uFx1.y 给出
            float pulse = 1.0 - smoothstep(0.0, 0.022, abs(r - uFx1.y));
            float pulseFade = uFx1.y < 0.005 ? 0.0 : saturate(1.0 - uFx1.y / 0.95);

            float3 emit = uFx3.rgb * spotMask
                        + uFx3.rgb * pulse * pulseFade * 0.55;

            float vig = smoothstep(0.38, 1.05, r) * uFx3.w;
            return float4(emit * uIntensity * (1.0 - vig), vig * uIntensity);
        }

        // 警戒线：黄黑带横扫，带内斜纹，切句时一道白扫描线纵穿全屏
        float4 PSCrime(FSOut i) : SV_TARGET
        {
            float2 uv = saturate(i.uv);

            // 带子整体斜着走，按 x 方向切段
            float skew = uFx0.z;
            float x = uv.x + uv.y * skew;
            float band = (x + uFx0.x) * max(uFx0.y, 1.0);
            float idx = floor(band);
            float local = frac(band);

            // 每条带子只占一段，剩下的空着透桌面。
            // 边缘按像素宽做 AA：硬 step 在带子移动时会把边抖成锯齿，越慢越明显。
            float bandH = uFx0.w;
            float aa = max(fwidth(local), 0.0004) * 1.2;
            float body = smoothstep(0.0, aa, local) * (1.0 - smoothstep(bandH - aa, bandH, local));

            // 带子里的黑斜纹，靠黄底反衬，黑的地方不发光；34 的密度不 AA 会闪
            float hatch = frac((x - uv.y * 0.6) * 34.0);
            float hAA = max(fwidth(hatch), 0.0006) * 1.2;
            float blackStripe = smoothstep(0.5 - hAA, 0.5 + hAA, hatch);

            float3 tape = lerp(uFx2.rgb, float3(0.015, 0.015, 0.015), blackStripe * 0.92) * body;

            // 两条边缘描一道亮线，带子才立得住；线宽跟着像素走，细过一像素会闪
            float lineW = max(0.0022, aa);
            float edge = (1.0 - smoothstep(0.0, lineW, local))
                       + (1.0 - smoothstep(0.0, lineW, abs(local - bandH)));
            tape += uFx2.rgb * saturate(edge) * body * 0.6;

            // 网点底纹，鼓点一胀一缩
            float2 dotCell = frac(uv * uViewportSize / 9.0) - 0.5;
            float dots = 1.0 - smoothstep(0.20, 0.30, length(dotCell));
            float3 grid = uFx2.rgb * dots * uFx1.w * (0.10 + uFx1.x * 0.15);

            // 切句：一条水平亮线从上往下扫
            float sweep = 1.0 - smoothstep(0.0, 0.028, abs(uv.y - uFx1.y));
            float3 flash = uFx2.rgb * sweep * uFx1.z;

            float3 emit = tape * uFx1.z + grid + flash;

            float vig = smoothstep(0.30, 1.02, length((uv - 0.5) * float2(uAspect, 1.0)));
            float vigAmt = vig * uFx3.x;
            return float4(emit * uIntensity * (1.0 - vigAmt), vigAmt * uIntensity);
        }
        """;

    private IntPtr _vertexShader;
    private IntPtr _holoShader;
    private IntPtr _crimeShader;

    private PvShowStyle _style = PvShowStyle.HoloScope;

    private float _presence;
    private float _beatPop;
    private float _lyricPop;
    private float _tickAngle;
    private float _pulseRadius = 0.95f;
    private float _bandOffset;
    private float _sweepY = -1f;
    private float _lastBeat = -99f;
    private int _lastGeneration;
    private bool _active = true;

    private const float QuietLevel = 0.04f;

    // 光斑和切句环的颜色，跟封面主色走；没主色时退回这套紫
    private Vector4 _accent = new(0.78f, 0.62f, 0.98f, 1f);

    public bool IsActive => _active;

    public void SetStyle(PvShowStyle style) => _style = style;

    public void OnInit(StageContext ctx)
    {
        _vertexShader = ShaderCompiler.CompileVertex(ctx.Device, Hlsl);
        _holoShader = ShaderCompiler.CompilePixel(ctx.Device, Hlsl, "PSHolo");
        _crimeShader = ShaderCompiler.CompilePixel(ctx.Device, Hlsl, "PSCrime");
    }

    public void OnUpdate(float delta, in StageFrame frame)
    {
        _active = frame.HasSong;
        if (!_active)
        {
            _presence = 0f;
            _beatPop = 0f;
            _lyricPop = 0f;
            return;
        }

        // 基础亮度走慢包络，掉得比涨得慢，安静段落自然沉下去
        var level = Math.Clamp(frame.LowEnergy * 0.55f + frame.MidEnergy * 0.8f + frame.HighEnergy * 0.65f, 0f, 1f);
        _presence = level > _presence
            ? Math.Min(level, _presence + delta * 5f)
            : Math.Max(level, _presence - delta * 1.2f);

        var dominant = frame.DominantColor;
        var luma = dominant.X * 0.3f + dominant.Y * 0.59f + dominant.Z * 0.11f;
        _accent = luma < 0.06f
            ? new Vector4(0.78f, 0.62f, 0.98f, 1f)
            : Lift(new Vector4(dominant.X, dominant.Y, dominant.Z, 1f), 0.35f);

        // 鼓点：环胀一下、带子突进一截
        if (frame.BeatEnergy > 0.50f && frame.Time - _lastBeat > 0.45f)
        {
            _lastBeat = frame.Time;
            _beatPop = 1f;
        }

        _beatPop = Math.Max(0f, _beatPop - delta * 3.2f);

        // 切句：刻度转一格、扩散环从头推、警戒带扫光重新走
        if (frame.LyricGeneration != _lastGeneration)
        {
            _lastGeneration = frame.LyricGeneration;
            _lyricPop = 1f;
            _tickAngle += 0.2617994f;   // 十二格，一句一转
            _pulseRadius = 0f;

            // 上一道还在屏里就别打断，等它自己走完再开下一道。
            // 硬归零会让扫到半路的线凭空跳回顶端
            if (_sweepY < 0f) _sweepY = 0f;
        }

        _lyricPop = Math.Max(0f, _lyricPop - delta * 1.1f);
        _pulseRadius = Math.Min(0.95f, _pulseRadius + delta * 0.85f);

        if (_sweepY >= 0f)
        {
            _sweepY += delta * 0.75f;
            if (_sweepY > 1.6f) _sweepY = -1f;
        }

        // 带子匀速爬，鼓点推一截。加速别给太大，一脚踹出去看着断档
        _bandOffset += delta * (0.06f + _beatPop * 0.12f);
        _bandOffset -= MathF.Floor(_bandOffset);
    }

    public void OnDraw(StageDrawContext draw)
    {
        if (!IsActive || _vertexShader == IntPtr.Zero) return;
        if (_presence < QuietLevel) return;

        draw.UsePremultiplied();

        if (_style == PvShowStyle.HoloScope)
        {
            if (_holoShader == IntPtr.Zero) return;

            draw.SetScreenFx(
                new Vector4(0.5f, 0.356f, 0.235f, 0.028f),
                new Vector4(_beatPop, _pulseRadius, _tickAngle, _lyricPop),
                new Vector4(0.30f, 0.42f, 0.95f, 1f),
                new Vector4(_accent.X, _accent.Y, _accent.Z, 0.72f),
                new Vector4(0.4f * _presence, 0.22f, 0.06f, 0.80f),
                Vector4.Zero);
            draw.DrawFullscreen(_vertexShader, _holoShader);
            return;
        }

        if (_crimeShader == IntPtr.Zero) return;

        draw.SetScreenFx(
            new Vector4(_bandOffset, 6f, 0.32f, 0.52f),
            new Vector4(_beatPop, _sweepY < 0f ? 2f : _sweepY, 0.34f * _presence, 0.22f),
            new Vector4(0.98f, 0.78f, 0.02f, 1f),
            new Vector4(0.72f, 0f, 0f, 0f),
            Vector4.Zero,
            Vector4.Zero);
        draw.DrawFullscreen(_vertexShader, _crimeShader);
    }

    public void Dispose()
    {
        if (_vertexShader != IntPtr.Zero) Marshal.Release(_vertexShader);
        if (_holoShader != IntPtr.Zero) Marshal.Release(_holoShader);
        if (_crimeShader != IntPtr.Zero) Marshal.Release(_crimeShader);
        _vertexShader = IntPtr.Zero;
        _holoShader = IntPtr.Zero;
        _crimeShader = IntPtr.Zero;
    }

    /// <summary>往白色方向提一截，封面色再暗也能当光用。</summary>
    private static Vector4 Lift(Vector4 color, float amount) => new(
        color.X + (1f - color.X) * amount,
        color.Y + (1f - color.Y) * amount,
        color.Z + (1f - color.Z) * amount,
        1f);
}
