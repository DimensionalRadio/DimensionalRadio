using System.Numerics;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 飘雪。远中近三层：远景化成柔光小点，只有约一成的大雪走六角冰晶 SDF。
/// 速度严格跟大小走，风力叠两条不同相位的正弦，切歌先淡出再淡入。
/// 只往共享粒子批 Emit，自己不碰缓冲和着色器。
/// </summary>
internal sealed class SnowEffect : IStageEffect
{
    private const int Count = 220;

    private readonly GpuParticle[] _state = new GpuParticle[Count];
    private readonly float[] _fallSpeed = new float[Count];
    private readonly float[] _driftPhase = new float[Count];
    private readonly float[] _driftSpeed = new float[Count];
    private readonly float[] _spin = new float[Count];
    private readonly float[] _baseFade = new float[Count];
    private readonly float[] _sway = new float[Count];
    private readonly Random _random = new(20261211);

    private ParticleBatch? _particles;
    private int _width = 1920;
    private int _height = 1080;
    private float _lastProgress;
    private float _opacity = 1f;
    private bool _fadingOut;
    private bool _active = true;

    /// <summary>强度归零就别再画了，宿主靠这个摘 visual 把空载开销压到零。</summary>
    public bool IsActive => _active;

    public void OnInit(StageContext ctx)
    {
        _particles = ctx.Particles;
        _width = ctx.Width;
        _height = ctx.Height;

        for (var index = 0; index < Count; index++)
        {
            var roll = _random.NextDouble();
            float size;
            float fade;
            int shape;

            if (roll < 0.65)
            {
                size = 3f + (float)_random.NextDouble() * 3f;
                fade = 0.15f + (float)_random.NextDouble() * 0.15f;
                shape = 0;
            }
            else if (roll < 0.9)
            {
                size = 7f + (float)_random.NextDouble() * 5f;
                fade = 0.35f + (float)_random.NextDouble() * 0.2f;
                shape = 0;
            }
            else
            {
                size = 16f + (float)_random.NextDouble() * 10f;
                fade = 0.5f + (float)_random.NextDouble() * 0.2f;
                shape = 1;
            }

            _fallSpeed[index] = 10f + size * 2.4f;
            _sway[index] = 0.3f + size / 26f * 0.7f;
            _driftPhase[index] = (float)_random.NextDouble() * MathF.Tau;
            _driftSpeed[index] = 0.4f + (float)_random.NextDouble() * 0.9f;
            _spin[index] = shape == 1 ? -0.45f + (float)_random.NextDouble() * 0.9f : 0f;
            _baseFade[index] = fade;

            _state[index] = new GpuParticle
            {
                Position = new Vector2((float)_random.NextDouble() * _width,
                                       (float)_random.NextDouble() * _height),
                Size = size,
                Rotation = (float)_random.NextDouble() * MathF.Tau,
                Color = new Vector4(0.86f, 0.93f, 1f, 1f),
                Shape = shape,
                Fade = fade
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
        if (_particles is null) return;

        _active = frame.HasSong;
        if (!_active) return;

        // 进度猛地回退就当切歌：先淡出到 0，再慢慢淡回来
        if (frame.SongProgress < _lastProgress - 0.15f) _fadingOut = true;
        _lastProgress = frame.SongProgress;

        if (_fadingOut)
        {
            _opacity -= delta * 1.7f;
            if (_opacity <= 0f)
            {
                _opacity = 0f;
                _fadingOut = false;
            }
        }
        else
        {
            _opacity = Math.Min(1f, _opacity + delta * 0.85f);
        }

        var wind = MathF.Sin(frame.Time * 0.35f) * 26f + MathF.Sin(frame.Time * 0.11f) * 14f;
        var gust = 1f + frame.LowEnergy * 0.35f;
        var glow = 0.85f + 0.15f * frame.MidEnergy;

        for (var index = 0; index < Count; index++)
        {
            ref var particle = ref _state[index];
            var sway = _sway[index];

            particle.Position.Y += _fallSpeed[index] * delta;
            particle.Position.X += (wind * sway * gust +
                                    MathF.Sin(frame.Time * _driftSpeed[index] + _driftPhase[index]) * 16f * sway) * delta;
            if (_spin[index] != 0f) particle.Rotation += _spin[index] * delta;

            if (particle.Position.Y > _height + 16)
            {
                particle.Position.Y = -16;
                particle.Position.X = (float)_random.NextDouble() * _width;
            }

            if (particle.Position.X < -16) particle.Position.X = _width + 16;
            else if (particle.Position.X > _width + 16) particle.Position.X = -16;

            particle.Fade = _baseFade[index] * glow * _opacity;

            // 前景大雪走发光，远中景走预乘半透明，别把歌词糊住
            if (particle.Shape > 0.5f) _particles.EmitAdditive(particle);
            else _particles.EmitPremul(particle);
        }
    }

    public void OnDraw(StageDrawContext draw) { }

    public void Dispose() { }
}
