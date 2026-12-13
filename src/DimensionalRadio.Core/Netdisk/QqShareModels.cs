namespace DimensionalRadio.Core.Netdisk;

/// <summary>QQ 分享链接解析失败。消息直接给界面用。</summary>
public sealed class QqShareException(string message) : Exception(message);

/// <summary>解析出来的一个文件。FileName 可能为空；Cookie 是 QQ 邮箱中转站跳转后 CDN 要的 mail5k，下载和预览都得带上。</summary>
public sealed record QqShareFile(string Url, string? FileName = null, long Size = 0, string? Cookie = null);

/// <summary>QQ闪传目录里的一项。目录拿 Id 继续列，文件拿 PhysicalId 取直链。</summary>
public sealed record QqShareEntry(
    string Name,
    string Id,
    bool IsDirectory,
    string? SizeText,
    string? PhysicalId);
