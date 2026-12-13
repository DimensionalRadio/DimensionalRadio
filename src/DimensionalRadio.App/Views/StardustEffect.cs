using System.Numerics;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 星尘和光雨。星尘随中频往上浮，光雨随高频斜着砸下来，两拨都走加色桶。
/// 跟飘雪错开形态：这里没有实体冰晶，全是纯发光的光点与光条。
/// </summary>
internal sealed class StardustEffect : IStageEffect
{
    private const int DustCount = 64;
    private const int RainCount = 40;

    private readonly GpuParticle[] _dust = new GpuParticle[DustCount];
    private readonly float[] _dustSpeed = new float[DustCount];
    private readonly float[] _dustPhase = new float[DustCount];
    private readonly float[] _dustBaseFade = new float[DustCount];

    private readonly GpuParticle[] _rain = new GpuParticle[RainCount];
    private readonly float[] _rainSpeed = new float[RainCount];
    private readonly float[] _rainBaseFade = new float[RainCount];

    private readonly Random _random = new(20260117);

    private ParticleBatch? _particles;
    private int _width = 1920;
    private int _height = 1080;
    private float _opacity = 1f;
    private float _lastProgress;
    private bool _fadingOut;
    private bool _active = true;

    public bool IsActive => _active;

    /// <summary>只在左右两侧留粒子，中间歌词区压暗。全息套装开这个，别的套装照旧铺满。</summary>
    public bool SideOnly { get; set; }

    public void OnInit(StageContext ctx)
    {
        _particles = ctx.Particles;
        _width = ctx.Width;
        _height = ctx.Height;

        var dustColor = new Vector4(0.72f, 0.88f, 1f, 1f);
        for (var index = 0; index < DustCount; index++)
        {
            _dustSpeed[index] = 9f + (float)_random.NextDouble() * 20f;
            _dustPhase[index] = (float)_random.NextDouble() * MathF.Tau;
            _dustBaseFade[index] = 0.18f + (float)_random.NextDouble() * 0.3f;

            _dust[index] = new GpuParticle
            {
                Position = new Vector2((float)_random.NextDouble() * _width,
                                       (float)_random.NextDouble() * _height),
                Size = 1.6f + (float)_random.NextDouble() * 2.6f,
                Color = dustColor,
                Shape = 0f,
                Fade = _dustBaseFade[index]
            };
        }

        var rainColor = new Vector4(0.66f, 0.82f, 1f, 1f);
        for (var index = 0; index < RainCount; index++)
        {
            // 光条沿速度方向拉伸：Size 是长度，Param0 把宽度压细
            var length = 16f + (float)_random.NextDouble() * 34f;
            _rainSpeed[index] = 320f + (float)_random.NextDouble() * 380f;
            _rainBaseFade[index] = 0.22f + (float)_random.NextDouble() * 0.28f;

            const float tilt = 62f * MathF.PI / 180f;
            _rain[index] = new GpuParticle
            {
                Position = new Vector2((float)_random.NextDouble() * (_width + 240f) - 120f,
                                       (float)_random.NextDouble() * _height),
                Size = length,
                Rotation = tilt,
                Color = rainColor,
                Shape = 2f,
                Param0 = 2.4f / length - 1f,
                Fade = _rainBaseFade[index]
            };
        }
    }

    public void OnResize(int width, int height)
    {
        _width = width;
        _height = height;
    }

    public void OnUpdate(float delta, in StageFrame frame)
    {
        _active = frame.HasSong;
        if (_particles is null || !_active) return;

        if (frame.SongProgress < _lastProgress - 0.15f) _fadingOut = true;
        _lastProgress = frame.SongProgress;
        _opacity = _fadingOut
            ? Math.Max(0f, _opacity - delta * 1.9f)
            : Math.Min(1f, _opacity + delta * 0.8f);
        if (_fadingOut && _opacity <= 0f) _fadingOut = false;

        var dustBoost = 1f + frame.MidEnergy * 1.6f;
        var wind = MathF.Sin(frame.Time * 0.29f) * 18f;

        var dominant = frame.DominantColor;
        var luma = dominant.X * 0.3f + dominant.Y * 0.59f + dominant.Z * 0.11f;
        var dustColor = luma >= 0.06f
            ? Vector4.Lerp(new Vector4(dominant.X, dominant.Y, dominant.Z, 1f), Vector4.One, 0.52f)
            : new Vector4(0.72f, 0.88f, 1f, 1f);

        for (var index = 0; index < DustCount; index++)
        {
            ref var particle = ref _dust[index];

            particle.Position.Y -= _dustSpeed[index] * dustBoost * delta;
            particle.Position.X += (wind + MathF.Sin(frame.Time * 0.8f + _dustPhase[index]) * 14f) * delta;
            particle.Color = dustColor;

            if (particle.Position.Y < -12f)
            {
                particle.Position.Y = _height + 12f;
                particle.Position.X = (float)_random.NextDouble() * _width;
            }

            if (particle.Position.X < -12f) particle.Position.X = _width + 12f;
            else if (particle.Position.X > _width + 12f) particle.Position.X = -12f;

            var twinkle = 0.7f + 0.3f * MathF.Sin(frame.Time * 2.6f + _dustPhase[index]);
            var side = SideFade(particle.Position.X);
            particle.Fade = _dustBaseFade[index] * twinkle * _opacity *
                            (0.45f + frame.MidEnergy * 1.5f) * side;

            _particles.EmitAdditive(particle);
        }

        // 侧栏模式不要光雨，那玩意整屏斜着砸，会盖到字上
        if (SideOnly) return;

        var rainBoost = 0.35f + frame.HighEnergy * 1.8f;

        for (var index = 0; index < RainCount; index++)
        {
            ref var particle = ref _rain[index];

            var speed = _rainSpeed[index] * delta;
            particle.Position.X += MathF.Sin(particle.Rotation) * speed;
            particle.Position.Y += MathF.Cos(particle.Rotation) * speed;

            if (particle.Position.Y > _height + 40f || particle.Position.X > _width + 120f)
            {
                particle.Position.Y = -40f;
                particle.Position.X = (float)_random.NextDouble() * (_width + 240f) - 240f;
            }

            particle.Fade = _rainBaseFade[index] * _opacity * rainBoost;

            _particles.EmitAdditive(particle);
        }
    }

    public void OnDraw(StageDrawContext draw) { }

    /// <summary>离画布中线越近越暗，中间 28% 基本压死，往外慢慢回到全亮。</summary>
    private float SideFade(float x)
    {
        if (!SideOnly) return 1f;

        var offset = MathF.Abs(x - _width * 0.5f) / (_width * 0.5f);
        return 0.1f + 0.9f * Math.Clamp((offset - 0.28f) / 0.32f, 0f, 1f);
    }

    public void Dispose() { }
}
