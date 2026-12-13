using System.Numerics;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 戒尺模板里那几块会呼吸的灰白方块。铺在四周，中间留给歌词，
/// 靠透明纱一样的低 alpha 压暗壁纸，不做实心块。
/// </summary>
internal sealed class RulerBlocksEffect : IStageEffect
{
    private const int Count = 8;

    private static readonly Vector2[] Slots =
    [
        new(0.12f, 0.18f), new(0.30f, 0.12f), new(0.70f, 0.10f), new(0.88f, 0.22f),
        new(0.10f, 0.70f), new(0.26f, 0.88f), new(0.74f, 0.86f), new(0.90f, 0.66f)
    ];

    private readonly float[] _baseSize = new float[Count];
    private readonly float[] _phase = new float[Count];
    private readonly float[] _tone = new float[Count];

    private ParticleBatch? _particles;
    private float _width = 1920f;
    private float _height = 1080f;
    private bool _active = true;

    public bool IsActive => _active;

    public void OnInit(StageContext ctx)
    {
        _particles = ctx.Particles;
        _width = ctx.Width;
        _height = ctx.Height;

        var random = new Random(7213);
        for (var index = 0; index < Count; index++)
        {
            _baseSize[index] = 110f + (float)random.NextDouble() * 260f;
            _phase[index] = (float)random.NextDouble() * MathF.Tau;
            _tone[index] = 0.86f + (float)random.NextDouble() * 0.14f;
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

        for (var index = 0; index < Count; index++)
        {
            var breathe = 0.80f + 0.20f * MathF.Sin(frame.Time * 0.35f + _phase[index]);
            var tone = _tone[index];

            var block = new GpuParticle
            {
                Position = new Vector2(Slots[index].X * _width, Slots[index].Y * _height),
                Size = _baseSize[index] * breathe,
                Color = new Vector4(tone, tone, MathF.Min(1f, tone * 1.04f), 1f),
                Shape = 6f,
                Fade = 0.085f
            };
            _particles.EmitPremul(block);
        }
    }

    public void OnDraw(StageDrawContext draw) { }

    public void Dispose() { }
}
