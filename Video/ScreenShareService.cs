using System;
using System.Diagnostics;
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
using Corvus.Models;
using GdiBitmap = System.Drawing.Bitmap;
using GdiCompositingMode = System.Drawing.Drawing2D.CompositingMode;
using GdiCompositingQuality = System.Drawing.Drawing2D.CompositingQuality;
using GdiCopyPixelOperation = System.Drawing.CopyPixelOperation;
using GdiGraphics = System.Drawing.Graphics;
using GdiImageLockMode = System.Drawing.Imaging.ImageLockMode;
using GdiInterpolationMode = System.Drawing.Drawing2D.InterpolationMode;
using GdiPixelFormat = System.Drawing.Imaging.PixelFormat;
using GdiPixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode;
using GdiRectangle = System.Drawing.Rectangle;
using GdiSize = System.Drawing.Size;
using GdiSmoothingMode = System.Drawing.Drawing2D.SmoothingMode;

namespace Corvus.Video;

public readonly record struct ScreenFrameMetrics(
    int Width,
    int Height,
    int TargetFps,
    double MeasuredFps);

public sealed class ScreenShareService : IDisposable
{
    private const uint PwRenderFullContent = 0x00000002;
    private CancellationTokenSource? _cts;
    private Task? _captureTask;

    public bool IsSharing { get; private set; }

    public Func<bool>? ShouldEncodeNetworkFrame { get; set; }
    public event Action<WriteableBitmap, ScreenFrameMetrics>? FrameCaptured;
    public event Action<byte[]>? EncodedJpegPacketReady;
    public event Action<Exception>? CaptureFailed;

    public void Start(
        int targetFps = 30,
        int captureWidth = 1280,
        int captureHeight = 720,
        ScreenCaptureSource? source = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "A captura de tela está disponível no Windows; no Linux será necessário um backend PipeWire/portal.");
        }

        if (IsSharing)
        {
            return;
        }

        if (_captureTask is { IsCompleted: false })
        {
            throw new InvalidOperationException(
                "A captura anterior ainda está sendo encerrada. Tente novamente em instantes.");
        }

        if (targetFps <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetFps), "O FPS precisa ser positivo.");
        }

        var captureCancellation = new CancellationTokenSource();
        _cts = captureCancellation;
        IsSharing = true;
        _captureTask = StartCaptureTask(
            captureCancellation,
            targetFps,
            captureWidth,
            captureHeight,
            source);
    }

    public void Stop()
    {
        if (_cts is null)
        {
            return;
        }

        IsSharing = false;
        _cts?.Cancel();
    }

    public async Task StopAsync()
    {
        var task = _captureTask;
        Stop();

        if (task is not null)
        {
            await task;
        }
    }

    public void Dispose() => Stop();

    [SupportedOSPlatform("windows")]
    private Task StartCaptureTask(
        CancellationTokenSource captureCancellation,
        int targetFps,
        int captureWidth,
        int captureHeight,
        ScreenCaptureSource? source)
    {
        return Task.Run(() => CaptureLoopAsync(
            captureCancellation,
            targetFps,
            captureWidth,
            captureHeight,
            source));
    }

    [SupportedOSPlatform("windows")]
    private async Task CaptureLoopAsync(
        CancellationTokenSource captureCancellation,
        int targetFps,
        int captureWidth,
        int captureHeight,
        ScreenCaptureSource? source)
    {
        var token = captureCancellation.Token;
        var highResTimerEnabled = TimeBeginPeriod(1) == 0;

        try
        {
            var isWindowCapture = source is { Kind: CaptureSourceKind.Window } &&
                                  source.WindowHandle != IntPtr.Zero;
            var sourceX = source?.BoundsX ?? 0;
            var sourceY = source?.BoundsY ?? 0;
            var sourceWidth = source is { BoundsWidth: > 0 } ? source.BoundsWidth : GetSystemMetrics(0);
            var sourceHeight = source is { BoundsHeight: > 0 } ? source.BoundsHeight : GetSystemMetrics(1);

            if (isWindowCapture && GetWindowRect(source!.WindowHandle, out var winRect))
            {
                var w = winRect.Right - winRect.Left;
                var h = winRect.Bottom - winRect.Top;
                if (w > 0 && h > 0)
                {
                    sourceWidth = w;
                    sourceHeight = h;
                }
            }

            if (sourceWidth <= 0 || sourceHeight <= 0)
            {
                throw new InvalidOperationException("Não foi possível obter o tamanho da fonte de captura.");
            }

            if (captureWidth <= 0 || captureHeight <= 0)
            {
                captureWidth = sourceWidth;
                captureHeight = sourceHeight;
            }

            var needsResize = sourceWidth != captureWidth || sourceHeight != captureHeight;

            using var screenBitmap = new GdiBitmap(
                sourceWidth, sourceHeight, GdiPixelFormat.Format32bppArgb);
            using var resizedBitmap = needsResize
                ? new GdiBitmap(captureWidth, captureHeight, GdiPixelFormat.Format32bppArgb)
                : null;
            using var screenGraphics = GdiGraphics.FromImage(screenBitmap);
            using var resizeGraphics = resizedBitmap is not null
                ? GdiGraphics.FromImage(resizedBitmap)
                : null;

            if (resizeGraphics is not null)
            {
                resizeGraphics.CompositingMode = GdiCompositingMode.SourceCopy;
                resizeGraphics.CompositingQuality = GdiCompositingQuality.HighSpeed;
                resizeGraphics.InterpolationMode = GdiInterpolationMode.Bilinear;
                resizeGraphics.SmoothingMode = GdiSmoothingMode.None;
                resizeGraphics.PixelOffsetMode = GdiPixelOffsetMode.HighSpeed;
            }

            var jpegEncoder = ImageCodecInfo.GetImageEncoders()
                .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var jpegParams = new EncoderParameters(1);
            jpegParams.Param[0] = new EncoderParameter(Encoder.Quality, 62L);

            var outputBitmaps = new[]
            {
                new WriteableBitmap(
                    new PixelSize(captureWidth, captureHeight),
                    new Vector(96, 96),
                    Avalonia.Platform.PixelFormat.Bgra8888,
                    AlphaFormat.Opaque),
                new WriteableBitmap(
                    new PixelSize(captureWidth, captureHeight),
                    new Vector(96, 96),
                    Avalonia.Platform.PixelFormat.Bgra8888,
                    AlphaFormat.Opaque)
            };

            var bufferIndex = 0;
            var rowBytes = captureWidth * 4;
            var frameBuffer = new byte[rowBytes * captureHeight];
            var frameIntervalTicks = (long)(Stopwatch.Frequency / (double)targetFps);

            var fpsMeasureStopwatch = Stopwatch.StartNew();
            var framesInWindow = 0;
            double currentMeasuredFps = targetFps;

            while (!token.IsCancellationRequested)
            {
                var frameStartTicks = Stopwatch.GetTimestamp();

                if (isWindowCapture)
                {
                    var hdc = screenGraphics.GetHdc();
                    try
                    {
                        PrintWindow(source!.WindowHandle, hdc, PwRenderFullContent);
                    }
                    finally
                    {
                        screenGraphics.ReleaseHdc(hdc);
                    }
                }
                else
                {
                    screenGraphics.CopyFromScreen(
                        sourceX,
                        sourceY,
                        0,
                        0,
                        new GdiSize(sourceWidth, sourceHeight),
                        GdiCopyPixelOperation.SourceCopy);
                }

                var sourceBitmap = screenBitmap;

                if (needsResize && resizedBitmap is not null && resizeGraphics is not null)
                {
                    resizeGraphics.DrawImage(
                        screenBitmap,
                        new GdiRectangle(0, 0, captureWidth, captureHeight));
                    sourceBitmap = resizedBitmap;
                }

                // Codifica em JPEG leve (fora da UI Thread!) apenas se houver conexão pronta para enviar
                if (jpegEncoder is not null && ShouldEncodeNetworkFrame?.Invoke() == true)
                {
                    using var ms = new MemoryStream(64 * 1024);
                    ms.WriteByte(1); // Byte 0 = 1 (Quadro de vídeo JPEG)
                    sourceBitmap.Save(ms, jpegEncoder, jpegParams);
                    EncodedJpegPacketReady?.Invoke(ms.ToArray());
                }

                var bitmapData = sourceBitmap.LockBits(
                    new GdiRectangle(0, 0, captureWidth, captureHeight),
                    GdiImageLockMode.ReadOnly,
                    GdiPixelFormat.Format32bppArgb);

                try
                {
                    var stride = bitmapData.Stride;
                    if (Math.Abs(stride) < rowBytes)
                    {
                        throw new InvalidOperationException("Stride do frame inválido.");
                    }

                    if (stride == rowBytes)
                    {
                        Marshal.Copy(bitmapData.Scan0, frameBuffer, 0, frameBuffer.Length);
                    }
                    else
                    {
                        for (var row = 0; row < captureHeight; row++)
                        {
                            Marshal.Copy(
                                IntPtr.Add(bitmapData.Scan0, row * stride),
                                frameBuffer,
                                row * rowBytes,
                                rowBytes);
                        }
                    }
                }
                finally
                {
                    sourceBitmap.UnlockBits(bitmapData);
                }

                framesInWindow++;
                var fpsElapsedSeconds = fpsMeasureStopwatch.Elapsed.TotalSeconds;
                if (fpsElapsedSeconds >= 0.5)
                {
                    currentMeasuredFps = Math.Round(framesInWindow / fpsElapsedSeconds, 1);
                    framesInWindow = 0;
                    fpsMeasureStopwatch.Restart();
                }

                var targetBitmap = outputBitmaps[bufferIndex];
                bufferIndex = (bufferIndex + 1) % outputBitmaps.Length;
                var metrics = new ScreenFrameMetrics(
                    captureWidth,
                    captureHeight,
                    targetFps,
                    currentMeasuredFps);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    using var framebuffer = targetBitmap.Lock();

                    if (framebuffer.RowBytes < rowBytes)
                    {
                        throw new InvalidOperationException("Framebuffer Avalonia menor que o frame.");
                    }

                    if (framebuffer.RowBytes == rowBytes)
                    {
                        Marshal.Copy(frameBuffer, 0, framebuffer.Address, frameBuffer.Length);
                    }
                    else
                    {
                        for (var row = 0; row < captureHeight; row++)
                        {
                            Marshal.Copy(
                                frameBuffer,
                                row * rowBytes,
                                IntPtr.Add(framebuffer.Address, row * framebuffer.RowBytes),
                                rowBytes);
                        }
                    }

                    FrameCaptured?.Invoke(targetBitmap, metrics);
                });

                var elapsedTicks = Stopwatch.GetTimestamp() - frameStartTicks;
                var remainingTicks = frameIntervalTicks - elapsedTicks;

                if (remainingTicks > 0)
                {
                    var remainingMs = (remainingTicks * 1000.0) / Stopwatch.Frequency;
                    if (remainingMs > 2.0)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(remainingMs - 1.0), token);
                    }

                    while (Stopwatch.GetTimestamp() - frameStartTicks < frameIntervalTicks &&
                           !token.IsCancellationRequested)
                    {
                        Thread.SpinWait(64);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() => CaptureFailed?.Invoke(exception));
        }
        finally
        {
            if (highResTimerEnabled)
            {
                TimeEndPeriod(1);
            }

            if (ReferenceEquals(_cts, captureCancellation))
            {
                _cts = null;
                _captureTask = null;
                IsSharing = false;
            }

            captureCancellation.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint uPeriod);
}
