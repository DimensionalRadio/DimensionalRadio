using System.Numerics;
using System.Runtime.InteropServices;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 全屏叠加层能开哪些子模块。
/// </summary>
[Flags]
internal enum PvOverlayModules
{
    None = 0,
    HudFrame = 1 << 0,     // 四角 L 形机能框，切句弹入
    SpeedLines = 1 << 1,   // 漫画放射速度线，高潮切入
    ScanLines = 1 << 2,    // 细横向扫描线
    Shockwave = 1 << 3,    // 鼓点径向冲击波
    EdgeGlow = 1 << 4,     // 低频呼吸的边缘晕光
    Sweep = 1 << 5,        // 斜向扫光，切句定时各扫一次
    Ticks = 1 << 6,        // 顶部节拍刻度尺
    Letterbox = 1 << 7,    // 电影黑边
    Spectrum = 1 << 8,     // 底部十六根实时频谱柱
    PerspectiveGrid = 1 << 9,  // 合成波透视地面网格，低频呼吸
    Halftone = 1 << 10,        // 波普网点底纹，鼓点胀缩
    Vignette = 1 << 11         // 四角压暗，走 alpha 遮挡
}

/// <summary>
/// 参数化的单 Pass 全屏叠加层。所有模块在一个 PS 里按强度开关。
/// 输出走预乘：普通像素给 (rgb, 0) 就是纯加色，黑边给 (0,0,0,a) 就是纯遮挡，
/// 一个 Pass 通吃两种语义，不用为黑边多铺一遍全屏三角形。
/// 切句类动效（框体弹入、扫光、闪光）统一对比 StageFrame.LyricGeneration 触发。
/// </summary>
internal sealed class PvOverlayEffect : IStageEffect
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
            float4 uSpectrum[4];   // 16 段对数频谱，x/y/z/w 依次往下排
        };

        cbuffer ScreenFx : register(b1)
        {
            float4 uFx0;   // 冲击波半径 / 环宽 / 冲击能量 / 扫光位置
            float4 uFx1;   // 速度线强度 / 线数 / 框体强度 / 刻度强度
            float4 uFx2;   // 边缘光强度 / 扫光能量 / 扫描线强度 / 黑边高度
            float4 uFx3;   // 切句闪光 / 扫描线偏移 / 频谱强度 / 暗角强度
            float4 uFx4;   // 透视网格强度 / 放射密度 / 滚动偏移 / 地平线高度
            float4 uFx5;   // 网点强度 / 网点密度 / 点径倍率 / 备用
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

        // 频谱是按索引取，单独揪出来，别塞进主流程干扰分支
        float BandAt(int index)
        {
            index = clamp(index, 0, 15);
            return uSpectrum[index >> 2][index & 3];
        }

        float4 PSOverlay(FSOut i) : SV_TARGET
        {
            float2 uv = saturate(i.uv);
            float2 d = (uv - 0.5) * float2(uAspect, 1.0);
            float r = length(d);
            float glow = 0.0;

            // 漫画速度线：极坐标切等分细线，只留外圈
            if (uFx1.x > 0.001)
            {
                float angle = atan2(d.y, d.x);
                float spokes = max(uFx1.y, 6.0);
                float cell = abs(frac(angle / 6.2831853 * spokes + 0.5) - 0.5) * 2.0;
                float stroke = 1.0 - smoothstep(0.0, max(fwidth(cell) * 1.4, 0.02), cell);
                stroke *= smoothstep(0.44, 0.8, r) * (1.0 - smoothstep(0.98, 1.32, r));
                glow += stroke * uFx1.x;
            }

            // 四角 L 框：把四个角折到同一象限一次算完
            if (uFx1.z > 0.001)
            {
                float2 m = min(uv, 1.0 - uv);
                float hArm = (1.0 - smoothstep(0.0, 0.0016, abs(m.y - 0.012)))
                           * (1.0 - smoothstep(0.056, 0.062, m.x));
                float vArm = (1.0 - smoothstep(0.0, 0.0016, abs(m.x - 0.012)))
                           * (1.0 - smoothstep(0.056, 0.062, m.y));
                glow += saturate(hArm + vArm) * uFx1.z;
            }

            // 顶部七十二格刻度
            if (uFx1.w > 0.001)
            {
                float band = 1.0 - smoothstep(0.0, 0.0032, abs(uv.y - 0.038));
                float ticks = abs(frac(uv.x * 72.0 + 0.5) - 0.5) * 2.0;
                glow += band * (1.0 - smoothstep(0.0, max(fwidth(ticks) * 1.2, 0.05), ticks)) * uFx1.w;
            }

            // 横向扫描线，偏移随时间爬
            if (uFx2.z > 0.001)
            {
                float scan = abs(frac(uv.y * 180.0 + uFx3.y) - 0.5) * 2.0;
                glow += (1.0 - smoothstep(0.0, 0.55, scan)) * 0.05 * uFx2.z;
            }

            // 鼓点冲击波：一圈往外推的细环
            float ring = 1.0 - smoothstep(0.0, max(uFx0.y, 0.0015), abs(r - uFx0.x));
            glow += ring * ring * uFx0.z;

            // 边缘晕光，低频推波幅。宽度压窄一点，别糊成一片漏光
            if (uFx2.x > 0.001)
            {
                float2 e = min(uv, 1.0 - uv);
                float edge = 1.0 - smoothstep(0.0, 0.10, min(e.x, e.y));
                glow += edge * edge * uFx2.x * (0.22 + uLow * 0.95);
            }

            // 斜向扫光
            float sweep = (uv.x * 0.62 + uv.y * 0.78) - uFx0.w;
            glow += (1.0 - smoothstep(0.0, 0.055, abs(sweep))) * uFx2.y;

            // 切句整屏柔闪
            glow += uFx3.x * 0.12;

            // 底部十六根频谱柱，从下往上长
            if (uFx3.z > 0.001)
            {
                float slot = uv.x * 16.0;
                float local = frac(slot);
                float band = 0.02 + BandAt((int)floor(slot)) * 0.26;
                float body = (1.0 - smoothstep(band, band + 0.004, 1.0 - uv.y))
                           * (1.0 - smoothstep(0.36, 0.5, abs(local - 0.5)));
                glow += body * uFx3.z;
            }

            // 透视地面网格：消失点落在 uFx4.w，竖线从那儿放射，横线按 1/depth 等距往近处拉开
            if (uFx4.x > 0.001)
            {
                float depth = uv.y - uFx4.w;
                if (depth > 0.004)
                {
                    // 地平线上线挤成一片摩尔纹，先用 fade 把它压没，再管近处别太实
                    float fade = smoothstep(0.006, 0.11, depth);
                    fade *= 1.0 - smoothstep(0.62, 0.98, depth);

                    float radial = (uv.x - 0.5) / depth * uFx4.y;
                    float vCell = abs(frac(radial + 0.5) - 0.5) * 2.0;
                    float vLine = 1.0 - smoothstep(0.0, max(fwidth(vCell) * 1.6, 0.05), vCell);

                    float hz = 1.0 / depth * 0.45 + uFx4.z;
                    float hCell = abs(frac(hz + 0.5) - 0.5) * 2.0;
                    float hLine = 1.0 - smoothstep(0.0, max(fwidth(hCell) * 1.6, 0.05), hCell);

                    glow += max(vLine, hLine) * fade * uFx4.x;
                }
            }

            // 波普网点：斜四十五度排布，点径走像素单位，鼓点一到整屏网点胀开
            if (uFx5.x > 0.001)
            {
                float2 grid = uv * uFx5.y;
                float2 turn = float2(grid.x + grid.y, grid.x - grid.y) * 0.70710678;
                float2 offset = frac(turn) - 0.5;
                float pixelDistance = length(offset / max(fwidth(turn), 1e-5));

                float radius = (1.5 + uBeat * 1.4) * uFx5.z;
                float dotMask = 1.0 - smoothstep(radius - 1.0, radius + 1.0, pixelDistance);

                // 中心浓、四周散，整屏铺满会盖住歌词
                float2 radial2 = (uv - 0.5) * float2(uAspect, 1.0);
                dotMask *= 1.0 - smoothstep(0.22, 1.0, length(radial2));
                glow += dotMask * uFx5.x;
            }

            // 电影黑边与暗角都走 alpha 遮挡：黑边切上下两条，暗角压四角
            float bar = 0.0;
            if (uFx2.w > 0.0005)
            {
                float feather = max(fwidth(uv.y) * 2.0, 0.0006);
                float top = smoothstep(0.0, 1.0, (uFx2.w - uv.y) / feather);
                float bottom = smoothstep(0.0, 1.0, (uv.y - (1.0 - uFx2.w)) / feather);
                bar = saturate(top + bottom) * uIntensity;
            }

            if (uFx3.w > 0.0005)
                bar = max(bar, smoothstep(0.42, 1.12, r) * uFx3.w * uIntensity);

            glow *= uIntensity * (1.0 - bar);

            // uFx5.w 是色调覆盖：0 用封面色，1 用暖黄 #E6B800，警戒线那套专用
            float3 tint = lerp(saturate(uDominantRgb), float3(1.0, 1.0, 1.0), 0.5);
            tint = lerp(tint, float3(0.90, 0.72, 0.0), uFx5.w);
            return float4(tint * glow, bar);
        }
        """;

    private IntPtr _vertexShader;
    private IntPtr _overlayShader;

    private PvOverlayModules _modules = PvOverlayModules.None;

    private float _shockRadius;
    private float _shockEnergy;
    private float _lastBeatTime = -99f;

    private float _sweepPosition = -0.4f;
    private float _sweepEnergy;

    private float _speedLine;
    private float _hudPop;
    private float _flash;
    private float _scanOffset;
    private float _gridScroll;
    private float _presence;

    /// <summary>安静段落的门限。低于这个值就整层不画，别在 1440p 上空跑一遍全屏 Pass。</summary>
    private const float QuietLevel = 0.04f;

    private int _lastLyricGeneration;
    private bool _lyricSeen;
    private bool _active = true;

    /// <summary>调度器每帧调一次，告诉这层现在要开哪些模块。</summary>
    public void SetModules(PvOverlayModules modules) => _modules = modules;

    /// <summary>色调覆盖。0 跟封面色走，1 锁成警示黄，中间插值。</summary>
    public float TintOverride { get; set; }

    /// <summary>边缘晕光的额外增益。警戒线要深底锐利，压到一成多就够。</summary>
    public float EdgeGain { get; set; } = 1f;

    /// <summary>有没有任何模块该出现。没有就整层不画，宿主顺手摘 visual。</summary>
    private float _attention;

    /// <summary>
    /// 有歌就算活着。别拿能量包络当存活条件：包络是 OnUpdate 里算的，
    /// 而 OnUpdate 要先过 HasActiveEffect，这么写会在单开这一层时自己把自己锁死。
    /// </summary>
    public bool IsActive => _active;

    public void OnInit(StageContext ctx)
    {
        _vertexShader = ShaderCompiler.CompileVertex(ctx.Device, Hlsl);
        _overlayShader = ShaderCompiler.CompilePixel(ctx.Device, Hlsl, "PSOverlay");
    }

    public void OnUpdate(float delta, in StageFrame frame)
    {
        _active = frame.HasSong;
        if (!_active)
        {
            _presence = 0f;
            _shockEnergy = 0f;
            _sweepEnergy = 0f;
            _flash = 0f;
            _hudPop = 0f;
            _speedLine = 0f;
            _attention = 0f;
            return;
        }

        // 包络：起得快掉得慢，安静段落自然落到门限以下
        var level = Math.Clamp(frame.LowEnergy * 0.55f + frame.MidEnergy * 0.8f + frame.HighEnergy * 0.65f, 0f, 1f);
        _presence = level > _presence
            ? Math.Min(level, _presence + delta * 5f)
            : Math.Max(level, _presence - delta * 1.2f);

        // 切句：框体弹一下、扫光走一趟、整屏闪一下
        if (frame.LyricGeneration != _lastLyricGeneration)
        {
            _lastLyricGeneration = frame.LyricGeneration;
            _lyricSeen = true;
            _hudPop = 1f;
            _sweepPosition = -0.35f;
            _sweepEnergy = 1f;
            _flash = 1f;
        }

        _flash = Math.Max(0f, _flash - delta * 4.2f);

        // 没唱过就不亮框，唱起来先弹到满再落回常驻亮度
        _hudPop = _lyricSeen
            ? _hudPop > 0.34f ? Math.Max(0.34f, _hudPop - delta * 2.4f) : 0.34f
            : 0f;

        if ((_modules & PvOverlayModules.Sweep) != 0 && _sweepEnergy > 0f)
        {
            _sweepPosition += delta * 1.15f;
            if (_sweepPosition > 1.5f) _sweepEnergy = 0f;
        }

        if ((_modules & PvOverlayModules.Shockwave) != 0 &&
            frame.BeatEnergy > 0.52f && frame.Time - _lastBeatTime > 0.5f)
        {
            _lastBeatTime = frame.Time;
            _shockRadius = 0f;
            _shockEnergy = 0.85f;
        }

        if (_shockEnergy > 0f)
        {
            _shockRadius += delta * 1.25f;
            _shockEnergy = Math.Max(0f, _shockEnergy - delta * 1.5f);
        }

        // 速度线只在副歌切入
        var target = (_modules & PvOverlayModules.SpeedLines) != 0 &&
                     frame.HighEnergy > 0.5f && frame.BeatEnergy > 0.42f
            ? 1f
            : 0f;
        _speedLine = MoveTowards(_speedLine, target, delta * 2.6f);

        if ((_modules & PvOverlayModules.ScanLines) != 0)
            _scanOffset += delta * 0.35f;
        _scanOffset -= MathF.Floor(_scanOffset);

        // 网格往近处爬，能量越高爬得越快
        if ((_modules & PvOverlayModules.PerspectiveGrid) != 0)
            _gridScroll += delta * (0.10f + _presence * 0.24f);
        _gridScroll -= MathF.Floor(_gridScroll);

        // 没开模块、能量也沉下去、且没有瞬时动效在跑，就整层不画
        var wants = _modules != PvOverlayModules.None && _presence >= QuietLevel;
        _attention = Math.Max(Math.Max(_flash, _speedLine), wants ? _presence : 0f);
        if (_attention < 0.02f) _attention = 0f;
    }

    public void OnDraw(StageDrawContext draw)
    {
        if (!IsActive || _vertexShader == IntPtr.Zero || _overlayShader == IntPtr.Zero) return;

        // 安静段落整层不画，1440p 上别空跑全屏 Pass
        if (_attention < 0.02f) return;

        var open = _modules;

        var speed = (open & PvOverlayModules.SpeedLines) != 0 ? _speedLine * 0.55f : 0f;
        var hud = (open & PvOverlayModules.HudFrame) != 0 ? _hudPop * 0.5f : 0f;
        var ticks = (open & PvOverlayModules.Ticks) != 0 ? (0.16f + _speedLine * 0.18f) * _presence : 0f;
        var edge = (open & PvOverlayModules.EdgeGlow) != 0 ? 0.42f * _presence * EdgeGain : 0f;
        var scan = (open & PvOverlayModules.ScanLines) != 0 ? 0.8f : 0f;
        var sweep = (open & PvOverlayModules.Sweep) != 0 ? _sweepEnergy * _presence : 0f;
        var shockEnergy = (open & PvOverlayModules.Shockwave) != 0 ? _shockEnergy * _presence : 0f;
        var spectrum = (open & PvOverlayModules.Spectrum) != 0 ? 0.5f * _presence : 0f;
        var bars = (open & PvOverlayModules.Letterbox) != 0 ? 0.055f : 0f;
        var grid = (open & PvOverlayModules.PerspectiveGrid) != 0 ? 0.30f * _presence : 0f;
        var dots = (open & PvOverlayModules.Halftone) != 0 ? 0.20f * _presence : 0f;
        var vignette = (open & PvOverlayModules.Vignette) != 0 ? 0.40f : 0f;

        var flash = (open & PvOverlayModules.Sweep) != 0 ? _flash * _presence : 0f;

        // 预乘混合下 (rgb, 0) 就是加色、(0,0,0,a) 就是遮挡，一次画完
        draw.UsePremultiplied();
        draw.SetScreenFx(
            new Vector4(_shockRadius, 0.042f, shockEnergy, _sweepPosition),
            new Vector4(speed, 34f, hud, ticks),
            new Vector4(edge, sweep, scan, bars),
            new Vector4(flash, _scanOffset, spectrum, vignette),
            new Vector4(grid, 4.2f, _gridScroll, 0.56f),
            new Vector4(dots, 96f, 1f, Math.Clamp(TintOverride, 0f, 1f)));
        draw.DrawFullscreen(_vertexShader, _overlayShader);
    }

    private static float MoveTowards(float current, float target, float step)
    {
        if (MathF.Abs(target - current) <= step) return target;
        return current + MathF.Sign(target - current) * step;
    }

    public void Dispose()
    {
        if (_vertexShader != IntPtr.Zero) Marshal.Release(_vertexShader);
        if (_overlayShader != IntPtr.Zero) Marshal.Release(_overlayShader);
        _vertexShader = IntPtr.Zero;
        _overlayShader = IntPtr.Zero;
    }
}
