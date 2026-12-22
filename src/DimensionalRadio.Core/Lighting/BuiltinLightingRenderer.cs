using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.Core.Lighting;

/// <summary>
/// 次元电台自己的内置灯效：没有壁纸灯效帧时，按歌曲封面主色和频谱变化生成灯效帧。
/// 亮度看的是相对最近平均响度的起伏和节拍起音，不直接拿绝对音量，整首歌都很响时也不会一直顶满。
/// 每次调用只产出一帧，由 LightingService 按固定节拍推给各 RGB 提供方。
/// </summary>
internal sealed class BuiltinLightingRenderer
{
    public const int Width = 64;
    public const int Height = 6;
    private const int BandCount = 64;

    private readonly float[] _bands = new float[BandCount];
    private readonly float[] _displayBands = new float[BandCount];
    private readonly float[] _previousBands = new float[BandCount];
    private readonly float[] _bandFloor = new float[BandCount];
    private readonly float[] _bandRange = new float[BandCount];
    private float _level;
    private float _energyFast;
    private float _energySlow;
    private float _energyRange = 0.12f;
    private float _onset;
    private float _flowPhase;
    private float _rainbowPhase;

    public WebLedFrame Render(BuiltinLightingMode mode, LedColor accent,
        WallpaperSpectrumReader? spectrumReader, double time, float deltaSeconds)
    {
        var dt = Math.Clamp(deltaSeconds, 0.001f, 0.25f);
        var hasAudio = spectrumReader is not null && spectrumReader(_bands);
        var target = 0f;

        if (hasAudio)
        {
            var sumSquares = 0f;
            var peak = 0f;
            var flux = 0f;
            for (var i = 0; i < _bands.Length; i++)
            {
                var value = Math.Clamp(_bands[i], 0f, 1f);
                _bands[i] = value;
                sumSquares += value * value;
                if (value > peak) peak = value;

                var diff = value - _previousBands[i];
                if (diff > 0f) flux += diff;
                _previousBands[i] = value;

                // 以真实频段电平为主、相对起伏为辅，保证 6 行键盘的 2D EQ 柱子跳动清晰分明。
                _bandFloor[i] += (value - _bandFloor[i]) * (1f - MathF.Exp(-dt / 1.8f));
                var deviation = MathF.Max(0f, value - _bandFloor[i]);
                _bandRange[i] += (deviation - _bandRange[i]) * (1f - MathF.Exp(-dt / 2.0f));
                var bandPulse = Math.Clamp(deviation / MathF.Max(0.12f, _bandRange[i] + 0.03f), 0f, 1f);
                _displayBands[i] = Math.Clamp(value * 0.72f + bandPulse * 0.42f, 0f, 1f);
            }

            var energy = MathF.Sqrt(sumSquares / BandCount) * 0.78f + peak * 0.22f;
            var fluxLevel = Math.Clamp(flux / BandCount * 4.5f, 0f, 1f);

            // 快速层跟当前响度，慢速层跟最近一段的平均响度；只有比平时更突出才算一次律动。
            _energyFast += (energy - _energyFast) * (1f - MathF.Exp(-dt / (energy > _energyFast ? 0.045f : 0.20f)));
            _energySlow += (energy - _energySlow) * (1f - MathF.Exp(-dt / 1.6f));
            var excess = MathF.Max(0f, _energyFast - _energySlow);
            _energyRange += (excess - _energyRange) * (1f - MathF.Exp(-dt / 2.2f));
            var pulse = Math.Clamp(excess / MathF.Max(0.12f, _energyRange), 0f, 1f);
            _onset += (fluxLevel - _onset) * (1f - MathF.Exp(-dt / (fluxLevel > _onset ? 0.03f : 0.15f)));

            target = Math.Clamp(0.22f + pulse * 0.60f + _onset * 0.34f, 0f, 1f);
        }
        else
        {
            Array.Clear(_bands);
            Array.Clear(_displayBands);
            Array.Clear(_previousBands);
            Array.Clear(_bandFloor);
            Array.Clear(_bandRange);
            _energyFast += (0f - _energyFast) * (1f - MathF.Exp(-dt / 0.8f));
            _energySlow += (0f - _energySlow) * (1f - MathF.Exp(-dt / 2f));
            _energyRange += (0.12f - _energyRange) * (1f - MathF.Exp(-dt / 2f));
            _onset = 0f;
        }

        // 鼓点上来时快跟，声音落下时慢放；回落别太拖，不然拍子之间也分不开。
        var timeConstant = target > _level ? 0.055f : 0.26f;
        var blend = 1f - MathF.Exp(-dt / timeConstant);
        _level += (target - _level) * blend;

        // 累加相位替代 time * speed，音量波动时流动速度平滑变化而不会跳相位乱闪。
        _flowPhase = (_flowPhase + dt * (1.2f + _level * 3.0f)) % MathF.Tau;
        _rainbowPhase = (_rainbowPhase + dt * (0.12f + _level * 0.22f)) % 1f;

        var secondary = ShiftHue(accent, 70f);

        return mode switch
        {
            BuiltinLightingMode.AccentFlow =>
                BuildFrame((u, v) => AccentFlowColor(accent, secondary, u, v), AccentFlowSingleZone(accent, secondary)),
            BuiltinLightingMode.AccentSpectrum =>
                BuildFrame((u, v) => AccentSpectrumColor(accent, secondary, u, v), AccentSpectrumSingleZone(accent, secondary)),
            BuiltinLightingMode.RainbowFlow =>
                BuildFrame((u, v) => RainbowFlowColor(u, v), RainbowFlowSingleZone()),
            _ => WebLedFrame.FromColor(AccentPulseColor(accent, time))
        };
    }

    private LedColor AccentPulseColor(LedColor accent, double time)
    {
        var idle = 0.28f + 0.08f * MathF.Sin((float)time * 1.4f);
        var brightness = Math.Clamp(idle + _level * 0.72f, 0f, 1f);
        var peakMix = Math.Clamp((_level - 0.65f) * 1.1f, 0f, 0.38f);
        return Scale(Mix(accent, White, peakMix), brightness);
    }

    private LedColor AccentFlowColor(LedColor accent, LedColor secondary, float u, float v)
    {
        var wave = 0.5f + 0.5f * MathF.Sin(u * MathF.Tau * 1.15f - _flowPhase + v * 0.6f);
        var blended = Mix(accent, secondary, wave);
        var crest = Math.Clamp((wave - 0.72f) * 1.6f, 0f, 0.35f);
        var color = Mix(blended, White, crest);
        var brightness = Math.Clamp(0.30f + wave * (0.36f + 0.34f * _level), 0f, 1f);
        return Scale(color, brightness);
    }

    // 单区专属：在主色与撞色之间顺滑双色流转，避免采样到波谷长时间发暗。
    private LedColor AccentFlowSingleZone(LedColor accent, LedColor secondary)
    {
        var wave = 0.5f + 0.5f * MathF.Sin(_flowPhase);
        var color = Mix(accent, secondary, wave);
        var brightness = Math.Clamp(0.38f + _level * 0.50f + wave * 0.12f, 0f, 1f);
        return Scale(color, brightness);
    }

    // 多区专属：真正的 2D 柱状 EQ 频谱，从底行向上按频段能量点亮并带主色→撞色→亮白渐变。
    private LedColor AccentSpectrumColor(LedColor accent, LedColor secondary, float u, float v)
    {
        var index = Math.Clamp((int)(u * BandCount), 0, BandCount - 1);
        var band = _displayBands[index];
        var barHeight = Math.Clamp(band * 1.12f, 0f, 1.05f);
        var rowHeight = 1f - v; // 底行 v=1 → 0，顶行 v=0 → 1

        if (rowHeight > barHeight)
        {
            var ambient = 0.03f;
            return Scale(accent, ambient);
        }

        var grad = Math.Clamp(rowHeight / MathF.Max(0.2f, barHeight), 0f, 1f);
        var baseColor = Mix(accent, secondary, grad * 0.85f);
        var tipHighlight = Math.Clamp((grad - 0.78f) * 2.4f, 0f, 0.55f);
        var brightness = Math.Clamp(0.45f + band * 0.55f, 0f, 1f);
        return Scale(Mix(baseColor, White, tipHighlight), brightness);
    }

    // 单区专属：融合低频爆发与中高频亮度，确保单区设备不会因为某个频段落空而灭灯。
    private LedColor AccentSpectrumSingleZone(LedColor accent, LedColor secondary)
    {
        var bass = AverageRange(_displayBands, 0, BandCount / 4);
        var midHigh = AverageRange(_displayBands, BandCount / 2, BandCount);
        var energy = Math.Clamp(bass * 0.65f + midHigh * 0.35f, 0f, 1f);
        var color = Mix(accent, secondary, Math.Clamp(midHigh * 1.1f, 0f, 0.85f));
        var flash = Math.Clamp((energy - 0.62f) * 1.3f, 0f, 0.42f);
        var brightness = Math.Clamp(0.30f + energy * 0.70f, 0f, 1f);
        return Scale(Mix(color, White, flash), brightness);
    }

    private LedColor RainbowFlowColor(float u, float v)
    {
        var hue = (u * 0.95f + v * 0.12f - _rainbowPhase) % 1f;
        if (hue < 0f) hue += 1f;
        var wave = 0.5f + 0.5f * MathF.Sin(u * MathF.Tau * 1.0f - _flowPhase + v * 0.8f);
        var brightness = Math.Clamp((0.48f + _level * 0.52f) * (0.78f + 0.22f * wave), 0f, 1f);
        return HsvToRgb(hue, 0.95f, brightness);
    }

    private LedColor RainbowFlowSingleZone()
    {
        var brightness = Math.Clamp(0.50f + _level * 0.50f, 0f, 1f);
        return HsvToRgb(_rainbowPhase, 0.95f, brightness);
    }

    private static float AverageRange(float[] values, int start, int end)
    {
        var count = end - start;
        if (count <= 0) return 0f;
        var sum = 0f;
        for (var i = start; i < end; i++) sum += values[i];
        return sum / count;
    }

    private static WebLedFrame BuildFrame(Func<float, float, LedColor> sampler, LedColor singleZoneColor)
    {
        var pixels = new byte[Width * Height * 3];
        var offset = 0;
        for (var y = 0; y < Height; y++)
        {
            var v = y / (float)(Height - 1);
            for (var x = 0; x < Width; x++)
            {
                var u = x / (float)(Width - 1);
                var color = sampler(u, v);
                pixels[offset++] = color.R;
                pixels[offset++] = color.G;
                pixels[offset++] = color.B;
            }
        }
        return WebLedFrame.FromImage(pixels, Width, Height, singleZoneColor)!;
    }

    /// <summary>将 RGB 转到 HSV 并偏移色相，派生与主色和谐且足够鲜亮的邻近撞色。</summary>
    private static LedColor ShiftHue(LedColor color, float deltaDegrees, float minSaturation = 0.72f)
    {
        var r = color.R / 255f;
        var g = color.G / 255f;
        var b = color.B / 255f;
        var max = MathF.Max(r, MathF.Max(g, b));
        var min = MathF.Min(r, MathF.Min(g, b));
        var delta = max - min;

        var hue = 0f;
        if (delta > 0.0001f)
        {
            if (max == r) hue = ((g - b) / delta) % 6f;
            else if (max == g) hue = (b - r) / delta + 2f;
            else hue = (r - g) / delta + 4f;
            hue /= 6f;
            if (hue < 0f) hue += 1f;
        }

        var sat = max <= 0.0001f ? 0f : delta / max;
        hue = (hue + deltaDegrees / 360f) % 1f;
        if (hue < 0f) hue += 1f;
        return HsvToRgb(hue, Math.Max(sat, minSaturation), Math.Max(max, 0.85f));
    }

    private static readonly LedColor White = new(255, 255, 255);

    private static LedColor Scale(LedColor color, float factor) => new(
        (byte)Math.Clamp((int)MathF.Round(color.R * factor), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(color.G * factor), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(color.B * factor), 0, 255));

    private static LedColor Mix(LedColor a, LedColor b, float t)
    {
        var k = Math.Clamp(t, 0f, 1f);
        return new LedColor(
            (byte)MathF.Round(a.R + (b.R - a.R) * k),
            (byte)MathF.Round(a.G + (b.G - a.G) * k),
            (byte)MathF.Round(a.B + (b.B - a.B) * k));
    }

    private static LedColor HsvToRgb(float hue, float saturation, float value)
    {
        var h = hue - MathF.Floor(hue);
        var sector = (int)(h * 6f) % 6;
        var fraction = h * 6f - MathF.Floor(h * 6f);
        var p = value * (1f - saturation);
        var q = value * (1f - fraction * saturation);
        var t = value * (1f - (1f - fraction) * saturation);
        var (r, g, b) = sector switch
        {
            0 => (value, t, p),
            1 => (q, value, p),
            2 => (p, value, t),
            3 => (p, q, value),
            4 => (t, p, value),
            _ => (value, p, q)
        };
        return new LedColor(
            (byte)Math.Clamp((int)MathF.Round(r * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(g * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(b * 255f), 0, 255));
    }
}