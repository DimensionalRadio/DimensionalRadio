using System.Runtime.InteropServices;

namespace DimensionalRadio.ShellThumbnail;

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f")]
internal interface IInitializeWithStream
{
    [PreserveSig]
    int Initialize(nint pstream, uint grfMode);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("e357fccd-a995-4576-b01f-234630154e96")]
internal interface IThumbnailProvider
{
    [PreserveSig]
    int GetThumbnail(uint cx, out nint phbmp, out int pdwAlpha);
}

/// <summary>
/// .drvid 特供视频壁纸的 Windows 资源管理器缩略图提供程序（.NET 10 ComHost）。
/// 在初始化时从 IStream 一次性读取并解密封面字节，不持有文件句柄、不落盘明文。
/// </summary>
[ComVisible(true)]
[Guid("6F9A3C7E-4D1B-4E2A-9B8D-7C1E5F2A3B4C")]
[ClassInterface(ClassInterfaceType.None)]
public sealed class DrVidThumbnailProvider : IInitializeWithStream, IThumbnailProvider
{
    private const int S_OK = 0;
    private const int E_FAIL = unchecked((int)0x80004005);
    private const int WTSAT_RGB = 1;

    private byte[]? _coverBytes;

    public int Initialize(nint pstream, uint grfMode)
    {
        _coverBytes = DrVidCoverExtractor.ExtractCover(pstream);
        return _coverBytes is { Length: > 0 } ? S_OK : E_FAIL;
    }

    public int GetThumbnail(uint cx, out nint phbmp, out int pdwAlpha)
    {
        phbmp = 0;
        pdwAlpha = 0;

        var bytes = _coverBytes;
        if (bytes is null || bytes.Length == 0)
            return E_FAIL;

        var hbmp = WicThumbnailDecoder.DecodeToHBitmap(bytes, cx);
        if (hbmp == 0)
            return E_FAIL;

        phbmp = hbmp;
        pdwAlpha = WTSAT_RGB;
        return S_OK;
    }
}
