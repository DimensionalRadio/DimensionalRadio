using System.Numerics;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 粒子通道压测：同屏 2000 个发光粒子往右下飘，鼓点时整体胀一下。
/// 走共享粒子批，只有 DIMRADIO_FX=test 时才会被挂上。
/// </summary>
internal sealed class ParticleTestEffect : IStageEffect
{
    private const int Count = 2000;

    private readonly GpuParticle[] _state = new GpuParticle[Count];
    private readonly float[] _velocityX = new float[Count];
    private readonly float[] _velocityY = new float[Count];
    private readonly float[] _baseSize = new float[Count];
    private readonly float[] _spins = new float[Count];
    private readonly float[] _phases = new float[Count];
    private readonly float[] _baseFade = new float[Count];

    private ParticleBatch? _particles;
    private int _width = 1920;
    private int _height = 1080;

    public void OnInit(StageContext ctx)
    {
        _particles = ctx.Particles;
        _width = ctx.Width;
        _height = ctx.Height;

        var random = new Random(20261211);
        for (var index = 0; index < Count; index++)
        {
            _baseSize[index] = 7f + (float)random.NextDouble() * 13f;
            _velocityX[index] = -22f + (float)random.NextDouble() * 44f;
            _velocityY[index] = 20f + (float)random.NextDouble() * 70f;
            _spins[index] = -1.4f + (float)random.NextDouble() * 2.8f;
            _phases[index] = (float)random.NextDouble() * MathF.Tau;
            _baseFade[index] = 0.55f + (float)random.NextDouble() * 0.45f;

            _state[index] = new GpuParticle
            {
                Position = new Vector2((float)random.NextDouble() * _width, (float)random.NextDouble() * _height),
                Size = _baseSize[index],
                Rotation = (float)random.NextDouble() * MathF.Tau,
                Color = new Vector4(0.72f, 0.88f, 1f, 1f),
                Shape = index % 7 == 0 ? 1f : 0f,
                Fade = _baseFade[index]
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

        var swell = 1f + frame.BeatEnergy * 1.2f;
        var brightness = Math.Min(1f, 0.55f + 0.45f * frame.LowEnergy);

        for (var index = 0; index < Count; index++)
        {
            ref var particle = ref _state[index];

            particle.Position.X += _velocityX[index] * delta;
            particle.Position.Y += _velocityY[index] * delta;
            particle.Rotation += _spins[index] * delta;

            if (particle.Position.Y > _height + 8) particle.Position.Y = -8;
            if (particle.Position.X < -8) particle.Position.X = _width + 8;
            else if (particle.Position.X > _width + 8) particle.Position.X = -8;

            var shimmer = 0.75f + 0.25f * MathF.Sin(frame.Time * 2.4f + _phases[index]);
            particle.Size = _baseSize[index] * swell * shimmer;
            particle.Fade = _baseFade[index] * brightness * shimmer * frame.Intensity;

            _particles.EmitAdditive(particle);
        }
    }

    public void OnDraw(StageDrawContext draw) { }

    public void Dispose() { }
}
