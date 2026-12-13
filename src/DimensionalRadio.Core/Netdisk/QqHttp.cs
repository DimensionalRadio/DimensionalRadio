using System.Net;

namespace DimensionalRadio.Core.Netdisk;

/// <summary>QQ 分享接口共用一条连接池；超时和自动解压只配一次。</summary>
internal static class QqHttp
{
    public static readonly HttpClient Shared = Create();

    private static HttpClient Create()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true
        };

        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public static async Task<string> GetStringAsync(HttpClient http, string url, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new QqShareException($"请求失败，状态码: {(int)response.StatusCode}");

        return body;
    }
}
