using System;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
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
    private readonly object _lifecycleLock = new();
    private CancellationTokenSource? _cts;
    private Task? _captureTask;

    public bool IsSharing { get; private set; }

    public Func<bool>? ShouldEncodeNetworkFrame { get; set; }
    public event Action<WriteableBitmap, ScreenFrameMetrics>? FrameCaptured;
    public event Action<byte[]>? EncodedJpegPacketReady;
    public event Action<Exception>? CaptureFailed;
    public event Action? CaptureEnded;
    public event Action<IntPtr>? SharedWindowHandleChanged;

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

        if (targetFps <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetFps), "O FPS precisa ser positivo.");
        }

        lock (_lifecycleLock)
        {
            if (IsSharing)
            {
                return;
            }

            if (_captureTask is { IsCompleted: false })
            {
                throw new InvalidOperationException(
                    "A captura anterior ainda está sendo encerrada. Tente novamente em instantes.");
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
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            if (_cts is null)
            {
                return;
            }

            IsSharing = false;
            try { _cts.Cancel(); } catch { }
        }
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

        try
        {
            var isWindowCapture = source is { Kind: CaptureSourceKind.Window } &&
                                  source.WindowHandle != IntPtr.Zero;
            var activeWindowHandle = source?.WindowHandle ?? IntPtr.Zero;
            var lastReportedHandle = activeWindowHandle;
            var initialWindowTitle = source?.Title ?? string.Empty;
            var initialProcessName = isWindowCapture ? TryGetProcessName(activeWindowHandle) : string.Empty;
            var isLeagueOfLegends = isWindowCapture && (
                initialProcessName.Contains("LeagueClient", StringComparison.OrdinalIgnoreCase) ||
                initialProcessName.Equals("League of Legends", StringComparison.OrdinalIgnoreCase));

            var sourceX = source?.BoundsX ?? 0;
            var sourceY = source?.BoundsY ?? 0;
            var sourceWidth = source is { BoundsWidth: > 0 } ? source.BoundsWidth : GetSystemMetrics(0);
            var sourceHeight = source is { BoundsHeight: > 0 } ? source.BoundsHeight : GetSystemMetrics(1);

            if (isWindowCapture)
            {
                activeWindowHandle = ResolveTargetWindowHandle(
                    activeWindowHandle,
                    initialWindowTitle,
                    initialProcessName,
                    isLeagueOfLegends);

                if (activeWindowHandle != IntPtr.Zero &&
                    !IsIconic(activeWindowHandle) &&
                    GetWindowRect(activeWindowHandle, out var winRect))
                {
                    var w = winRect.Right - winRect.Left;
                    var h = winRect.Bottom - winRect.Top;
                    if (w >= 100 && h >= 100)
                    {
                        sourceWidth = w;
                        sourceHeight = h;
                    }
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

            using var dxgiCapturer = !isWindowCapture ? new DxgiScreenCapturer() : null;
            var useDxgi = dxgiCapturer is not null &&
                          dxgiCapturer.TryInitialize(sourceX, sourceY, sourceWidth, sourceHeight);

            var screenBitmap = new GdiBitmap(
                sourceWidth, sourceHeight, GdiPixelFormat.Format32bppArgb);
            var resizedBitmap = needsResize
                ? new GdiBitmap(captureWidth, captureHeight, GdiPixelFormat.Format32bppArgb)
                : null;
            var screenGraphics = GdiGraphics.FromImage(screenBitmap);
            var resizeGraphics = resizedBitmap is not null
                ? GdiGraphics.FromImage(resizedBitmap)
                : null;
            WriteableBitmap[]? outputBitmaps = null;

            try
            {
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
                // Em 1080p/1440p usa qualidade 48L para manter pacotes leves (~35KB) e não atrasar o áudio no WebSocket
                var quality = captureWidth >= 1920 ? 48L : 58L;
                jpegParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);

                outputBitmaps = new[]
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

                var fpsMeasureStopwatch = Stopwatch.StartNew();
                var framesInWindow = 0;
                double currentMeasuredFps = targetFps;
                ulong lastEncodedHash = 0;
                var lastEncodedTicks = 0L;
                var lastWindowResolveTicks = 0L;
                var windowResolveIntervalTicks = Stopwatch.Frequency / 2L;
                var keyframeIntervalTicks = Stopwatch.Frequency * 2L;

                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1.0 / targetFps));

                while (await timer.WaitForNextTickAsync(token))
                {
                    var frameChanged = true;

                    if (isWindowCapture)
                    {
                        var nowResolveTicks = Stopwatch.GetTimestamp();
                        if (nowResolveTicks - lastWindowResolveTicks >= windowResolveIntervalTicks)
                        {
                            lastWindowResolveTicks = nowResolveTicks;
                            activeWindowHandle = ResolveTargetWindowHandle(
                                activeWindowHandle,
                                initialWindowTitle,
                                initialProcessName,
                                isLeagueOfLegends);

                            if (activeWindowHandle == IntPtr.Zero || !IsWindow(activeWindowHandle))
                            {
                                break;
                            }

                            if (activeWindowHandle != lastReportedHandle)
                            {
                                lastReportedHandle = activeWindowHandle;
                                SharedWindowHandleChanged?.Invoke(activeWindowHandle);
                            }

                            if (!IsIconic(activeWindowHandle) &&
                                GetWindowRect(activeWindowHandle, out var curWinRect))
                            {
                                var curW = curWinRect.Right - curWinRect.Left;
                                var curH = curWinRect.Bottom - curWinRect.Top;
                                if (curW >= 100 && curH >= 100 && (curW != sourceWidth || curH != sourceHeight))
                                {
                                    sourceWidth = curW;
                                    sourceHeight = curH;
                                    screenGraphics.Dispose();
                                    screenBitmap.Dispose();
                                    screenBitmap = new GdiBitmap(sourceWidth, sourceHeight, GdiPixelFormat.Format32bppArgb);
                                    screenGraphics = GdiGraphics.FromImage(screenBitmap);

                                    needsResize = sourceWidth != captureWidth || sourceHeight != captureHeight;
                                    if (needsResize && resizedBitmap is null)
                                    {
                                        resizedBitmap = new GdiBitmap(captureWidth, captureHeight, GdiPixelFormat.Format32bppArgb);
                                        resizeGraphics = GdiGraphics.FromImage(resizedBitmap);
                                        resizeGraphics.CompositingMode = GdiCompositingMode.SourceCopy;
                                        resizeGraphics.CompositingQuality = GdiCompositingQuality.HighSpeed;
                                        resizeGraphics.InterpolationMode = GdiInterpolationMode.Bilinear;
                                        resizeGraphics.SmoothingMode = GdiSmoothingMode.None;
                                        resizeGraphics.PixelOffsetMode = GdiPixelOffsetMode.HighSpeed;
                                    }
                                }
                            }
                        }

                        if (!IsWindow(activeWindowHandle))
                        {
                            break;
                        }

                        if (IsIconic(activeWindowHandle))
                        {
                            frameChanged = false;
                        }
                        else
                        {
                            var hdc = screenGraphics.GetHdc();
                            try
                            {
                                PrintWindow(activeWindowHandle, hdc, PwRenderFullContent);
                            }
                            finally
                            {
                                screenGraphics.ReleaseHdc(hdc);
                            }
                        }
                    }
                    else if (useDxgi && dxgiCapturer is not null)
                    {
                        var dxgiStatus = dxgiCapturer.TryCaptureFrame(screenBitmap);
                        if (dxgiStatus == DxgiScreenCapturer.CaptureStatus.Unchanged)
                        {
                            frameChanged = false;
                        }
                        else if (dxgiStatus == DxgiScreenCapturer.CaptureStatus.TimeoutNoFrameYet)
                        {
                            frameChanged = false;
                        }
                        else if (dxgiStatus == DxgiScreenCapturer.CaptureStatus.Failed)
                        {
                            // Tenta reinicializar DXGI; se a resolução do monitor mudou, adapta o bitmap.
                            useDxgi = dxgiCapturer.TryInitialize(sourceX, sourceY, sourceWidth, sourceHeight);
                            if (useDxgi &&
                                dxgiCapturer.Width > 0 &&
                                dxgiCapturer.Height > 0 &&
                                (dxgiCapturer.Width != sourceWidth || dxgiCapturer.Height != sourceHeight))
                            {
                                sourceWidth = dxgiCapturer.Width;
                                sourceHeight = dxgiCapturer.Height;
                                screenGraphics.Dispose();
                                screenBitmap.Dispose();
                                screenBitmap = new GdiBitmap(sourceWidth, sourceHeight, GdiPixelFormat.Format32bppArgb);
                                screenGraphics = GdiGraphics.FromImage(screenBitmap);

                                needsResize = sourceWidth != captureWidth || sourceHeight != captureHeight;
                                if (needsResize && resizedBitmap is null)
                                {
                                    resizedBitmap = new GdiBitmap(captureWidth, captureHeight, GdiPixelFormat.Format32bppArgb);
                                    resizeGraphics = GdiGraphics.FromImage(resizedBitmap);
                                    resizeGraphics.CompositingMode = GdiCompositingMode.SourceCopy;
                                    resizeGraphics.CompositingQuality = GdiCompositingQuality.HighSpeed;
                                    resizeGraphics.InterpolationMode = GdiInterpolationMode.Bilinear;
                                    resizeGraphics.SmoothingMode = GdiSmoothingMode.None;
                                    resizeGraphics.PixelOffsetMode = GdiPixelOffsetMode.HighSpeed;
                                }
                            }

                            if (!useDxgi)
                            {
                                try
                                {
                                    screenGraphics.CopyFromScreen(
                                        sourceX,
                                        sourceY,
                                        0,
                                        0,
                                        new GdiSize(sourceWidth, sourceHeight),
                                        GdiCopyPixelOperation.SourceCopy);
                                }
                                catch (System.ComponentModel.Win32Exception)
                                {
                                    frameChanged = false;
                                }
                            }
                            else
                            {
                                frameChanged = false;
                            }
                        }
                    }
                    else
                    {
                        try
                        {
                            screenGraphics.CopyFromScreen(
                                sourceX,
                                sourceY,
                                0,
                                0,
                                new GdiSize(sourceWidth, sourceHeight),
                                GdiCopyPixelOperation.SourceCopy);
                        }
                        catch (System.ComponentModel.Win32Exception)
                        {
                            frameChanged = false;
                        }
                    }

                var sourceBitmap = screenBitmap;

                if (frameChanged && needsResize && resizedBitmap is not null && resizeGraphics is not null)
                {
                    resizeGraphics.DrawImage(
                        screenBitmap,
                        new GdiRectangle(0, 0, captureWidth, captureHeight));
                    sourceBitmap = resizedBitmap;
                }
                else if (!frameChanged && needsResize && resizedBitmap is not null)
                {
                    sourceBitmap = resizedBitmap;
                }

                if (frameChanged)
                {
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
                }

                // Codifica em JPEG apenas quando o quadro mudou ou a cada 2s (keyframe para novos espectadores)
                if (jpegEncoder is not null && ShouldEncodeNetworkFrame?.Invoke() == true)
                {
                    var nowTicks = Stopwatch.GetTimestamp();
                    var currentHash = frameChanged ? ComputeFrameSampleHash(frameBuffer) : lastEncodedHash;
                    var needsKeyframe = (nowTicks - lastEncodedTicks) >= keyframeIntervalTicks;

                    if (currentHash != lastEncodedHash || needsKeyframe)
                    {
                        using var ms = new MemoryStream(64 * 1024);
                        ms.WriteByte(1); // Byte 0 = 1 (Quadro de vídeo JPEG)
                        sourceBitmap.Save(ms, jpegEncoder, jpegParams);
                        EncodedJpegPacketReady?.Invoke(ms.ToArray());
                        lastEncodedHash = currentHash;
                        lastEncodedTicks = nowTicks;
                    }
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
                }
            }
            finally
            {
                resizeGraphics?.Dispose();
                resizedBitmap?.Dispose();
                screenGraphics.Dispose();
                screenBitmap.Dispose();
                if (outputBitmaps is { Length: > 0 } bitmapsToDispose)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        foreach (var bmp in bitmapsToDispose)
                        {
                            try { bmp.Dispose(); } catch { }
                        }
                    }, DispatcherPriority.Background);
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
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_cts, captureCancellation))
                {
                    _cts = null;
                    _captureTask = null;
                    IsSharing = false;
                }
            }

            captureCancellation.Dispose();
            await Dispatcher.UIThread.InvokeAsync(() => CaptureEnded?.Invoke());
        }
    }

    private static ulong ComputeFrameSampleHash(byte[] buffer)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        var hash = fnvOffset;
        // Amostragem esparsa (~1 a cada 256 bytes) para detectar mudanças sem custo de CPU.
        for (var i = 0; i < buffer.Length; i += 256)
        {
            hash ^= buffer[i];
            hash *= fnvPrime;
        }
        return hash;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [SupportedOSPlatform("windows")]
    private static string TryGetProcessName(IntPtr hWnd)
    {
        try
        {
            if (hWnd == IntPtr.Zero) return string.Empty;
            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == 0) return string.Empty;
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    [SupportedOSPlatform("windows")]
    private static IntPtr ResolveTargetWindowHandle(
        IntPtr currentHwnd,
        string initialTitle,
        string initialProcessName,
        bool isLeagueOfLegends)
    {
        if (isLeagueOfLegends)
        {
            var gameClientHwnd = IntPtr.Zero;
            var lobbyClientHwnd = IntPtr.Zero;

            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd) || IsIconic(hWnd))
                    return true;

                var len = GetWindowTextLength(hWnd);
                if (len <= 0)
                    return true;

                var sb = new StringBuilder(len + 1);
                GetWindowText(hWnd, sb, sb.Capacity);
                var title = sb.ToString().Trim();

                if (!GetWindowRect(hWnd, out var rect))
                    return true;

                var w = rect.Right - rect.Left;
                var h = rect.Bottom - rect.Top;
                if (w < 200 || h < 200)
                    return true;

                var procName = TryGetProcessName(hWnd);

                if (title.Contains("League of Legends (TM) Client", StringComparison.OrdinalIgnoreCase) ||
                    procName.Equals("League of Legends", StringComparison.OrdinalIgnoreCase))
                {
                    gameClientHwnd = hWnd;
                    return false; // Encontrou a janela da partida; para imediatamente
                }

                if (lobbyClientHwnd == IntPtr.Zero &&
                    (title.Equals("League of Legends", StringComparison.OrdinalIgnoreCase) ||
                     procName.StartsWith("LeagueClient", StringComparison.OrdinalIgnoreCase)))
                {
                    lobbyClientHwnd = hWnd;
                }

                return true;
            }, IntPtr.Zero);

            if (gameClientHwnd != IntPtr.Zero)
                return gameClientHwnd;

            if (lobbyClientHwnd != IntPtr.Zero)
                return lobbyClientHwnd;
        }
        else if (!IsWindow(currentHwnd))
        {
            if (!string.IsNullOrWhiteSpace(initialProcessName))
            {
                var fallbackHwnd = IntPtr.Zero;
                EnumWindows((hWnd, _) =>
                {
                    if (!IsWindowVisible(hWnd) || IsIconic(hWnd))
                        return true;
                    if (!GetWindowRect(hWnd, out var rect))
                        return true;
                    if (rect.Right - rect.Left < 200 || rect.Bottom - rect.Top < 200)
                        return true;

                    var procName = TryGetProcessName(hWnd);
                    if (procName.Equals(initialProcessName, StringComparison.OrdinalIgnoreCase))
                    {
                        fallbackHwnd = hWnd;
                        return false;
                    }
                    return true;
                }, IntPtr.Zero);

                if (fallbackHwnd != IntPtr.Zero)
                    return fallbackHwnd;
            }
        }

        return currentHwnd;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);
}
