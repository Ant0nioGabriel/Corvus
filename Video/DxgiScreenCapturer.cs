using System;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using GdiBitmap = System.Drawing.Bitmap;
using GdiImageLockMode = System.Drawing.Imaging.ImageLockMode;
using GdiPixelFormat = System.Drawing.Imaging.PixelFormat;
using GdiRectangle = System.Drawing.Rectangle;

namespace Corvus.Video;

/// <summary>
/// Captura de tela acelerada por GPU via Direct3D 11 + DXGI Desktop Duplication (IDXGIOutputDuplication).
/// Substitui o GDI CopyFromScreen para monitores inteiros.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class DxgiScreenCapturer : IDisposable
{
    private const uint D3d11SdkVersion = 7;
    private const int D3dDriverTypeHardware = 1;
    private const uint D3d11UsageStaging = 3;
    private const uint D3d11CpuAccessRead = 0x20000;
    private const int DxgiErrorWaitTimeout = unchecked((int)0x887A0027);
    private const int DxgiErrorAccessLost = unchecked((int)0x887A0026);

    private static readonly Guid IidId3d11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IidIdxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IidIdxgiOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _stagingTexture;
    private int _width;
    private int _height;
    private bool _hasLastFrame;

    public int Width => _width;
    public int Height => _height;

    public bool TryInitialize(int targetX, int targetY, int targetWidth, int targetHeight)
    {
        Dispose();

        try
        {
            var featureLevels = new[] { 0xB100, 0xB000, 0xA100, 0xA000 }; // 11.1, 11.0, 10.1, 10.0
            var hr = D3D11CreateDevice(
                IntPtr.Zero,
                D3dDriverTypeHardware,
                IntPtr.Zero,
                0,
                featureLevels,
                (uint)featureLevels.Length,
                D3d11SdkVersion,
                out _device,
                out _,
                out _context);

            if (hr < 0 || _device is null || _context is null)
            {
                Dispose();
                return false;
            }

            if (_device is not IDXGIDevice dxgiDevice)
            {
                var iidDev = IidIdxgiDevice;
                var devPtr = Marshal.GetIUnknownForObject(_device);
                try
                {
                    Marshal.QueryInterface(devPtr, in iidDev, out var dxgiPtr);
                    dxgiDevice = (IDXGIDevice)Marshal.GetObjectForIUnknown(dxgiPtr);
                    Marshal.Release(dxgiPtr);
                }
                finally
                {
                    Marshal.Release(devPtr);
                }
            }

            if (dxgiDevice.GetAdapter(out var adapter) < 0 || adapter is null)
            {
                Dispose();
                return false;
            }

            try
            {
                IDXGIOutput? matchedOutput = null;
                IDXGIOutput? firstOutput = null;

                for (uint i = 0; adapter.EnumOutputs(i, out var output) >= 0 && output is not null; i++)
                {
                    firstOutput ??= output;
                    output.GetDesc(out var desc);
                    var ox = desc.DesktopCoordinates.Left;
                    var oy = desc.DesktopCoordinates.Top;
                    var ow = desc.DesktopCoordinates.Right - ox;
                    var oh = desc.DesktopCoordinates.Bottom - oy;

                    if (ox == targetX && oy == targetY && ow == targetWidth && oh == targetHeight)
                    {
                        matchedOutput = output;
                        break;
                    }

                    if (!ReferenceEquals(output, firstOutput))
                    {
                        Marshal.ReleaseComObject(output);
                    }
                }

                matchedOutput ??= firstOutput;
                if (matchedOutput is null)
                {
                    Dispose();
                    return false;
                }

                try
                {
                    matchedOutput.GetDesc(out var chosenDesc);
                    _width = chosenDesc.DesktopCoordinates.Right - chosenDesc.DesktopCoordinates.Left;
                    _height = chosenDesc.DesktopCoordinates.Bottom - chosenDesc.DesktopCoordinates.Top;

                    if (_width <= 0 || _height <= 0)
                    {
                        Dispose();
                        return false;
                    }

                    if (matchedOutput is not IDXGIOutput1 output1)
                    {
                        Dispose();
                        return false;
                    }

                    if (output1.DuplicateOutput(_device, out _duplication) < 0 || _duplication is null)
                    {
                        Dispose();
                        return false;
                    }

                    var texDesc = new D3D11Texture2DDesc
                    {
                        Width = (uint)_width,
                        Height = (uint)_height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = 87, // DXGI_FORMAT_B8G8R8A8_UNORM
                        SampleDescCount = 1,
                        SampleDescQuality = 0,
                        Usage = D3d11UsageStaging,
                        BindFlags = 0,
                        CPUAccessFlags = D3d11CpuAccessRead,
                        MiscFlags = 0
                    };

                    if (_device.CreateTexture2D(ref texDesc, IntPtr.Zero, out _stagingTexture) < 0 || _stagingTexture is null)
                    {
                        Dispose();
                        return false;
                    }

                    return true;
                }
                finally
                {
                    if (firstOutput is not null && !ReferenceEquals(firstOutput, matchedOutput))
                    {
                        Marshal.ReleaseComObject(firstOutput);
                    }
                    Marshal.ReleaseComObject(matchedOutput);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(adapter);
            }
        }
        catch
        {
            Dispose();
            return false;
        }
    }

    public unsafe CaptureStatus TryCaptureFrame(GdiBitmap destination)
    {
        if (_duplication is null || _context is null || _stagingTexture is null)
        {
            return CaptureStatus.Failed;
        }

        if (destination.Width != _width || destination.Height != _height)
        {
            return CaptureStatus.Failed;
        }

        var hr = _duplication.AcquireNextFrame(16, out _, out var resource);
        if (hr == DxgiErrorWaitTimeout)
        {
            return _hasLastFrame ? CaptureStatus.Unchanged : CaptureStatus.TimeoutNoFrameYet;
        }

        if (hr == DxgiErrorAccessLost || hr < 0 || resource is null)
        {
            return CaptureStatus.Failed;
        }

        try
        {
            var texPtr = IntPtr.Zero;
            var resPtr = Marshal.GetIUnknownForObject(resource);
            try
            {
                var iidTex = IidId3d11Texture2D;
                if (Marshal.QueryInterface(resPtr, in iidTex, out texPtr) < 0 || texPtr == IntPtr.Zero)
                {
                    return CaptureStatus.Failed;
                }

                var gpuTex = (ID3D11Texture2D)Marshal.GetObjectForIUnknown(texPtr);
                try
                {
                    _context.CopyResource(_stagingTexture, gpuTex);
                }
                finally
                {
                    Marshal.ReleaseComObject(gpuTex);
                }
            }
            finally
            {
                if (texPtr != IntPtr.Zero) Marshal.Release(texPtr);
                Marshal.Release(resPtr);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(resource);
            _duplication.ReleaseFrame();
        }

        if (_context.Map(_stagingTexture, 0, 1 /* D3D11_MAP_READ */, 0, out var mapped) < 0 || mapped.pData == IntPtr.Zero)
        {
            return CaptureStatus.Failed;
        }

        try
        {
            var bmpData = destination.LockBits(
                new GdiRectangle(0, 0, _width, _height),
                GdiImageLockMode.WriteOnly,
                GdiPixelFormat.Format32bppArgb);
            try
            {
                var copyBytes = Math.Min(bmpData.Stride, (int)mapped.RowPitch);
                for (var y = 0; y < _height; y++)
                {
                    var srcRow = (byte*)mapped.pData + (y * mapped.RowPitch);
                    var dstRow = (byte*)bmpData.Scan0 + (y * bmpData.Stride);
                    Buffer.MemoryCopy(srcRow, dstRow, bmpData.Stride, copyBytes);
                }
            }
            finally
            {
                destination.UnlockBits(bmpData);
            }
        }
        finally
        {
            _context.Unmap(_stagingTexture, 0);
        }

        _hasLastFrame = true;
        return CaptureStatus.Captured;
    }

    public void Dispose()
    {
        if (_stagingTexture is not null) { Marshal.ReleaseComObject(_stagingTexture); _stagingTexture = null; }
        if (_duplication is not null) { Marshal.ReleaseComObject(_duplication); _duplication = null; }
        if (_context is not null) { Marshal.ReleaseComObject(_context); _context = null; }
        if (_device is not null) { Marshal.ReleaseComObject(_device); _device = null; }
        _hasLastFrame = false;
    }

    internal enum CaptureStatus
    {
        Captured,
        Unchanged,
        TimeoutNoFrameYet,
        Failed
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        int driverType,
        IntPtr software,
        uint flags,
        [In] int[] pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out ID3D11Device? ppDevice,
        out int pFeatureLevel,
        out ID3D11DeviceContext? ppImmediateContext);

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11Texture2DDesc
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public uint SampleDescCount;
        public uint SampleDescQuality;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11MappedSubresource
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiOutputDesc
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public Rect DesktopCoordinates;
        [MarshalAs(UnmanagedType.Bool)]
        public bool AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    [ComImport, Guid("db6f6ddb-ac77-4e88-8253-819df9bbf140"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3D11Device
    {
        [PreserveSig] int CreateBuffer(IntPtr pDesc, IntPtr pInitialData, out IntPtr ppBuffer);
        [PreserveSig] int CreateTexture1D(IntPtr pDesc, IntPtr pInitialData, out IntPtr ppTexture1D);
        [PreserveSig] int CreateTexture2D(ref D3D11Texture2DDesc pDesc, IntPtr pInitialData, out ID3D11Texture2D? ppTexture2D);
    }

    [ComImport, Guid("c0bfa96c-e089-44fb-8eaf-26f8796190da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3D11DeviceContext
    {
        void GetDevice(out ID3D11Device ppDevice);
        [PreserveSig] int GetPrivateData(ref Guid guid, ref uint pDataSize, IntPtr pData);
        [PreserveSig] int SetPrivateData(ref Guid guid, uint dataSize, IntPtr pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid guid, IntPtr pData);
        void VSSetConstantBuffers(uint startSlot, uint numBuffers, IntPtr ppConstantBuffers);
        void PSSetShaderResources(uint startSlot, uint numViews, IntPtr ppShaderResourceViews);
        void PSSetShader(IntPtr pPixelShader, IntPtr ppClassInstances, uint numClassInstances);
        void PSSetSamplers(uint startSlot, uint numSamplers, IntPtr ppSamplers);
        void VSSetShader(IntPtr pVertexShader, IntPtr ppClassInstances, uint numClassInstances);
        void DrawIndexed(uint indexCount, uint startIndexLocation, int baseVertexLocation);
        void Draw(uint vertexCount, uint startVertexLocation);
        [PreserveSig] int Map(ID3D11Texture2D pResource, uint subresource, uint mapType, uint mapFlags, out D3D11MappedSubresource pMappedResource);
        void Unmap(ID3D11Texture2D pResource, uint subresource);
        void PSSetConstantBuffers(uint startSlot, uint numBuffers, IntPtr ppConstantBuffers);
        void IASetInputLayout(IntPtr pInputLayout);
        void IASetVertexBuffers(uint startSlot, uint numBuffers, IntPtr ppVertexBuffers, IntPtr pStrides, IntPtr pOffsets);
        void IASetIndexBuffer(IntPtr pIndexBuffer, uint format, uint offset);
        void DrawIndexedInstanced(uint indexCountPerInstance, uint instanceCount, uint startIndexLocation, int baseVertexLocation, uint startInstanceLocation);
        void DrawInstanced(uint vertexCountPerInstance, uint instanceCount, uint startVertexLocation, uint startInstanceLocation);
        void GSSetConstantBuffers(uint startSlot, uint numBuffers, IntPtr ppConstantBuffers);
        void GSSetShader(IntPtr pShader, IntPtr ppClassInstances, uint numClassInstances);
        void IASetPrimitiveTopology(uint topology);
        void VSSetShaderResources(uint startSlot, uint numViews, IntPtr ppShaderResourceViews);
        void VSSetSamplers(uint startSlot, uint numSamplers, IntPtr ppSamplers);
        void Begin(IntPtr pAsync);
        void End(IntPtr pAsync);
        [PreserveSig] int GetData(IntPtr pAsync, IntPtr pData, uint dataSize, uint getDataFlags);
        void SetPredication(IntPtr pPredicate, bool predicateValue);
        void GSSetShaderResources(uint startSlot, uint numViews, IntPtr ppShaderResourceViews);
        void GSSetSamplers(uint startSlot, uint numSamplers, IntPtr ppSamplers);
        void OMSetRenderTargets(uint numViews, IntPtr ppRenderTargetViews, IntPtr pDepthStencilView);
        void OMSetRenderTargetsAndUnorderedAccessViews(uint numRtvs, IntPtr ppRenderTargetViews, IntPtr pDepthStencilView, uint uavStartSlot, uint numUavs, IntPtr ppUnorderedAccessViews, IntPtr pUAVInitialCounts);
        void OMSetBlendState(IntPtr pBlendState, IntPtr blendFactor, uint sampleMask);
        void OMSetDepthStencilState(IntPtr pDepthStencilState, uint stencilRef);
        void SOSetTargets(uint numBuffers, IntPtr ppSOTargets, IntPtr pOffsets);
        void DrawAuto();
        void DrawIndexedInstancedIndirect(IntPtr pBufferForArgs, uint alignedByteOffsetForArgs);
        void DrawInstancedIndirect(IntPtr pBufferForArgs, uint alignedByteOffsetForArgs);
        void Dispatch(uint threadGroupCountX, uint threadGroupCountY, uint threadGroupCountZ);
        void DispatchIndirect(IntPtr pBufferForArgs, uint alignedByteOffsetForArgs);
        void RSSetState(IntPtr pRasterizerState);
        void RSSetViewports(uint numViewports, IntPtr pViewports);
        void RSSetScissorRects(uint numRects, IntPtr pRects);
        void CopySubresourceRegion(ID3D11Texture2D pDstResource, uint dstSubresource, uint dstX, uint dstY, uint dstZ, ID3D11Texture2D pSrcResource, uint srcSubresource, IntPtr pSrcBox);
        void CopyResource(ID3D11Texture2D pDstResource, ID3D11Texture2D pSrcResource);
    }

    [ComImport, Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3D11Texture2D
    {
    }

    [ComImport, Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIDevice
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr pUnknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint pDataSize, IntPtr pData);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);
        [PreserveSig] int GetAdapter(out IDXGIAdapter? pAdapter);
    }

    [ComImport, Guid("2411e7e1-12ac-4ccf-bd14-9798e8534dc0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr pUnknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint pDataSize, IntPtr pData);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);
        [PreserveSig] int EnumOutputs(uint output, out IDXGIOutput? ppOutput);
    }

    [ComImport, Guid("ae02eedb-c735-4690-8d52-5a8dc20213aa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIOutput
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr pUnknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint pDataSize, IntPtr pData);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);
        [PreserveSig] int GetDesc(out DxgiOutputDesc pDesc);
        [PreserveSig] int GetDisplayModeList(uint enumFormat, uint flags, ref uint pNumModes, IntPtr pDesc);
        [PreserveSig] int FindClosestMatchingMode(IntPtr pModeToMatch, IntPtr pClosestMatch, IntPtr pConcernedDevice);
        [PreserveSig] int WaitForVBlank();
        [PreserveSig] int TakeOwnership([MarshalAs(UnmanagedType.IUnknown)] object pDevice, [MarshalAs(UnmanagedType.Bool)] bool exclusive);
        void ReleaseOwnership();
        [PreserveSig] int GetGammaControlCapabilities(IntPtr pGammaCaps);
        [PreserveSig] int SetGammaControl(IntPtr pArray);
        [PreserveSig] int GetGammaControl(IntPtr pArray);
        [PreserveSig] int SetDisplaySurface(IntPtr pScanoutSurface);
        [PreserveSig] int GetDisplaySurfaceData(IntPtr pDestination);
        [PreserveSig] int GetFrameStatistics(IntPtr pStats);
    }

    [ComImport, Guid("00cddea8-939b-4b83-a340-a685226666cc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIOutput1
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr pUnknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint pDataSize, IntPtr pData);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);
        [PreserveSig] int GetDesc(out DxgiOutputDesc pDesc);
        [PreserveSig] int GetDisplayModeList(uint enumFormat, uint flags, ref uint pNumModes, IntPtr pDesc);
        [PreserveSig] int FindClosestMatchingMode(IntPtr pModeToMatch, IntPtr pClosestMatch, IntPtr pConcernedDevice);
        [PreserveSig] int WaitForVBlank();
        [PreserveSig] int TakeOwnership([MarshalAs(UnmanagedType.IUnknown)] object pDevice, [MarshalAs(UnmanagedType.Bool)] bool exclusive);
        void ReleaseOwnership();
        [PreserveSig] int GetGammaControlCapabilities(IntPtr pGammaCaps);
        [PreserveSig] int SetGammaControl(IntPtr pArray);
        [PreserveSig] int GetGammaControl(IntPtr pArray);
        [PreserveSig] int SetDisplaySurface(IntPtr pScanoutSurface);
        [PreserveSig] int GetDisplaySurfaceData(IntPtr pDestination);
        [PreserveSig] int GetFrameStatistics(IntPtr pStats);
        [PreserveSig] int GetDisplayModeList1(uint enumFormat, uint flags, ref uint pNumModes, IntPtr pDesc);
        [PreserveSig] int FindClosestMatchingMode1(IntPtr pModeToMatch, IntPtr pClosestMatch, IntPtr pConcernedDevice);
        [PreserveSig] int GetDisplaySurfaceData1(IntPtr pDestination);
        [PreserveSig] int DuplicateOutput([MarshalAs(UnmanagedType.IUnknown)] object pDevice, out IDXGIOutputDuplication? ppOutputDuplication);
    }

    [ComImport, Guid("191cfac3-a341-470d-b26e-a864f428319c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIOutputDuplication
    {
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr pUnknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint pDataSize, IntPtr pData);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);
        void GetDesc(IntPtr pDesc);
        [PreserveSig] int AcquireNextFrame(uint timeoutInMilliseconds, out DxgiOutduplFrameInfo pFrameInfo, [MarshalAs(UnmanagedType.IUnknown)] out object? ppDesktopResource);
        [PreserveSig] int GetFrameDirtyRects(uint dirtyRectsBufferSize, IntPtr pDirtyRectsBuffer, out uint pDirtyRectsBufferSizeRequired);
        [PreserveSig] int GetFrameMoveRects(uint moveRectsBufferSize, IntPtr pMoveRectsBuffer, out uint pMoveRectsBufferSizeRequired);
        [PreserveSig] int GetFramePointerShape(uint pointerShapeBufferSize, IntPtr pPointerShapeBuffer, out uint pPointerShapeBufferSizeRequired, IntPtr pPointerShapeInfo);
        [PreserveSig] int MapDesktopSurface(IntPtr pLockedRect);
        [PreserveSig] int UnMapDesktopSurface();
        [PreserveSig] int ReleaseFrame();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiOutduplFrameInfo
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        [MarshalAs(UnmanagedType.Bool)]
        public bool RectsCoalesced;
        [MarshalAs(UnmanagedType.Bool)]
        public bool ProtectedContentMaskedOut;
        public int PointerPositionX;
        public int PointerPositionY;
        [MarshalAs(UnmanagedType.Bool)]
        public bool PointerVisible;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }
}
