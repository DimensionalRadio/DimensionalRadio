namespace DimensionalRadio.Core.Show;

/// <summary>一帧判拍的结果。三段能量和整体电平每帧都给，BeatStrength 只在鼓点那一帧大于 0。</summary>
public readonly record struct StageBeatSample(
    float Level,
    float Energy,
    float Bass,
    float Mid,
    float Treble,
    float BeatStrength);

/// <summary>
/// 判拍状态机，照壁纸「潮汐听音室」那套 WaterAudio 的算法和参数搬过来：
/// 输入频段摊成 64 个分箱，前 10 箱是低频、10–36 中频、36–64 高频，三段按 0.52 / 0.32 / 0.16 合成整体电平；
/// 起音靠两条：上升通量（低频权重 0.065、其余 0.0065）过 0.012，
/// 或者电平高出慢速底噪（2.4/秒 追随）三成半再加 0.045；两次鼓点至少隔 0.13 秒。
/// 鼓点强度 = 0.065 + 低频 × 0.65 + 通量 × 0.65，封顶 0.52，对外归一成 0–1。
/// 不碰线程也不读时钟，dt 由采样方给；每个采样源各持一份。
/// </summary>
public sealed class StageBeatDetector
{
    public const int BinCount = 64;

    private const float ActiveRaw = 0.003f;
    private const float BassWeight = 0.52f;
    private const float MidWeight = 0.32f;
    private const float TrebleWeight = 0.16f;
    private const float FluxOnset = 0.012f;
    private const float FloorRatio = 1.35f;
    private const float FloorMargin = 0.045f;
    private const float BeatInterval = 0.13f;
    private const float BeatFloorAmplitude = 0.065f;
    private const float BeatMaxAmplitude = 0.52f;
    private const float LowBinFluxWeight = 0.065f;
    private const float OtherBinFluxWeight = 0.0065f;
    private const float LevelAttack = 30f;
    private const float LevelRelease = 5f;
    private const float FloorFollow = 2.4f;

    private readonly float[] _previous = new float[BinCount];
    private float _floor;
    private float _energy;
    private float _sinceBeat = BeatInterval + 1f;

    /// <summary>采样一帧。bands 一般是 16 段对数频段，空表示静音；dt 单位秒，内部夹到 0–0.1。</summary>
    public StageBeatSample Sample(ReadOnlySpan<float> bands, float deltaSeconds)
    {
        var dt = float.IsFinite(deltaSeconds) ? Math.Clamp(deltaSeconds, 0f, 0.1f) : 0f;
        _sinceBeat += dt;

        float bass = 0, mid = 0, treble = 0, power = 0, flux = 0;
        for (var bin = 0; bin < BinCount; bin++)
        {
            var value = 0f;
            if (bands.Length > 0)
            {
                // 16 段时每段盖 4 个分箱；别的柱数也按比例摊进 64 箱
                var band = Math.Clamp(bin * bands.Length / BinCount, 0, bands.Length - 1);
                var bandLevel = bands[band];
                value = float.IsFinite(bandLevel) ? Math.Clamp(bandLevel, 0f, 1f) : 0f;
            }

            if (bin < 10) bass += value / 10f;
            else if (bin < 36) mid += value / 26f;
            else treble += value / 28f;

            power += value * value / BinCount;
            flux += Math.Max(0f, value - _previous[bin]) * (bin < 10 ? LowBinFluxWeight : OtherBinFluxWeight);
            _previous[bin] = value;
        }

        var active = MathF.Sqrt(power) > ActiveRaw;
        var level = active ? MathF.Min(1f, MathF.Sqrt(bass * BassWeight + mid * MidWeight + treble * TrebleWeight)) : 0f;
        _energy += (level - _energy) * (1f - MathF.Exp(-dt * (level > _energy ? LevelAttack : LevelRelease)));

        var onset = active && (flux > FluxOnset || level > _floor * FloorRatio + FloorMargin);
        _floor += (level - _floor) * (1f - MathF.Exp(-dt * FloorFollow));

        var strength = 0f;
        if (onset && _sinceBeat > BeatInterval)
        {
            var amplitude = MathF.Min(BeatMaxAmplitude, BeatFloorAmplitude + bass * 0.65f + flux * 0.65f);
            strength = MathF.Min(1f, amplitude / BeatMaxAmplitude);
            _sinceBeat = 0f;
        }

        return new StageBeatSample(level, _energy, bass, mid, treble, strength);
    }
}
