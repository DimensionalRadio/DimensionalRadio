using System.Numerics;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 二段炸裂烟花。鼓点砸下来先炸一团光，二十几毫秒后火星从中心甩出去，
/// 每颗火星本身是条沿速度方向拉伸的光条，尾巴比头暗。
/// </summary>
internal sealed class FireworkEffect : IStageEffect
{
    private const int SparkCount = 30;
    private const float FirstStage = 0.26f;
    private const float BurstLife = 1.35f;

    private static readonly Vector4[] Palette =
    [
        new(1f, 0.78f, 0.36f, 1f),
        new(0.45f, 0.92f, 1f, 1f),
        new(1f, 0.62f, 0.86f, 1f),
        new(0.72f, 0.68f, 1f, 1f)
    ];

    private sealed class Burst
    {
        public Vector2 Center;
        public float Age;
        public Vector4 Color;
        public readonly Vector2[] Velocity = new Vector2[SparkCount];
        public readonly float[] Length = new float[SparkCount];
    }

    private readonly List<Burst> _bursts = [];
    private readonly Random _random = new(8811);

    private ParticleBatch? _particles;
    private int _width = 1920;
    private int _height = 1080;
    private float _lastBurst = -99f;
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

        if (_active && frame.BeatEnergy > 0.55f && frame.Time - _lastBurst > 1.15f)
        {
            _lastBurst = frame.Time;
            Launch();
        }

        for (var index = _bursts.Count - 1; index >= 0; index--)
        {
            var burst = _bursts[index];
            burst.Age += delta;

            if (burst.Age > BurstLife)
            {
                _bursts.RemoveAt(index);
                continue;
            }

            Emit(burst);
        }
    }

    private void Launch()
    {
        // 落在上半屏偏中，别铺到歌词正中间挡字
        var center = new Vector2(
            0.16f * _width + (float)_random.NextDouble() * 0.68f * _width,
            0.16f * _height + (float)_random.NextDouble() * 0.34f * _height);

        var burst = new Burst
        {
            Center = center,
            Color = Palette[_nextColor++ % Palette.Length]
        };

        for (var index = 0; index < SparkCount; index++)
        {
            var angle = (float)_random.NextDouble() * MathF.Tau;
            var speed = 180f + (float)_random.NextDouble() * 340f;
            burst.Velocity[index] = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * speed;
            burst.Length[index] = 10f + (float)_random.NextDouble() * 18f;
        }

        _bursts.Add(burst);
    }

    private void Emit(Burst burst)
    {
        var batch = _particles!;

        // 第一段：中心白热球，先胀后灭
        if (burst.Age < FirstStage)
        {
            var p = burst.Age / FirstStage;
            var core = new GpuParticle
            {
                Position = burst.Center,
                Size = 16f + p * 74f,
                Color = Vector4.Lerp(Vector4.One, burst.Color, p),
                Shape = 0f,
                Fade = (1f - p) * (1f - p)
            };
            batch.EmitAdditive(core);
        }

        // 第二段：火星从中心甩出，速度带阻尼
        var t = burst.Age - FirstStage;
        if (t < 0f) return;

        var damp = t * (1f - t * 0.42f);
        var fade = Math.Clamp(1f - t / (BurstLife - FirstStage), 0f, 1f);
        fade *= fade;

        for (var index = 0; index < SparkCount; index++)
        {
            var velocity = burst.Velocity[index];
            var length = burst.Length[index] * (0.45f + fade * 0.55f);

            var spark = new GpuParticle
            {
                Position = burst.Center + velocity * damp,
                Size = length,
                Rotation = MathF.Atan2(velocity.Y, velocity.X),
                Color = burst.Color,
                Shape = 2f,
                Param0 = 2.2f / length - 1f,
                Fade = fade * 0.9f
            };

            batch.EmitAdditive(spark);
        }
    }

    public void OnDraw(StageDrawContext draw) { }

    public void Dispose() { }
}
