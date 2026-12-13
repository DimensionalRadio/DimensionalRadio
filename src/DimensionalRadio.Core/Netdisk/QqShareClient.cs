namespace DimensionalRadio.Core.Netdisk;

/// <summary>
/// 按域名挑解析器。壁纸中心只需要 ParseAsync，不用自己判断链接是哪家的。
/// 支持 QQ闪传、QQ邮箱中转站、QQ邮箱云盘。
/// </summary>
public sealed class QqShareClient
{
    private readonly QqFlashParser _flash;
    private readonly QqMailParser _mail;

    public QqShareClient(HttpClient? http = null)
    {
        var client = http ?? QqHttp.Shared;
        _flash = new QqFlashParser(client);
        _mail = new QqMailParser(client);
    }

    public static bool IsSupported(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;

        return IsHost(uri, "qfile.qq.com") ||
               IsHost(uri, "wx.mail.qq.com") ||
               IsHost(uri, "iwx.mail.qq.com");
    }

    public Task<QqShareFile> ParseAsync(string shareUrl, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(shareUrl, UriKind.Absolute, out var uri))
            throw new QqShareException("链接格式不对");

        if (IsHost(uri, "qfile.qq.com"))
            return _flash.ParseAsync(shareUrl, cancellationToken);

        if (IsHost(uri, "wx.mail.qq.com") || IsHost(uri, "iwx.mail.qq.com"))
            return _mail.ParseAsync(shareUrl, cancellationToken);

        throw new QqShareException("不支持的链接");
    }

    /// <summary>列 QQ闪传目录；其他分享链接没有目录概念。</summary>
    public Task<IReadOnlyList<QqShareEntry>> ListFlashAsync(
        string shareUrl,
        string? dirId = null,
        CancellationToken cancellationToken = default)
        => _flash.ListAsync(shareUrl, dirId, cancellationToken);

    /// <summary>拿 QQ闪传文件的 physicalId 直接换直链。</summary>
    public Task<string> ResolveFlashAsync(
        string physicalId,
        string? fileName = null,
        CancellationToken cancellationToken = default)
        => _flash.ResolveAsync(physicalId, fileName, cancellationToken);

    private static bool IsHost(Uri uri, string host)
        => uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase);
}
