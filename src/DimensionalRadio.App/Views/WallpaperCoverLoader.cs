using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DimensionalRadio.App.Views;

/// <summary>壁纸封面图的下载和解码，本地文件与网络地址都走这里，同时最多拉 4 张。</summary>
internal static class WallpaperCoverLoader
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly SemaphoreSlim Gate = new(4, 4);

    public static async Task<ImageSource?> LoadAsync(string cover, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(cover)) return null;

        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            var bytes = File.Exists(cover)
                ? await File.ReadAllBytesAsync(cover, token).ConfigureAwait(false)
                : await Http.GetByteArrayAsync(cover, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return await Task.Run(() => Decode(bytes), token).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static ImageSource Decode(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 720;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DimensionalRadio/0.2");
        return client;
    }
}