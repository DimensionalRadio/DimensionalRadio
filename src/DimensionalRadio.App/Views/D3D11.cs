using System.Runtime.InteropServices;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 手写 D3D11 调用的集散地。
/// vtable 索引全是反编译 Vortice + 实机打出来的，和头文件里的声明顺序对不上，别照着数。
/// </summary>
internal static class D3D11
{
    public const uint TopologyTriangleList = 4;
    public const uint FormatBgra8 = 87;
    public const uint UsageRenderTargetOutput = 0x20;
    public const uint SwapEffectFlipSequential = 3;
    public const uint AlphaModePremultiplied = 1;

    private const int UsageDynamic = 2;
    private const uint BindFlagConstantBuffer = 0x04;
    private const uint BindFlagShaderResource = 0x08;
    private const uint MiscBufferStructured = 0x40;
    private const int CpuAccessWrite = 0x10000;
    private const int MapWriteDiscard = 4;

    private const int BlendZero = 1;
    private const int BlendOne = 2;
    private const int BlendInvSrcAlpha = 6;
    private const int BlendOpAdd = 1;
    private const byte WriteRgb = 0x07;
    private const byte WriteRgba = 0x0F;

    /// <summary>普通预乘半透明：RGB 和 Alpha 都按预乘算。</summary>
    public static IntPtr CreatePremultipliedBlend(IntPtr device) =>
        CreateBlendState(device, BlendOne, BlendInvSrcAlpha, BlendOne, BlendInvSrcAlpha, WriteRgba);

    /// <summary>发光叠加：RGB 直接相加，Alpha 位不写，DWM 那边拿到的就是纯加色。</summary>
    public static IntPtr CreateAdditiveBlend(IntPtr device) =>
        CreateBlendState(device, BlendOne, BlendOne, BlendZero, BlendOne, WriteRgb);

    /// <summary>
    /// 双面可见的光栅化状态。粒子四边形随旋转翻面时绕序会反转，
    /// 不关背面剔除就会出现整片粒子凭空闪掉。
    /// </summary>
    public static IntPtr CreateCullNoneRasterizer(IntPtr device)
    {
        var desc = new RasterizerDesc
        {
            FillMode = 3,        // 实心
            CullMode = 1,        // 正反两面都不剔
            DepthClipEnable = 1
        };

        var result = Vt<CreateRasterizerStateDelegate>(device, 22)(device, ref desc, out var state);
        return result == 0 ? state : IntPtr.Zero;
    }

    public static void SetRasterizer(IntPtr context, IntPtr state) =>
        Vt<SetRasterizerStateDelegate>(context, 43)(context, state);

    public static IntPtr CreateConstantBuffer(IntPtr device, int byteWidth)
    {
        var desc = new BufferDesc
        {
            ByteWidth = (uint)byteWidth,
            Usage = UsageDynamic,
            BindFlags = BindFlagConstantBuffer,
            CPUAccessFlags = CpuAccessWrite
        };

        var result = Vt<CreateBufferDelegate>(device, 3)(device, ref desc, IntPtr.Zero, out var buffer);
        return result == 0 ? buffer : IntPtr.Zero;
    }

    public static bool UpdateConstantBuffer(IntPtr context, IntPtr buffer, byte[] data) =>
        UpdateBuffer(context, buffer, data);

    /// <summary>动态缓冲整块覆写。只传有效长度，别把整个数组刷进去。</summary>
    public static bool UpdateBuffer(IntPtr context, IntPtr buffer, byte[] data, int length = 0)
    {
        if (buffer == IntPtr.Zero) return false;

        var size = length > 0 ? Math.Min(length, data.Length) : data.Length;
        var result = Vt<MapDelegate>(context, 14)(context, buffer, 0, MapWriteDiscard, 0, out var mapped);
        if (result != 0) return false;

        Marshal.Copy(data, 0, mapped.Data, size);
        Vt<UnmapDelegate>(context, 15)(context, buffer, 0);
        return true;
    }

    /// <summary>结构化缓冲：给 StructuredBuffer&lt;T&gt; 当数据源用。</summary>
    public static IntPtr CreateStructuredBuffer(IntPtr device, int stride, int count)
    {
        var desc = new BufferDesc
        {
            ByteWidth = (uint)(stride * count),
            Usage = UsageDynamic,
            BindFlags = BindFlagShaderResource,
            CPUAccessFlags = CpuAccessWrite,
            MiscFlags = MiscBufferStructured,
            StructureByteStride = (uint)stride
        };

        var result = Vt<CreateBufferDelegate>(device, 3)(device, ref desc, IntPtr.Zero, out var buffer);
        return result == 0 ? buffer : IntPtr.Zero;
    }

    public static IntPtr CreateStructuredBufferView(IntPtr device, IntPtr buffer, int count)
    {
        if (buffer == IntPtr.Zero) return IntPtr.Zero;

        var desc = new ShaderResourceViewDesc
        {
            Format = 0,                      // DXGI_FORMAT_UNKNOWN，结构化缓冲必须留空
            ViewDimension = 1,               // D3D11_SRV_DIMENSION_BUFFER
            NumElements = (uint)count
        };

        var result = Vt<CreateShaderResourceViewDelegate>(device, 7)(device, buffer, ref desc, out var view);
        return result == 0 ? view : IntPtr.Zero;
    }

    /// <summary>把结构化缓冲挂到顶点着色器的 t0。槽位 25 是 VSSetShaderResources。</summary>
    public static void BindVertexResource(IntPtr context, IntPtr view)
    {
        var slot = view;
        Vt<SetShaderResourcesDelegate>(context, 25)(context, 0, 1, ref slot);
    }

    public static void BindConstantBuffer(IntPtr context, IntPtr buffer)
    {
        var slot = buffer;
        Vt<SetConstantBuffersDelegate>(context, 7)(context, 0, 1, ref slot);   // VS
        Vt<SetConstantBuffersDelegate>(context, 16)(context, 0, 1, ref slot);  // PS
    }

    /// <summary>只给像素着色器用的私有常量，全屏效果走 b1。</summary>
    public static void BindPixelConstantBuffer(IntPtr context, uint slot, IntPtr buffer)
    {
        var handle = buffer;
        Vt<SetConstantBuffersDelegate>(context, 16)(context, slot, 1, ref handle);
    }

    public static void ClearRenderTarget(IntPtr context, IntPtr view, float[] color) =>
        Vt<ClearRenderTargetViewDelegate>(context, 50)(context, view, color);

    public static void SetRenderTarget(IntPtr context, IntPtr view)
    {
        var slot = view;
        Vt<SetRenderTargetsDelegate>(context, 33)(context, 1, ref slot, IntPtr.Zero);
    }

    public static void UnbindRenderTarget(IntPtr context)
    {
        var empty = IntPtr.Zero;
        Vt<SetRenderTargetsDelegate>(context, 33)(context, 0, ref empty, IntPtr.Zero);
    }

    public static void SetViewport(IntPtr context, int width, int height)
    {
        // 不设 viewport 光栅化会把所有东西裁掉，画了也白画
        var viewport = new Viewport
        {
            Width = Math.Max(1, width),
            Height = Math.Max(1, height),
            MaxDepth = 1f
        };
        Vt<SetViewportsDelegate>(context, 44)(context, 1, ref viewport);
    }

    public static void SetBlendState(IntPtr context, IntPtr state) =>
        Vt<SetBlendStateDelegate>(context, 35)(context, state, IntPtr.Zero, 0xFFFFFFFF);

    /// <summary>静态 BGRA8 贴图，像素按行紧密排列。给图集用。</summary>
    public static IntPtr CreateTexture2D(IntPtr device, int width, int height, byte[] pixels)
    {
        var desc = new Texture2DDesc
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = FormatBgra8,
            SampleDesc = new SampleDesc { Count = 1, Quality = 0 },
            Usage = 0,                    // DEFAULT：初始化后不再改
            BindFlags = BindFlagShaderResource,
            CPUAccessFlags = 0,
            MiscFlags = 0
        };

        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var data = new SubresourceData
            {
                SysMem = handle.AddrOfPinnedObject(),
                SysMemPitch = (uint)(width * 4),
                SysMemSlicePitch = (uint)(width * height * 4)
            };

            var result = Vt<CreateTexture2DDelegate>(device, 5)(device, ref desc, ref data, out var texture);
            return result == 0 ? texture : IntPtr.Zero;
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>贴图的 SRV，固定完整 mip 链第一级。</summary>
    public static IntPtr CreateTextureView(IntPtr device, IntPtr texture)
    {
        if (texture == IntPtr.Zero) return IntPtr.Zero;

        var desc = new TextureSrvDesc
        {
            Format = FormatBgra8,
            ViewDimension = 4,            // D3D11_SRV_DIMENSION_TEXTURE2D
            MostDetailedMip = 0,
            MipLevels = 1
        };

        var result = Vt<CreateTextureViewDelegate>(device, 7)(device, texture, ref desc, out var view);
        return result == 0 ? view : IntPtr.Zero;
    }

    /// <summary>线性过滤 + 三轴 clamp。图集采样靠它，越界不会串到隔壁图元。</summary>
    public static IntPtr CreateLinearSampler(IntPtr device)
    {
        var desc = new SamplerDesc
        {
            Filter = 0x15,                // MIN_MAG_MIP_LINEAR
            AddressU = 3,                 // D3D11_TEXTURE_ADDRESS_CLAMP
            AddressV = 3,
            AddressW = 3,
            MaxAnisotropy = 1,
            ComparisonFunc = 8,           // ALWAYS
            MinLod = 0f,
            MaxLod = float.MaxValue
        };

        var result = Vt<CreateSamplerStateDelegate>(device, 23)(device, ref desc, out var state);
        return result == 0 ? state : IntPtr.Zero;
    }

    /// <summary>像素着色器的 t 槽。槽位 8 是 PSSetShaderResources。</summary>
    public static void SetPixelResource(IntPtr context, uint slot, IntPtr view)
    {
        var handle = view;
        Vt<SetShaderResourcesDelegate>(context, 8)(context, slot, 1, ref handle);
    }

    /// <summary>像素着色器的 s 槽。槽位 10 是 PSSetSamplers。</summary>
    public static void SetPixelSampler(IntPtr context, uint slot, IntPtr sampler)
    {
        var handle = sampler;
        Vt<SetSamplersDelegate>(context, 10)(context, slot, 1, ref handle);
    }

    /// <summary>全屏三角形，顶点靠 SV_VertexID 生成，不需要顶点缓冲和输入布局。</summary>
    public static void DrawFullscreen(IntPtr context, IntPtr vertexShader, IntPtr pixelShader, int width, int height) =>
        DrawVertices(context, vertexShader, pixelShader, 3, width, height);

    /// <summary>不绑顶点缓冲，直接按顶点数画。粒子的顶点由 SV_VertexID 现场拼。</summary>
    public static void DrawVertices(IntPtr context, IntPtr vertexShader, IntPtr pixelShader, int vertexCount,
        int width, int height, int startVertex = 0)
    {
        SetViewport(context, width, height);
        Vt<SetTopologyDelegate>(context, 24)(context, TopologyTriangleList);
        Vt<SetShaderDelegate>(context, 11)(context, vertexShader, IntPtr.Zero, 0);   // VSSetShader
        Vt<SetShaderDelegate>(context, 9)(context, pixelShader, IntPtr.Zero, 0);     // PSSetShader
        Vt<DrawDelegate>(context, 13)(context, (uint)vertexCount, (uint)startVertex);
    }

    public static int Present(IntPtr swapChain, uint syncInterval, uint flags) =>
        Vt<PresentDelegate>(swapChain, 8)(swapChain, syncInterval, flags);

    public static int ResizeBuffers(IntPtr swapChain, uint bufferCount, uint width, uint height) =>
        Vt<ResizeBuffersDelegate>(swapChain, 13)(swapChain, bufferCount, width, height, 0, 0);

    /// <summary>CreatePixelShader 的槽位是 15，14 是带流输出的几何着色器，传错直接崩进程。</summary>
    public static IntPtr CreateShader(IntPtr device, bool pixel, IntPtr bytecode, UIntPtr length)
    {
        var index = pixel ? 15 : 12;
        var result = Vt<CreateShaderDelegate>(device, index)(device, bytecode, length, IntPtr.Zero, out var shader);
        return result == 0 ? shader : IntPtr.Zero;
    }

    public static IntPtr BlobPointer(IntPtr blob) => Vt<BlobPointerDelegate>(blob, 3)(blob);

    public static UIntPtr BlobLength(IntPtr blob) => Vt<BlobLengthDelegate>(blob, 4)(blob);

    /// <summary>建一张只能给 DirectComposition 用的交换链，DWM 那边按预乘 Alpha 合成。</summary>
    public static IntPtr CreateCompositionSwapChain(IntPtr dxgiDevice, IntPtr device, int width, int height)
    {
        var iidFactory2 = new Guid("50C83A1C-E072-4C48-87B0-3630FA36A6D0");
        if (Vt<GetAdapterDelegate>(dxgiDevice, 7)(dxgiDevice, out var adapter) != 0 || adapter == IntPtr.Zero)
            return IntPtr.Zero;

        var factory = IntPtr.Zero;
        try
        {
            if (Vt<GetParentDelegate>(adapter, 6)(adapter, ref iidFactory2, out factory) != 0 || factory == IntPtr.Zero)
                return IntPtr.Zero;

            var desc = new SwapChainDesc1
            {
                Width = (uint)Math.Max(1, width),
                Height = (uint)Math.Max(1, height),
                Format = FormatBgra8,
                SampleDesc = new SampleDesc { Count = 1 },
                BufferUsage = UsageRenderTargetOutput,
                BufferCount = 2,
                Scaling = 0,                       // DXGI_SCALING_STRETCH，合成用链只认这个
                SwapEffect = SwapEffectFlipSequential,
                AlphaMode = AlphaModePremultiplied
            };

            // 槽位是 24，不是按头文件顺序推出来的 17，用 17 会返回 0x88760873
            var result = Vt<CreateSwapChainForCompositionDelegate>(factory, 24)(
                factory, device, ref desc, IntPtr.Zero, out var swapChain);
            return result == 0 ? swapChain : IntPtr.Zero;
        }
        finally
        {
            if (factory != IntPtr.Zero) Marshal.Release(factory);
            Marshal.Release(adapter);
        }
    }

    public static IntPtr GetBackBuffer(IntPtr swapChain)
    {
        var iidTexture2D = new Guid("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
        if (Vt<GetBufferDelegate>(swapChain, 9)(swapChain, 0, ref iidTexture2D, out var surface) != 0)
            return IntPtr.Zero;

        return surface;
    }

    public static IntPtr CreateRenderTargetView(IntPtr device, IntPtr resource) =>
        resource != IntPtr.Zero &&
        Vt<CreateRenderTargetViewDelegate>(device, 9)(device, resource, IntPtr.Zero, out var view) == 0
            ? view
            : IntPtr.Zero;

    /// <summary>获取交换链 BackBuffer 并创建 RTV，完成后立即释放 BackBuffer COM 引用避免 ResizeBuffers 失败。</summary>
    public static IntPtr CreateBackBufferRenderTargetView(IntPtr device, IntPtr swapChain)
    {
        var backBuffer = GetBackBuffer(swapChain);
        if (backBuffer == IntPtr.Zero) return IntPtr.Zero;

        try
        {
            return CreateRenderTargetView(device, backBuffer);
        }
        finally
        {
            Marshal.Release(backBuffer);
        }
    }

    private static IntPtr CreateBlendState(IntPtr device, int srcBlend, int destBlend,
        int srcBlendAlpha, int destBlendAlpha, byte writeMask)
    {
        var target = new RenderTargetBlendDesc
        {
            BlendEnable = 1,
            SrcBlend = srcBlend,
            DestBlend = destBlend,
            BlendOp = BlendOpAdd,
            SrcBlendAlpha = srcBlendAlpha,
            DestBlendAlpha = destBlendAlpha,
            BlendOpAlpha = BlendOpAdd,
            RenderTargetWriteMask = writeMask
        };

        var desc = new BlendDesc { RenderTarget = new RenderTargetBlendDesc[8] };
        desc.RenderTarget[0] = target;

        var result = Vt<CreateBlendStateDelegate>(device, 20)(device, ref desc, out var state);
        return result == 0 ? state : IntPtr.Zero;
    }

    private static T Vt<T>(IntPtr instance, int index) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), index * IntPtr.Size));

    [StructLayout(LayoutKind.Sequential)]
    private struct SampleDesc
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SwapChainDesc1
    {
        public uint Width;
        public uint Height;
        public uint Format;
        public int Stereo;
        public SampleDesc SampleDesc;
        public uint BufferUsage;
        public uint BufferCount;
        public uint Scaling;
        public uint SwapEffect;
        public uint AlphaMode;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShaderResourceViewDesc
    {
        public uint Format;
        public int ViewDimension;
        public uint FirstElement;
        public uint NumElements;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferDesc
    {
        public uint ByteWidth;
        public int Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
        public uint StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MappedResource
    {
        public IntPtr Data;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Viewport
    {
        public float X;
        public float Y;
        public float Width;
        public float Height;
        public float MinDepth;
        public float MaxDepth;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Texture2DDesc
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public SampleDesc SampleDesc;
        public int Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SubresourceData
    {
        public IntPtr SysMem;
        public uint SysMemPitch;
        public uint SysMemSlicePitch;
    }

    /// <summary>SRV 描述里 union 按最大值补齐，整体 24 字节，别按 20 传。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct TextureSrvDesc
    {
        public uint Format;
        public int ViewDimension;
        public uint MostDetailedMip;
        public uint MipLevels;
        public uint Pad0;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SamplerDesc
    {
        public int Filter;
        public int AddressU;
        public int AddressV;
        public int AddressW;
        public float MipLodBias;
        public uint MaxAnisotropy;
        public int ComparisonFunc;
        public float BorderR;
        public float BorderG;
        public float BorderB;
        public float BorderA;
        public float MinLod;
        public float MaxLod;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RasterizerDesc
    {
        public int FillMode;
        public int CullMode;
        public int FrontCounterClockwise;
        public int DepthBias;
        public float DepthBiasClamp;
        public float SlopeScaledDepthBias;
        public int DepthClipEnable;
        public int ScissorEnable;
        public int MultisampleEnable;
        public int AntialiasedLineEnable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenderTargetBlendDesc
    {
        public int BlendEnable;
        public int SrcBlend;
        public int DestBlend;
        public int BlendOp;
        public int SrcBlendAlpha;
        public int DestBlendAlpha;
        public int BlendOpAlpha;
        public byte RenderTargetWriteMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendDesc
    {
        public int AlphaToCoverageEnable;
        public int IndependentBlendEnable;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public RenderTargetBlendDesc[] RenderTarget;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateBufferDelegate(IntPtr device, ref BufferDesc desc, IntPtr initialData, out IntPtr buffer);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int MapDelegate(IntPtr context, IntPtr resource, uint subresource, int mapType, uint mapFlags,
        out MappedResource mapped);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UnmapDelegate(IntPtr context, IntPtr resource, uint subresource);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetConstantBuffersDelegate(IntPtr context, uint startSlot, uint numBuffers, ref IntPtr buffers);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ClearRenderTargetViewDelegate(IntPtr context, IntPtr view, float[] color);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetRenderTargetsDelegate(IntPtr context, uint count, ref IntPtr views, IntPtr depthStencil);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetViewportsDelegate(IntPtr context, uint count, ref Viewport viewport);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetBlendStateDelegate(IntPtr context, IntPtr state, IntPtr blendFactor, uint sampleMask);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetTopologyDelegate(IntPtr context, uint topology);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetShaderDelegate(IntPtr context, IntPtr shader, IntPtr instances, uint count);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void DrawDelegate(IntPtr context, uint vertexCount, uint startVertex);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PresentDelegate(IntPtr swapChain, uint syncInterval, uint flags);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ResizeBuffersDelegate(IntPtr swapChain, uint bufferCount, uint width, uint height,
        uint newFormat, uint swapChainFlags);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateBlendStateDelegate(IntPtr device, ref BlendDesc desc, out IntPtr state);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateRasterizerStateDelegate(IntPtr device, ref RasterizerDesc desc, out IntPtr state);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetRasterizerStateDelegate(IntPtr context, IntPtr state);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateShaderDelegate(IntPtr device, IntPtr bytecode, UIntPtr length,
        IntPtr classLinkage, out IntPtr shader);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr BlobPointerDelegate(IntPtr blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate UIntPtr BlobLengthDelegate(IntPtr blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAdapterDelegate(IntPtr dxgiDevice, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetParentDelegate(IntPtr obj, ref Guid iid, out IntPtr parent);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateSwapChainForCompositionDelegate(IntPtr factory, IntPtr device,
        ref SwapChainDesc1 desc, IntPtr restrictToOutput, out IntPtr swapChain);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetBufferDelegate(IntPtr swapChain, uint buffer, ref Guid iid, out IntPtr surface);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateRenderTargetViewDelegate(IntPtr device, IntPtr resource, IntPtr desc, out IntPtr view);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateShaderResourceViewDelegate(IntPtr device, IntPtr resource,
        ref ShaderResourceViewDesc desc, out IntPtr view);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetShaderResourcesDelegate(IntPtr context, uint startSlot, uint numViews, ref IntPtr views);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTexture2DDelegate(IntPtr device, ref Texture2DDesc desc, ref SubresourceData data,
        out IntPtr texture);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTextureViewDelegate(IntPtr device, IntPtr resource, ref TextureSrvDesc desc,
        out IntPtr view);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateSamplerStateDelegate(IntPtr device, ref SamplerDesc desc, out IntPtr state);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetSamplersDelegate(IntPtr context, uint startSlot, uint numSamplers, ref IntPtr samplers);
}
