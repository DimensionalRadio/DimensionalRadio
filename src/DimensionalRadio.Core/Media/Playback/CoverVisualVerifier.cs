using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;

namespace DimensionalRadio.Core.Media.Playback;

/// <summary>两张封面的 16×16 视觉指纹比对结果。</summary>
public readonly record struct CoverMatchScore(double MeanAbsDiff, double Pearson, bool LowVariance)
{
    public bool IsMatch => LowVariance
        ? MeanAbsDiff <= 22.0
        : MeanAbsDiff <= 18.0 || (Pearson >= 0.80 && MeanAbsDiff <= 38.0);
}

/// <summary>
/// 缩略图视觉指纹验真器：把播放器原图和搜索到的高清候选都缩到 16×16 比对 RGB 分布。
/// 同一张图的高清版与模糊缩略图在 16×16 下高度一致，错配成别的专辑或翻唱图时直接拦下。
/// </summary>
internal static class CoverVisualVerifier
{
    private const uint SampleSize = 16;
    private const int ChannelCount = (int)(SampleSize * SampleSize * 3);

    public static async Task<CoverMatchScore?> CompareAsync(byte[] sourceBytes, byte[] candidateBytes)
    {
        try
        {
            var a = await ExtractRgbSampleAsync(sourceBytes).ConfigureAwait(false);
            if (a is null) return null;

            var b = await ExtractRgbSampleAsync(candidateBytes).ConfigureAwait(false);
            if (b is null) return null;

            return ComputeScore(a, b);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<byte[]?> ExtractRgbSampleAsync(byte[] imageBytes)
    {
        using var stream = new MemoryStream(imageBytes, writable: false);
        using var ras = stream.AsRandomAccessStream();

        var decoder = await BitmapDecoder.CreateAsync(ras).AsTask().ConfigureAwait(false);
        var transform = new BitmapTransform
        {
            ScaledWidth = SampleSize,
            ScaledHeight = SampleSize,
            InterpolationMode = BitmapInterpolationMode.Linear
        };

        var pixels = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            transform,
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);

        var bgra = pixels.DetachPixelData();
        if (bgra.Length < SampleSize * SampleSize * 4) return null;

        var rgb = new byte[ChannelCount];
        var dst = 0;
        for (var i = 0; i < bgra.Length && dst + 2 < rgb.Length; i += 4)
        {
            rgb[dst++] = bgra[i + 2];
            rgb[dst++] = bgra[i + 1];
            rgb[dst++] = bgra[i];
        }

        return rgb;
    }

    private static CoverMatchScore ComputeScore(byte[] a, byte[] b)
    {
        double sumAbs = 0;
        double sumA = 0;
        double sumB = 0;

        for (var i = 0; i < ChannelCount; i++)
        {
            var va = a[i];
            var vb = b[i];
            sumAbs += Math.Abs(va - vb);
            sumA += va;
            sumB += vb;
        }

        var meanA = sumA / ChannelCount;
        var meanB = sumB / ChannelCount;

        double cov = 0;
        double varA = 0;
        double varB = 0;

        for (var i = 0; i < ChannelCount; i++)
        {
            var da = a[i] - meanA;
            var db = b[i] - meanB;
            cov += da * db;
            varA += da * da;
            varB += db * db;
        }

        var meanVarA = varA / ChannelCount;
        var meanVarB = varB / ChannelCount;
        var lowVariance = meanVarA < 16.0 || meanVarB < 16.0;
        var pearson = (varA > 0 && varB > 0) ? cov / Math.Sqrt(varA * varB) : 0.0;

        return new CoverMatchScore(sumAbs / ChannelCount, pearson, lowVariance);
    }
}
