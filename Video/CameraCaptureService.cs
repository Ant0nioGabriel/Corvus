using System;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using GdiBitmap = System.Drawing.Bitmap;
using GdiGraphics = System.Drawing.Graphics;
using GdiInterpolationMode = System.Drawing.Drawing2D.InterpolationMode;
using GdiPixelFormat = System.Drawing.Imaging.PixelFormat;

namespace Corvus.Video;

/// <summary>
/// Captura de webcam via Windows Media Foundation (IMFSourceReader), substituindo a API legada avicap32.
/// </summary>
public sealed class CameraCaptureService : IDisposable
{
    private const int OutputWidth = 480;
    private const int OutputHeight = 270;
    private const uint MfVersion = 0x00020070;
    private const int MfStartupLite = 1;
    private const uint MfSourceReaderFirstVideoStream = 0xFFFFFFFC;
    private const uint MfEof = 0x00000002;

    private static readonly Guid MfDevsSourceAttributeSourceType = new("c60ac5fe-252a-478f-a0ef-bc8f5f7cad3b");
    private static readonly Guid MfDevsSourceAttributeSourceTypeVidCap = new("8ac3587a-4ae7-42d8-99e0-0a6013eef90f");
    private static readonly Guid MfSourceReaderEnableVideoProcessing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    private static readonly Guid MfMediaTypeMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MfMediaTypeSubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfVideoFormatRgb32 = new("00000016-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfMediaTypeFrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MfMediaTypeDefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid IidImfMediaSource = new("279a808d-aec7-40c8-9c6b-a6b492c78a66");

    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public bool IsRunning => _loopTask is { IsCompleted: false };

    public event Action<WriteableBitmap>? FrameCaptured;
    public event Action<byte[]>? EncodedCameraPacketReady;
    public event Action<string>? CameraUnavailable;

    public void Start(string username)
    {
        if (IsRunning)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(() => CaptureLoop(token), token);
    }

    public async Task StopAsync()
    {
        if (_cts is null)
        {
            return;
        }

        _cts.Cancel();
        if (_loopTask is not null)
        {
            try { await _loopTask; } catch { }
        }
        _cts.Dispose();
        _cts = null;
        _loopTask = null;
    }

    private void CaptureLoop(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())
        {
            NotifyUnavailable("Captura de câmera disponível apenas no Windows no momento.");
            return;
        }

        CaptureLoopWindows(token);
    }

    [SupportedOSPlatform("windows")]
    private unsafe void CaptureLoopWindows(CancellationToken token)
    {
        var mfStarted = false;
        IMFAttributes? enumAttrs = null;
        IMFAttributes? readerAttrs = null;
        IMFActivate[]? devices = null;
        IMFMediaSource? mediaSource = null;
        IMFSourceReader? reader = null;
        IMFMediaType? rgbType = null;
        IMFMediaType? currentType = null;

        try
        {
            var hr = MFStartup(MfVersion, MfStartupLite);
            if (hr < 0)
            {
                NotifyUnavailable("Não foi possível inicializar o Windows Media Foundation.");
                return;
            }
            mfStarted = true;

            if (MFCreateAttributes(out enumAttrs, 1) < 0 || enumAttrs is null)
            {
                NotifyUnavailable("Falha ao criar atributos de enumeração da câmera.");
                return;
            }

            enumAttrs.SetGUID(MfDevsSourceAttributeSourceType, MfDevsSourceAttributeSourceTypeVidCap);

            if (MFEnumDeviceSources(enumAttrs, out var devicePtrs, out var deviceCount) < 0 || deviceCount == 0)
            {
                NotifyUnavailable("Nenhuma câmera encontrada no dispositivo.");
                return;
            }

            devices = new IMFActivate[deviceCount];
            for (var i = 0; i < deviceCount; i++)
            {
                var ptr = Marshal.ReadIntPtr(devicePtrs, i * IntPtr.Size);
                if (ptr != IntPtr.Zero)
                {
                    devices[i] = (IMFActivate)Marshal.GetObjectForIUnknown(ptr);
                    Marshal.Release(ptr);
                }
            }
            Marshal.FreeCoTaskMem(devicePtrs);

            for (var i = 0; i < devices.Length; i++)
            {
                var dev = devices[i];
                if (dev is null)
                {
                    continue;
                }

                try
                {
                    var iid = IidImfMediaSource;
                    if (dev.ActivateObject(ref iid, out var srcObj) >= 0 && srcObj is IMFMediaSource src)
                    {
                        mediaSource = src;
                        break;
                    }
                }
                catch
                {
                }
            }

            if (mediaSource is null)
            {
                NotifyUnavailable("A câmera está ocupada por outro aplicativo ou indisponível.");
                return;
            }

            if (MFCreateAttributes(out readerAttrs, 1) >= 0 && readerAttrs is not null)
            {
                readerAttrs.SetUINT32(MfSourceReaderEnableVideoProcessing, 1);
            }

            if (MFCreateSourceReaderFromMediaSource(mediaSource, readerAttrs, out reader) < 0 || reader is null)
            {
                NotifyUnavailable("Não foi possível abrir o fluxo de vídeo da câmera.");
                return;
            }

            if (MFCreateMediaType(out rgbType) < 0 || rgbType is null)
            {
                NotifyUnavailable("Falha ao configurar o formato de vídeo RGB32.");
                return;
            }

            rgbType.SetGUID(MfMediaTypeMajorType, MfMediaTypeVideo);
            rgbType.SetGUID(MfMediaTypeSubtype, MfVideoFormatRgb32);

            if (reader.SetCurrentMediaType(MfSourceReaderFirstVideoStream, IntPtr.Zero, rgbType) < 0)
            {
                NotifyUnavailable("A câmera não suporta conversão para RGB32.");
                return;
            }

            var camWidth = OutputWidth;
            var camHeight = OutputHeight;
            var camStride = camWidth * 4;

            if (reader.GetCurrentMediaType(MfSourceReaderFirstVideoStream, out currentType) >= 0 && currentType is not null)
            {
                if (currentType.GetUINT64(MfMediaTypeFrameSize, out var packedSize) >= 0)
                {
                    camWidth = Math.Max(1, (int)(packedSize >> 32));
                    camHeight = Math.Max(1, (int)(packedSize & 0xFFFFFFFF));
                    camStride = camWidth * 4;
                }

                if (currentType.GetUINT32(MfMediaTypeDefaultStride, out var rawStride) >= 0 && rawStride != 0)
                {
                    camStride = unchecked((int)rawStride);
                }
            }

            var writeableBitmaps = new[]
            {
                new WriteableBitmap(new PixelSize(OutputWidth, OutputHeight), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, AlphaFormat.Opaque),
                new WriteableBitmap(new PixelSize(OutputWidth, OutputHeight), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, AlphaFormat.Opaque)
            };
            var bufferIdx = 0;
            var frameInFlight = 0;

            using var camBitmap = new GdiBitmap(camWidth, camHeight, GdiPixelFormat.Format32bppRgb);
            using var outputBitmap = new GdiBitmap(OutputWidth, OutputHeight, GdiPixelFormat.Format32bppRgb);
            using var outputGraphics = GdiGraphics.FromImage(outputBitmap);
            outputGraphics.InterpolationMode = GdiInterpolationMode.Bilinear;

            var jpegEncoder = ImageCodecInfo.GetImageEncoders()
                .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var jpegParams = new EncoderParameters(1);
            jpegParams.Param[0] = new EncoderParameter(Encoder.Quality, 68L);

            while (!token.IsCancellationRequested)
            {
                var readHr = reader.ReadSample(
                    MfSourceReaderFirstVideoStream,
                    0,
                    out _,
                    out var flags,
                    out _,
                    out var sample);

                if (readHr < 0 || (flags & MfEof) != 0)
                {
                    break;
                }

                if (sample is null)
                {
                    Thread.Sleep(15);
                    continue;
                }

                try
                {
                    if (sample.ConvertToContiguousBuffer(out var buffer) < 0 || buffer is null)
                    {
                        continue;
                    }

                    try
                    {
                        if (buffer.Lock(out var srcPtr, out _, out var currentLen) < 0 || srcPtr == IntPtr.Zero)
                        {
                            continue;
                        }

                        try
                        {
                            var absStride = Math.Abs(camStride);
                            if (currentLen < absStride * camHeight)
                            {
                                continue;
                            }

                            var camRect = new System.Drawing.Rectangle(0, 0, camWidth, camHeight);
                            var camData = camBitmap.LockBits(camRect, ImageLockMode.WriteOnly, GdiPixelFormat.Format32bppRgb);
                            try
                            {
                                var copyRowBytes = Math.Min(camData.Stride, absStride);
                                for (var y = 0; y < camHeight; y++)
                                {
                                    var srcRowIndex = camStride < 0 ? (camHeight - 1 - y) : y;
                                    var srcRow = (byte*)srcPtr + (srcRowIndex * absStride);
                                    var dstRow = (byte*)camData.Scan0 + (y * camData.Stride);
                                    Buffer.MemoryCopy(srcRow, dstRow, camData.Stride, copyRowBytes);
                                }
                            }
                            finally
                            {
                                camBitmap.UnlockBits(camData);
                            }
                        }
                        finally
                        {
                            buffer.Unlock();
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(buffer);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(sample);
                }

                outputGraphics.DrawImage(camBitmap, 0, 0, OutputWidth, OutputHeight);

                if (Interlocked.CompareExchange(ref frameInFlight, 1, 0) == 0)
                {
                    var targetBmp = writeableBitmaps[bufferIdx];
                    bufferIdx ^= 1;

                    var outRect = new System.Drawing.Rectangle(0, 0, OutputWidth, OutputHeight);
                    var outData = outputBitmap.LockBits(outRect, ImageLockMode.ReadOnly, GdiPixelFormat.Format32bppRgb);
                    try
                    {
                        using var locked = targetBmp.Lock();
                        var copyRowBytes = Math.Min(locked.RowBytes, outData.Stride);
                        for (var y = 0; y < OutputHeight; y++)
                        {
                            var srcRow = (byte*)outData.Scan0 + (y * outData.Stride);
                            var dstRow = (byte*)locked.Address + (y * locked.RowBytes);
                            Buffer.MemoryCopy(srcRow, dstRow, locked.RowBytes, copyRowBytes);
                        }
                    }
                    finally
                    {
                        outputBitmap.UnlockBits(outData);
                    }

                    Dispatcher.UIThread.Post(() =>
                    {
                        try
                        {
                            if (!token.IsCancellationRequested)
                            {
                                FrameCaptured?.Invoke(targetBmp);
                            }
                        }
                        finally
                        {
                            Interlocked.Exchange(ref frameInFlight, 0);
                        }
                    }, DispatcherPriority.Render);

                    if (EncodedCameraPacketReady is not null && jpegEncoder is not null)
                    {
                        try
                        {
                            using var ms = new MemoryStream();
                            ms.WriteByte(4); // Pacote tipo 4 = Quadro de Câmera (JPEG)
                            outputBitmap.Save(ms, jpegEncoder, jpegParams);
                            EncodedCameraPacketReady.Invoke(ms.ToArray());
                        }
                        catch
                        {
                        }
                    }
                }

                Thread.Sleep(33); // ~30 FPS
            }
        }
        catch (Exception ex)
        {
            NotifyUnavailable($"Erro ao capturar câmera: {ex.Message}");
        }
        finally
        {
            if (currentType is not null) Marshal.ReleaseComObject(currentType);
            if (rgbType is not null) Marshal.ReleaseComObject(rgbType);
            if (reader is not null) Marshal.ReleaseComObject(reader);
            if (mediaSource is not null)
            {
                try { mediaSource.Shutdown(); } catch { }
                Marshal.ReleaseComObject(mediaSource);
            }
            if (devices is not null)
            {
                foreach (var d in devices)
                {
                    if (d is not null) Marshal.ReleaseComObject(d);
                }
            }
            if (readerAttrs is not null) Marshal.ReleaseComObject(readerAttrs);
            if (enumAttrs is not null) Marshal.ReleaseComObject(enumAttrs);
            if (mfStarted)
            {
                try { MFShutdown(); } catch { }
            }
        }
    }

    private void NotifyUnavailable(string message)
    {
        Dispatcher.UIThread.Post(() => CameraUnavailable?.Invoke(message));
    }

    public void Dispose()
    {
        _cts?.Cancel();
    }

    [DllImport("mfplat.dll")]
    private static extern int MFStartup(uint version, int dwFlags);

    [DllImport("mfplat.dll")]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll")]
    private static extern int MFCreateAttributes(out IMFAttributes? ppMFAttributes, uint cInitialSize);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(out IMFMediaType? ppMFType);

    [DllImport("mf.dll")]
    private static extern int MFEnumDeviceSources(IMFAttributes pAttributes, out IntPtr pppSourceActivate, out uint pcSourceActivate);

    [DllImport("mfreadwrite.dll")]
    private static extern int MFCreateSourceReaderFromMediaSource(IMFMediaSource pMediaSource, IMFAttributes? pAttributes, out IMFSourceReader? ppSourceReader);

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] int GetUINT32([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType : IMFAttributes
    {
    }

    [ComImport, Guid("7fee9e9a-4a89-47a6-899c-b6a53a70fb67"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFActivate : IMFAttributes
    {
        [PreserveSig] int ActivateObject(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        [PreserveSig] int ShutdownObject();
        [PreserveSig] int DetachObject();
    }

    [ComImport, Guid("279a808d-aec7-40c8-9c6b-a6b492c78a66"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaSource
    {
        [PreserveSig] int GetEvent(uint dwFlags, out IntPtr ppEvent);
        [PreserveSig] int BeginGetEvent(IntPtr pCallback, IntPtr punkState);
        [PreserveSig] int EndGetEvent(IntPtr pResult, out IntPtr ppEvent);
        [PreserveSig] int QueueEvent(uint met, ref Guid guidExtendedType, int hrStatus, IntPtr pvValue);
        [PreserveSig] int GetCharacteristics(out uint pdwCharacteristics);
        [PreserveSig] int CreatePresentationDescriptor(out IntPtr ppPresentationDescriptor);
        [PreserveSig] int Start(IntPtr pPresentationDescriptor, IntPtr pguidTimeFormat, IntPtr varStartPosition);
        [PreserveSig] int Stop();
        [PreserveSig] int Pause();
        [PreserveSig] int Shutdown();
    }

    [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSourceReader
    {
        [PreserveSig] int GetStreamSelection(uint dwStreamIndex, out bool pfSelected);
        [PreserveSig] int SetStreamSelection(uint dwStreamIndex, bool fSelected);
        [PreserveSig] int GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IMFMediaType? ppMediaType);
        [PreserveSig] int GetCurrentMediaType(uint dwStreamIndex, out IMFMediaType? ppMediaType);
        [PreserveSig] int SetCurrentMediaType(uint dwStreamIndex, IntPtr pdwReserved, IMFMediaType pMediaType);
        [PreserveSig] int SetCurrentPosition(ref Guid guidTimeFormat, IntPtr varPosition);
        [PreserveSig] int ReadSample(uint dwStreamIndex, uint dwControlFlags, out uint pdwActualStreamIndex, out uint pdwStreamFlags, out long pllTimestamp, out IMFSample? ppSample);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample : IMFAttributes
    {
        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer? ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer? ppBuffer);
    }

    [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }
}
