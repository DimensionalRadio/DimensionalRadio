using DimensionalRadio.Core.Show;

namespace DimensionalRadio.Core.Tests;

/// <summary>判拍跟着壁纸那套参数走：静音不响、起音只打一下、间隔内不补第二下、强低频比弱高频打得更重。</summary>
public class StageBeatDetectorTests
{
    private static float[] Bands(float bass, float mid, float treble)
    {
        var bands = new float[16];
        for (var i = 0; i < 16; i++)
            bands[i] = i < 5 ? bass : i < 11 ? mid : treble;
        return bands;
    }

    [Fact]
    public void 静音拍不响()
    {
        var detector = new StageBeatDetector();
        for (var i = 0; i < 60; i++)
        {
            var sample = detector.Sample(ReadOnlySpan<float>.Empty, 0.033f);
            Assert.Equal(0f, sample.BeatStrength);
            Assert.Equal(0f, sample.Bass);
            Assert.Equal(0f, sample.Energy);
        }
    }

    [Fact]
    public void 起音打一下以后间隔内不补拍()
    {
        var detector = new StageBeatDetector();
        var bands = Bands(0.9f, 0.2f, 0.1f);

        var first = detector.Sample(bands, 0.033f);
        Assert.True(first.BeatStrength > 0.5f, $"第一下应该够重，实际 {first.BeatStrength}");

        // 紧接着的三帧在 0.13 秒内，再响也不该出第二下
        for (var i = 0; i < 3; i++)
            Assert.Equal(0f, detector.Sample(bands, 0.03f).BeatStrength);

        // 过了 0.13 秒，电平还压着底噪线，重新允许起拍
        var later = detector.Sample(bands, 0.05f);
        Assert.True(later.BeatStrength > 0f);
    }

    [Fact]
    public void 低频比高频打得重()
    {
        var low = new StageBeatDetector().Sample(Bands(0.8f, 0.05f, 0.05f), 0.033f);
        var high = new StageBeatDetector().Sample(Bands(0.05f, 0.05f, 0.8f), 0.033f);

        Assert.True(low.BeatStrength > high.BeatStrength);
        Assert.True(low.Bass > high.Bass);
        Assert.True(high.Treble > low.Treble);
    }

    [Fact]
    public void 稳态会落回底噪不再拍()
    {
        var detector = new StageBeatDetector();
        var bands = Bands(0.6f, 0.4f, 0.2f);
        // 开头底噪还没跟上，电平一直压在线上面，会连打几下；两秒后底噪该追平了
        for (var i = 0; i < 40; i++) detector.Sample(bands, 0.05f);

        // 底噪跟上之后，持续不变的信号不该继续当鼓点
        for (var i = 0; i < 10; i++)
            Assert.Equal(0f, detector.Sample(bands, 0.05f).BeatStrength);
    }

    [Fact]
    public void 停声后能量和底噪慢慢回落()
    {
        var detector = new StageBeatDetector();
        detector.Sample(Bands(0.9f, 0.6f, 0.3f), 0.033f);
        var peak = detector.Sample(ReadOnlySpan<float>.Empty, 0.1f);
        var settled = detector.Sample(ReadOnlySpan<float>.Empty, 0.1f);

        Assert.True(peak.Energy > 0f);
        Assert.True(settled.Energy < peak.Energy);
        Assert.Equal(0f, settled.BeatStrength);
    }
}
