using System.Runtime.InteropServices;

namespace DimensionalRadio.ShellThumbnail;

/// <summary>
/// 使用 Windows 原生 WIC (windowscodecs.dll) 与 GDI (gdi32.dll) 将内存中的 JPEG/PNG 封面解码并等比缩放为 32bpp HBITMAP。
/// 全程零 WPF / WinForms / System.Drawing 依赖，适配 NativeAOT。
/// </summary>
internal static unsafe class WicThumbnailDecoder
{
    private static readonly Guid CLSID_WICImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid IID_IWICImagingFactory = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
    private static readonly Guid GUID_WICPixelFormat32bppBGRA = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");

    private const uint CLSCTX_INPROC_SERVER = 0x1;
    private const uint WICDecodeMetadataCacheOnDemand = 0x0;
    private const uint WICBitmapInterpolationModeFant = 0x3;
    private const uint WICBitmapDitherTypeNone = 0x0;
    private const uint WICBitmapPaletteTypeCustom = 0x0;
    private const uint DIB_RGB_COLORS = 0;
    private const uint BI_RGB = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(
        nint hdc,
        in BITMAPINFO pbmi,
        uint usage,
        out void* ppvBits,
        nint hSection,
        uint offset);

    [DllImport("gdi32.dll")]
    private static extern int DeleteObject(nint hObject);

    public static nint DecodeToHBitmap(byte[] imageBytes, uint maxDimension)
    {
        if (imageBytes.Length == 0 || maxDimension == 0) return 0;

        nint factory = 0;
        nint wicStream = 0;
        nint decoder = 0;
        nint frame = 0;
        nint scaler = 0;
        nint converter = 0;
        nint hBitmap = 0;

        try
        {
            if (CoCreateInstance(CLSID_WICImagingFactory, 0, CLSCTX_INPROC_SERVER, IID_IWICImagingFactory, out factory) < 0 || factory == 0)
                return 0;

            var factoryVt = *(void***)factory;

            // IWICImagingFactory::CreateStream (slot 14)
            var createStream = (delegate* unmanaged[Stdcall]<nint, nint*, int>)factoryVt[14];
            if (createStream(factory, &wicStream) < 0 || wicStream == 0)
                return 0;

            fixed (byte* imgPtr = imageBytes)
            {
                // IWICStream::InitializeFromMemory (slot 16)
                var streamVt = *(void***)wicStream;
                var initFromMem = (delegate* unmanaged[Stdcall]<nint, byte*, uint, int>)streamVt[16];
                if (initFromMem(wicStream, imgPtr, (uint)imageBytes.Length) < 0)
                    return 0;

                // IWICImagingFactory::CreateDecoderFromStream (slot 4)
                var createDecoder = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, uint, nint*, int>)factoryVt[4];
                if (createDecoder(factory, wicStream, null, WICDecodeMetadataCacheOnDemand, &decoder) < 0 || decoder == 0)
                    return 0;

                // IWICBitmapDecoder::GetFrame (slot 13)
                var decoderVt = *(void***)decoder;
                var getFrame = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)decoderVt[13];
                if (getFrame(decoder, 0, &frame) < 0 || frame == 0)
                    return 0;

                // IWICBitmapSource::GetSize (slot 3)
                uint srcW = 0, srcH = 0;
                var frameVt = *(void***)frame;
                var getSize = (delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)frameVt[3];
                if (getSize(frame, &srcW, &srcH) < 0 || srcW == 0 || srcH == 0)
                    return 0;

                var (dstW, dstH) = ComputeTargetSize(srcW, srcH, maxDimension);

                // IWICImagingFactory::CreateBitmapScaler (slot 11)
                var createScaler = (delegate* unmanaged[Stdcall]<nint, nint*, int>)factoryVt[11];
                if (createScaler(factory, &scaler) < 0 || scaler == 0)
                    return 0;

                // IWICBitmapScaler::Initialize (slot 8)
                var scalerVt = *(void***)scaler;
                var initScaler = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, int>)scalerVt[8];
                if (initScaler(scaler, frame, dstW, dstH, WICBitmapInterpolationModeFant) < 0)
                    return 0;

                // IWICImagingFactory::CreateFormatConverter (slot 10)
                var createConverter = (delegate* unmanaged[Stdcall]<nint, nint*, int>)factoryVt[10];
                if (createConverter(factory, &converter) < 0 || converter == 0)
                    return 0;

                // IWICFormatConverter::Initialize (slot 8)
                var targetFormat = GUID_WICPixelFormat32bppBGRA;
                var converterVt = *(void***)converter;
                var initConverter = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, uint, nint, double, uint, int>)converterVt[8];
                if (initConverter(converter, scaler, &targetFormat, WICBitmapDitherTypeNone, 0, 0.0, WICBitmapPaletteTypeCustom) < 0)
                    return 0;

                var stride = checked(dstW * 4u);
                var bufferSize = checked(stride * dstH);

                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)sizeof(BITMAPINFOHEADER),
                        biWidth = (int)dstW,
                        biHeight = -(int)dstH, // top-down DIB
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = BI_RGB,
                        biSizeImage = bufferSize
                    }
                };

                hBitmap = CreateDIBSection(0, bmi, DIB_RGB_COLORS, out var bits, 0, 0);
                if (hBitmap == 0 || bits == null)
                    return 0;

                // IWICBitmapSource::CopyPixels (slot 7)
                var copyPixels = (delegate* unmanaged[Stdcall]<nint, void*, uint, uint, void*, int>)converterVt[7];
                if (copyPixels(converter, null, stride, bufferSize, bits) < 0)
                {
                    DeleteObject(hBitmap);
                    hBitmap = 0;
                    return 0;
                }

                return hBitmap;
            }
        }
        catch
        {
            if (hBitmap != 0) DeleteObject(hBitmap);
            return 0;
        }
        finally
        {
            ReleaseCom(converter);
            ReleaseCom(scaler);
            ReleaseCom(frame);
            ReleaseCom(decoder);
            ReleaseCom(wicStream);
            ReleaseCom(factory);
        }
    }

    private static (uint Width, uint Height) ComputeTargetSize(uint srcW, uint srcH, uint maxDim)
    {
        if (srcW <= maxDim && srcH <= maxDim)
            return (srcW, srcH);

        var scale = Math.Min((double)maxDim / srcW, (double)maxDim / srcH);
        var w = Math.Max(1u, (uint)Math.Round(srcW * scale));
        var h = Math.Max(1u, (uint)Math.Round(srcH * scale));
        return (w, h);
    }

    private static void ReleaseCom(nint ptr)
    {
        if (ptr == 0) return;
        var vt = *(void***)ptr;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)vt[2];
        release(ptr);
    }
}
