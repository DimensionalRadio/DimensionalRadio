using System.Numerics;
using System.Runtime.InteropServices;

namespace DimensionalRadio.App.Views;

/// <summary>整套搬过来的 PV 模板风格，一套对应一个像素入口。</summary>
internal enum StageTemplateStyle
{
    Hysteric,    // 歇斯底里之夜：放射矩形风车 + 径向暗角
    PopStripes,  // 波普：斜切彩条 + 网点棋盘
    Blueprint,   // 几何：斜线底纹 + 同心方框 + 边框
    Ruler        // 戒尺：L 形尺规 + 刻度
}

/// <summary>
/// pv-tool 那几个纯几何模板的整体搬法。文字排版留在 WPF，这里只做图形部分：
/// 每套风格一个像素入口，共用一次全屏 Pass 和一份 b1 参数，同一时刻只跑一套。
/// 原模板有实心底色，演出层铺不了不透明底，统一转成暗场发光/遮挡的语言。
/// </summary>
internal sealed class StageTemplateEffect : IStageEffect
{
    private const string Prelude = """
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
        """;

    // 放射矩形风车：只解算当前像素落在的那个扇区，别把十几个矩形全跑一遍
    private const string HystericPs = """
        float4 PSHysteric(FSOut i) : SV_TARGET
        {
            float2 uv = saturate(i.uv);
            float2 d = (uv - uFx0.xy) * float2(uAspect, 1.0);
            float r = length(d);
            float angle = atan2(d.y, d.x);

            float count = max(uFx0.z, 3.0);
            float sector = 6.2831853 / count;
            float spin = uFx0.w;

            float a = angle - spin;
            float idx = floor(a / sector + 0.5);
            float theta = idx * sector + spin;

            float2 axis = float2(cos(theta), sin(theta));
            float2 perp = float2(-axis.y, axis.x);
            float2 local = float2(dot(d, axis), dot(d, perp));

            // 内端钉死、外端参差，齐刷刷一圈太像齿轮
            float vary = 1.0 + frac(idx * 0.43) * 0.55;
            float halfLen = uFx1.y * vary;
            float centerR = uFx1.x + halfLen;
            float2 half2 = float2(halfLen, uFx1.z);
            float2 q = abs(local - float2(centerR, 0.0)) - half2;
            float dist = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0);

            float body = 1.0 - smoothstep(-0.002, 0.002, dist);

            // 沿径向从深到浅，别一块死蓝
            float grad = saturate((local.x - centerR + halfLen) / max(halfLen * 2.0, 1e-4));
            float3 fill = uFx2.rgb * (0.15 + grad * 0.85) * uFx2.w;

            float edge = 1.0 - smoothstep(0.0, max(uFx1.w, 0.0012), abs(dist));
            float3 rim = uFx3.rgb * edge * uFx3.w;

            float3 emit = fill * body + rim;

            float vig = smoothstep(0.40, 1.20, r) * uFx4.w;
            return float4(emit * uIntensity * (1.0 - vig), vig * uIntensity);
        }
        """;

    // 斜切彩条：条纹整体歪一度，三色轮换，网点与棋盘交替贴
    private const string PopStripesPs = """
        float4 PSPopStripes(FSOut i) : SV_TARGET
        {
            float2 uv = saturate(i.uv);

            // 三格一轮：颜色和纹理都按槽位走，滚动一整圈正好复原。
            // 原来颜色是 frac(idx * 0.618) 散列，scroll 归零时 idx 整体挪一格，
            // 颜色跟着换一遍，看着就是硬跳一刀。
            float cycle = 3.0;
            float x = uv.x + uv.y * uFx0.x;
            float cell = x * max(uFx0.y, 2.0) + uFx0.z * cycle;
            float idx = floor(cell);
            float local = frac(cell);
            float slot = idx - cycle * floor(idx / cycle);

            float3 col = slot < 0.5 ? uFx1.rgb : (slot < 1.5 ? uFx2.rgb : uFx3.rgb);

            // 条带之间留缝，缝本身不发光
            float gap = 0.035;
            float body = smoothstep(0.0, gap, local) * (1.0 - smoothstep(1.0 - gap, 1.0, local));

            float2 px = uv * uViewportSize;
            float2 dotCell = frac(px / 11.0) - 0.5;
            float dots = 1.0 - smoothstep(0.26, 0.36, length(dotCell));

            float2 chk = frac(px / 18.0);
            float checker = step(0.5, chk.x) * step(0.5, chk.y)
                          + step(0.5, 1.0 - chk.x) * step(0.5, 1.0 - chk.y);

            // 第三槽配棋盘、前两槽配网点，跟槽位绑死才无缝
            float tex = slot >= 1.5 ? checker * uFx4.y : dots * uFx4.x;

            // 条带上下再切一刀提亮，像海报拼贴
            float split = step(0.5, local);
            float3 band = lerp(col, col * 0.55 + 0.45, split * 0.5);

            float3 emit = band * body * (0.30 + tex * 0.55) * uFx0.w;
            return float4(emit * uIntensity, 0.0);
        }
        """;

    // 几何：斜线底纹 + 三层同心方框 + 距边细框
    private const string BlueprintPs = """
        float4 PSBlueprint(FSOut i) : SV_TARGET
        {
            float2 uv = saturate(i.uv);
            float3 emit = 0.0;

            float hatch = abs(frac((uv.x + uv.y) * uFx0.x) - 0.5) * 2.0;
            float hatchLine = 1.0 - smoothstep(0.0, max(fwidth(hatch) * 1.3, 0.10), hatch);
            emit += hatchLine * uFx0.y * uFx2.rgb * uFx2.w;

            float2 q = abs(uv - 0.5) * 2.0;
            float m = max(q.x, q.y);
            float scale = uFx1.z;
            float lw = uFx0.w;
            float box = 0.0;
            box += 1.0 - smoothstep(0.0, lw, abs(m - 0.68 * scale));
            box += 1.0 - smoothstep(0.0, lw, abs(m - 0.86 * scale));
            box += 1.0 - smoothstep(0.0, lw * 1.6, abs(m - 1.04 * scale));
            emit += saturate(box) * uFx0.z * uFx3.rgb * uFx3.w;

            float2 e = min(uv, 1.0 - uv);
            float w = max(fwidth(e.x), 0.0004);
            float frame = (1.0 - smoothstep(0.0, w * 1.6, abs(e.x - uFx1.x)))
                        + (1.0 - smoothstep(0.0, w * 1.6, abs(e.y - uFx1.x)));
            emit += saturate(frame) * uFx1.y * uFx2.rgb * uFx2.w;

            float vig = smoothstep(0.50, 1.15, length((uv - 0.5) * float2(uAspect, 1.0))) * uFx4.x;
            return float4(emit * uIntensity * (1.0 - vig), vig * uIntensity);
        }
        """;

    // 戒尺：L 形两条尺线 + 双侧刻度，主刻度每五格放长
    private const string RulerPs = """
        float4 PSRuler(FSOut i) : SV_TARGET
        {
            float2 uv = saturate(i.uv);
            float2 origin = uFx0.xy;
            float hLen = uFx0.z;
            float vLen = uFx0.w;
            float lineW = max(uFx1.z, 0.0008);

            float3 emit = 0.0;

            float onH = step(origin.x, uv.x) * step(uv.x, origin.x + hLen);
            float distH = abs(uv.y - origin.y);
            float lineH = onH * (1.0 - smoothstep(0.0, lineW, distH));

            float onV = step(origin.y - vLen, uv.y) * step(uv.y, origin.y);
            float distV = abs(uv.x - origin.x);
            float lineV = onV * (1.0 - smoothstep(0.0, lineW, distV));

            emit += (lineH + lineV) * uFx1.w * uFx2.rgb * uFx2.w;

            float px = (uv.x - origin.x) * uViewportSize.x;
            float spacing = max(uFx1.x, 2.0);
            float phase = frac(px / spacing);
            float tick = 1.0 - smoothstep(0.0, max(fwidth(phase) * 1.6, 0.08), abs(phase - 0.5) * 2.0);

            float majorPhase = frac(px / (spacing * max(uFx1.y, 2.0)));
            float isMajor = 1.0 - smoothstep(0.0, 0.05, min(majorPhase, 1.0 - majorPhase));

            float tickLen = lerp(0.008, 0.020, isMajor);
            float tickMask = onH * step(distH, tickLen) * tick;
            emit += tickMask * uFx1.w * uFx2.rgb * uFx2.w;

            float py = (origin.y - uv.y) * uViewportSize.y;
            float vphase = frac(py / spacing);
            float vtick = 1.0 - smoothstep(0.0, max(fwidth(vphase) * 1.6, 0.08), abs(vphase - 0.5) * 2.0);

            float vmajorPhase = frac(py / (spacing * max(uFx1.y, 2.0)));
            float visMajor = 1.0 - smoothstep(0.0, 0.05, min(vmajorPhase, 1.0 - vmajorPhase));

            float vtickLen = lerp(0.008, 0.020, visMajor) * uAspect;
            float vtickMask = onV * step(distV, vtickLen) * vtick;
            emit += vtickMask * uFx1.w * uFx2.rgb * uFx2.w;

            float2 od = (uv - origin) * float2(uAspect, 1.0);
            float circle = 1.0 - smoothstep(0.0, 0.0022, abs(length(od) - 0.012));
            emit += circle * uFx1.w * uFx2.rgb;

            float vig = smoothstep(0.50, 1.15, length((uv - 0.5) * float2(uAspect, 1.0))) * uFx3.x;
            return float4(emit * uIntensity * (1.0 - vig), vig * uIntensity);
        }
        """;

    private static readonly string[] Entries = ["PSHysteric", "PSPopStripes", "PSBlueprint", "PSRuler"];

    private IntPtr _vertexShader;
    private readonly IntPtr[] _shaders = new IntPtr[4];

    private StageTemplateStyle _style = StageTemplateStyle.Hysteric;
    private float _spin;
    private float _scroll;
    private float _breath;
    private float _presence;
    private bool _active = true;
    private bool _hasAccent;
    private Vector3 _accent = new(0.145f, 0.388f, 0.92f);

    private const float QuietLevel = 0.04f;

    /// <summary>
    /// 有歌就算活着。别拿能量包络当存活条件：包络是 OnUpdate 里算的，
    /// 而 OnUpdate 要先过 HasActiveEffect，这么写会在单开这一层时自己把自己锁死。
    /// </summary>
    public bool IsActive => _active;

    public void SetStyle(StageTemplateStyle style) => _style = style;

    public void OnInit(StageContext ctx)
    {
        _vertexShader = ShaderCompiler.CompileVertex(ctx.Device, Prelude);

        _shaders[(int)StageTemplateStyle.Hysteric] =
            ShaderCompiler.CompilePixel(ctx.Device, Prelude + HystericPs, Entries[0]);
        _shaders[(int)StageTemplateStyle.PopStripes] =
            ShaderCompiler.CompilePixel(ctx.Device, Prelude + PopStripesPs, Entries[1]);
        _shaders[(int)StageTemplateStyle.Blueprint] =
            ShaderCompiler.CompilePixel(ctx.Device, Prelude + BlueprintPs, Entries[2]);
        _shaders[(int)StageTemplateStyle.Ruler] =
            ShaderCompiler.CompilePixel(ctx.Device, Prelude + RulerPs, Entries[3]);
    }

    public void OnUpdate(float delta, in StageFrame frame)
    {
        _active = frame.HasSong;
        if (!_active)
        {
            _presence = 0f;
            return;
        }

        var level = Math.Clamp(frame.LowEnergy * 0.55f + frame.MidEnergy * 0.8f + frame.HighEnergy * 0.65f, 0f, 1f);
        _presence = level > _presence
            ? Math.Min(level, _presence + delta * 5f)
            : Math.Max(level, _presence - delta * 1.2f);

        _spin += delta * 0.08f;
        // 鼓点推着斜切彩条往前走，平时保持轻缓匀速滚动
        _scroll += delta * (0.14f + frame.BeatEnergy * 0.26f);
        _scroll -= MathF.Floor(_scroll);
        _breath = 1f + MathF.Sin(frame.Time * 0.5f) * 0.03f;

        var dominant = frame.DominantColor;
        var luma = dominant.X * 0.3f + dominant.Y * 0.59f + dominant.Z * 0.11f;
        _hasAccent = luma >= 0.06f;
        if (_hasAccent)
            _accent = new Vector3(dominant.X, dominant.Y, dominant.Z);
    }

    public void OnDraw(StageDrawContext draw)
    {
        if (!IsActive || _vertexShader == IntPtr.Zero) return;

        // 安静段落整层不画，1440p 上别空跑全屏 Pass
        if (_presence < QuietLevel) return;

        var shader = _shaders[(int)_style];
        if (shader == IntPtr.Zero) return;

        draw.UsePremultiplied();

        switch (_style)
        {
            case StageTemplateStyle.Hysteric:
                // 中心必须留空：加色是直接叠亮度，十几片矩形在圆心一重叠就烧成一颗蓝太阳
                draw.SetScreenFx(
                    new Vector4(0.5f, 0.48f, 12f, _spin),
                    new Vector4(0.18f, 0.22f, 0.038f, 0.0035f),
                    new Vector4(0.10f, 0.28f, 0.72f, 0.22f * _presence),
                    new Vector4(1f, 0.85f, 0.15f, 0.28f * _presence),
                    new Vector4(0f, 0f, 0.02f, 0.55f),
                    Vector4.Zero);
                break;

            case StageTemplateStyle.PopStripes:
            {
                var darkSlot = _hasAccent
                    ? _accent * 0.42f
                    : new Vector3(0.10f, 0.23f, 0.43f);
                var lightSlot = _hasAccent
                    ? Vector3.Lerp(_accent, Vector3.One, 0.18f)
                    : new Vector3(0.145f, 0.388f, 0.92f);

                draw.SetScreenFx(
                    new Vector4(0.36f, 9f, _scroll, 0.34f * _presence),
                    new Vector4(darkSlot, 1f),
                    new Vector4(lightSlot, 1f),
                    new Vector4(0.98f, 0.75f, 0.14f, 1f),
                    new Vector4(0.55f, 0.40f, 0f, 0f),
                    Vector4.Zero);
                break;
            }

            case StageTemplateStyle.Blueprint:
                draw.SetScreenFx(
                    new Vector4(62f, 0.088f, 0.22f, 0.0022f),
                    new Vector4(0.022f, 0.20f, _breath, 0f),
                    new Vector4(0.90f, 0.90f, 0.95f, 1f),
                    new Vector4(0.92f, 0.94f, 1f, 0.80f),
                    new Vector4(0.35f, 0f, 0f, 0f),
                    Vector4.Zero);
                break;

            default:
                draw.SetScreenFx(
                    new Vector4(0.12f, 0.75f, 0.85f, 0.65f),
                    new Vector4(12f, 5f, 0.0012f, 0.36f * _presence),
                    new Vector4(0.95f, 0.96f, 1f, 1f),
                    new Vector4(0.25f, 0f, 0f, 0f),
                    Vector4.Zero,
                    Vector4.Zero);
                break;
        }

        draw.DrawFullscreen(_vertexShader, shader);
    }

    public void Dispose()
    {
        if (_vertexShader != IntPtr.Zero) Marshal.Release(_vertexShader);
        _vertexShader = IntPtr.Zero;

        for (var index = 0; index < _shaders.Length; index++)
        {
            if (_shaders[index] == IntPtr.Zero) continue;
            Marshal.Release(_shaders[index]);
            _shaders[index] = IntPtr.Zero;
        }
    }
}
