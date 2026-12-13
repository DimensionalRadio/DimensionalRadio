using System.Numerics;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 切句星芒脉冲。每换一句歌词从画面中间往外甩一圈四角星，
/// 起飞时最亮、飞远了淡掉，给切句一个明确的顿点。
/// </summary>
internal sealed class LyricBurstEffect : IStageEffect
{
    private const int RayCount = 14;
    private const int MoteCount = 10;
    private const float Life = 1.05f;
    private const float Cooldown = 1.1f;

    private sealed class Pulse
    {
        public Vector2 Center;
        public float Age;
        public Vector4 Color;
        public readonly Vector2[] Direction = new Vector2[RayCount + MoteCount];
        public readonly float[] Speed = new float[RayCount + MoteCount];
        public readonly float[] Spin = new float[RayCount + MoteCount];
    }

    private static readonly Vector4[] Palette =
    [
        new(1f, 1f, 1f, 1f),
        new(0.66f, 0.92f, 1f, 1f),
        new(1f, 0.88f, 0.52f, 1f)
    ];

    private readonly List<Pulse> _pulses = [];
    private readonly Random _random = new(4291);

    private ParticleBatch? _particles;
    private int _width = 1920;
    private int _height = 1080;
    private int _lastGeneration;
    private float _lastLaunch = -99f;
    private int _nextColor;
    private bool _active = true;

    public bool IsActive => _active;

    public void OnInit(StageContext ctx)
    {
        _particles = ctx.Particles;
        _width = ctx.Width;
        _height = ctx.Height;
    }

    public void OnResize(int width, int height)
    {
        _width = width;
        _height = height;
    }

    public void OnUpdate(float delta, in StageFrame frame)
    {
        _active = frame.HasSong;
        if (_particles is null) return;

        if (_active && frame.LyricGeneration != _lastGeneration)
        {
            _lastGeneration = frame.LyricGeneration;
            if (frame.Time - _lastLaunch > Cooldown) Launch(frame);
        }

        for (var index = _pulses.Count - 1; index >= 0; index--)
        {
            var pulse = _pulses[index];
            pulse.Age += delta;

            if (pulse.Age > Life)
            {
                _pulses.RemoveAt(index);
                continue;
            }

            Emit(pulse);
        }
    }

    private void Launch(in StageFrame frame)
    {
        _lastLaunch = frame.Time;

        var pulse = new Pulse
        {
            Center = new Vector2(_width * 0.5f, _height * 0.44f),
            Color = Palette[_nextColor++ % Palette.Length]
        };

        for (var index = 0; index < RayCount + MoteCount; index++)
        {
            // 均匀铺角再抖一点，完全等分看着太机械
            var angle = MathF.Tau * index / (RayCount + MoteCount) +
                        (float)(_random.NextDouble() - 0.5) * 0.24f;
            pulse.Direction[index] = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            pulse.Speed[index] = index < RayCount
                ? 210f + (float)_random.NextDouble() * 130f
                : 130f + (float)_random.NextDouble() * 90f;
            pulse.Spin[index] = (float)(_random.NextDouble() - 0.5) * 1.6f;
        }

        _pulses.Add(pulse);
    }

    private void Emit(Pulse pulse)
    {
        var batch = _particles!;
        var t = pulse.Age / Life;
        var fade = (1f - t) * (1f - t);
        var damp = t * (1f - t * 0.35f);

        for (var index = 0; index < RayCount; index++)
        {
            var ray = new GpuParticle
            {
                Position = pulse.Center + pulse.Direction[index] * pulse.Speed[index] * damp,
                Size = 16f + t * 26f,
                Rotation = MathF.Atan2(pulse.Direction[index].Y, pulse.Direction[index].X) + pulse.Spin[index] * t,
                Color = pulse.Color,
                Shape = 5f,
                Fade = fade
            };
            batch.EmitAdditive(ray);
        }

        for (var index = RayCount; index < RayCount + MoteCount; index++)
        {
            var mote = new GpuParticle
            {
                Position = pulse.Center + pulse.Direction[index] * pulse.Speed[index] * damp,
                Size = 5f + t * 7f,
                Color = pulse.Color,
                Shape = 0f,
                Fade = fade * 0.8f
            };
            batch.EmitAdditive(mote);
        }
    }

    public void OnDraw(StageDrawContext draw) { }

    public void Dispose() { }
}
