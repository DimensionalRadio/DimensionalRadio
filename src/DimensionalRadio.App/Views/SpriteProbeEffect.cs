using System.Numerics;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 图集通道的验证页。三枚印章验旋转和缩放边缘，三只蝴蝶验扇翅和飞行倾斜。
/// 只在 DIMRADIO_FX=sprite 时挂上，跟正式曲目演出互不干扰。
/// </summary>
internal sealed class SpriteProbeEffect : IStageEffect
{
    private const float StampSize = 124f;
    private const float StampScale = 2.3f;
    private const float StampTilt = -20f * MathF.PI / 180f;

    private StageContext? _stage;
    private ParticleBatch? _batch;
    private SpriteAtlas? _atlas;
    private float _time;

    private static readonly int[] StampSlots = [SpriteAtlas.Stamp01, SpriteAtlas.Stamp02, SpriteAtlas.Stamp03];

    public void OnInit(StageContext ctx)
    {
        _stage = ctx;
        _batch = ctx.Particles;
        _atlas = ctx.Atlas;
    }

    public void OnUpdate(float dt, in StageFrame frame)
    {
        _time = frame.Time;
    }

    public void OnDraw(StageDrawContext draw)
    {
        if (_stage is null || _batch is null || _atlas is null || !_atlas.IsReady) return;

        DrawStamps();
        DrawButterflies();
    }

    private void DrawStamps()
    {
        var batch = _batch!;
        var atlas = _atlas!;

        for (var index = 0; index < StampSlots.Length; index++)
        {
            var particle = new GpuParticle
            {
                Position = new Vector2(320f + index * 520f, 420f),
                Size = StampSize * StampScale,
                Rotation = StampTilt,
                Color = Vector4.One,
                Shape = 10f,
                Fade = 1f
            };

            batch.EmitPremulSprite(particle, atlas.Uv(StampSlots[index]));
        }
    }

    private void DrawButterflies()
    {
        var batch = _batch!;
        var atlas = _atlas!;
        var width = _stage!.Width;

        const float duration = 3.2f;
        const float gap = 1.4f;

        for (var index = 0; index < 3; index++)
        {
            var t = (_time - index * 0.9f) % (duration + gap);
            if (t < 0f) t += duration + gap;
            if (t > duration) continue;

            var p = t / duration;
            var dx = (width + 150f) / duration;
            var x = -70f + p * (width + 150f);

            var baseY = 620f + index * 200f;
            const float amp = 46f;
            const float freq = 1.9f;
            var y = baseY + MathF.Sin(t * freq) * amp;
            var dy = MathF.Cos(t * freq) * amp * freq;

            var tilt = MathF.Atan2(dy, dx) + 24f * MathF.PI / 180f;

            const float flapFreq = 9.5f;
            var flap = 0.16f + 0.84f * MathF.Abs(MathF.Cos(t * flapFreq));
            var opacity = p < 0.1f ? p / 0.1f : p > 0.88f ? (1f - p) / 0.12f : 0.92f;

            var particle = new GpuParticle
            {
                Position = new Vector2(x, y),
                Size = 65f,
                Rotation = tilt,
                Color = Vector4.One,
                Shape = 10f,
                Param0 = flap - 1f,
                Fade = opacity
            };

            batch.EmitPremulSprite(particle, atlas.Uv(SpriteAtlas.WingLeft));
            batch.EmitPremulSprite(particle, atlas.Uv(SpriteAtlas.WingRight));
        }
    }

    public void Dispose()
    {
    }
}
