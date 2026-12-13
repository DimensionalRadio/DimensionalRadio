using System.Runtime.InteropServices;
using System.Text;
using DimensionalRadio.Core;

namespace DimensionalRadio.App.Views;

/// <summary>把 HLSL 源码编成着色器对象。编译失败返回 IntPtr.Zero，原因写日志。</summary>
internal static class ShaderCompiler
{
    // 5.0 起才认 StructuredBuffer，4.0 编粒子着色器会直接报错
    public static IntPtr CompileVertex(IntPtr device, string hlsl) => Compile(device, hlsl, "VSMain", "vs_5_0", false);

    public static IntPtr CompilePixel(IntPtr device, string hlsl) => Compile(device, hlsl, "PSMain", "ps_5_0", true);

    /// <summary>一个 hlsl 里放多个像素入口时用这个，比如全屏叠加层的发光 Pass 和黑边 Pass。</summary>
    public static IntPtr CompilePixel(IntPtr device, string hlsl, string entry) =>
        Compile(device, hlsl, entry, "ps_5_0", true);

    private static IntPtr Compile(IntPtr device, string hlsl, string entry, string target, bool pixel)
    {
        var source = Encoding.ASCII.GetBytes(hlsl);

        var result = D3DCompile(source, (UIntPtr)source.Length, "stage-effect.hlsl", IntPtr.Zero, IntPtr.Zero,
            entry, target, 0, 0, out var blob, out var error);

        if (result != 0)
        {
            // pErrorMsgs 回的是 ID3DBlob，得先拿到里面的字符指针，不能直接当字符串读
            var reason = error == IntPtr.Zero
                ? "编译器没给原因"
                : Marshal.PtrToStringAnsi(D3D11.BlobPointer(error)) ?? string.Empty;

            if (error != IntPtr.Zero) Marshal.Release(error);
            if (blob != IntPtr.Zero) Marshal.Release(blob);
            RadioLog.Warn($"演出特效：{entry} 编译失败 {reason}");
            return IntPtr.Zero;
        }

        if (error != IntPtr.Zero) Marshal.Release(error);

        var shader = D3D11.CreateShader(device, pixel, D3D11.BlobPointer(blob), D3D11.BlobLength(blob));
        if (blob != IntPtr.Zero) Marshal.Release(blob);
        return shader;
    }

    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(byte[] source, UIntPtr sourceSize, string sourceName,
        IntPtr defines, IntPtr include, string entrypoint, string target,
        uint flags1, uint flags2, out IntPtr code, out IntPtr errorMessages);
}
