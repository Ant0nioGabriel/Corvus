using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using GdiBitmap = System.Drawing.Bitmap;
using GdiPixelFormat = System.Drawing.Imaging.PixelFormat;

namespace Corvus.Video;

public sealed class CameraCaptureService : IDisposable
{
    private const int Width = 480;
    private const int Height = 270;
    private const int WM_CAP_DRIVER_CONNECT = 0x040A;
    private const int WM_CAP_DRIVER_DISCONNECT = 0x040B;
    private const int WM_CAP_GRAB_FRAME = 0x043C;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public bool IsRunning => _loopTask is { IsCompleted: false };

    public event Action<WriteableBitmap>? FrameCaptured;

    public event Action<byte[]>? EncodedCameraPacketReady;

    public void Start(string username)
    {
        if (IsRunning)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(() => CaptureLoop(username, token), token);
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

    private void CaptureLoop(string username, CancellationToken token)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1))
        {
            return;
        }

        var writeableBitmaps = new[]
        {
            new WriteableBitmap(new PixelSize(Width, Height), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, AlphaFormat.Premul),
            new WriteableBitmap(new PixelSize(Width, Height), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, AlphaFormat.Premul)
        };
        var bufferIdx = 0;
        var frameInFlight = 0;
        var phase = 0.0;

        IntPtr hCapWnd = IntPtr.Zero;
        var hasHardwareCam = false;

        try
        {
            hCapWnd = capCreateCaptureWindowA("CorvusCam", 0, 0, 0, Width, Height, IntPtr.Zero, 0);
            if (hCapWnd != IntPtr.Zero)
            {
                hasHardwareCam = SendMessage(hCapWnd, WM_CAP_DRIVER_CONNECT, 0, 0) != IntPtr.Zero;
            }
        }
        catch
        {
            hasHardwareCam = false;
        }

        try
        {
            using var gdiBitmap = new GdiBitmap(Width, Height, GdiPixelFormat.Format32bppPArgb);
            using var graphics = Graphics.FromImage(gdiBitmap);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;

            while (!token.IsCancellationRequested)
            {
                var capturedHw = false;
                if (hasHardwareCam && hCapWnd != IntPtr.Zero)
                {
                    SendMessage(hCapWnd, WM_CAP_GRAB_FRAME, 0, 0);
                    var hdcSrc = GetDC(hCapWnd);
                    if (hdcSrc != IntPtr.Zero)
                    {
                        var hdcDest = graphics.GetHdc();
                        capturedHw = BitBlt(hdcDest, 0, 0, Width, Height, hdcSrc, 0, 0, 0x00CC0020);
                        graphics.ReleaseHdc(hdcDest);
                        ReleaseDC(hCapWnd, hdcSrc);
                    }
                }

                if (!capturedHw)
                {
                    // Renderiza câmera animada estilo Discord quando não há webcam física livre
                    phase += 0.14;
                    using var bgBrush = new LinearGradientBrush(
                        new System.Drawing.Point(0, 0),
                        new System.Drawing.Point(Width, Height),
                        Color.FromArgb(20, 18, 28),
                        Color.FromArgb(35, 22, 52));
                    graphics.FillRectangle(bgBrush, 0, 0, Width, Height);

                    var pulse = (float)(Math.Sin(phase) * 8.0 + 52.0);
                    using var ringPen = new Pen(Color.FromArgb(180, 35, 165, 90), 3f);
                    graphics.DrawEllipse(ringPen, Width / 2f - pulse, Height / 2f - pulse - 10, pulse * 2, pulse * 2);

                    using var avatarBrush = new SolidBrush(Color.FromArgb(43, 17, 58));
                    graphics.FillEllipse(avatarBrush, Width / 2 - 42, Height / 2 - 52, 84, 84);

                    using var fontTitle = new Font("Segoe UI", 16, FontStyle.Bold);
                    using var fontSub = new Font("Segoe UI", 10, FontStyle.Regular);
                    using var whiteBrush = new SolidBrush(Color.FromArgb(242, 243, 245));
                    using var greenBrush = new SolidBrush(Color.FromArgb(35, 165, 90));

                    var initials = string.IsNullOrWhiteSpace(username) ? "CV" : username[..Math.Min(2, username.Length)].ToUpperInvariant();
                    var strFmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    graphics.DrawString(initials, fontTitle, whiteBrush, new RectangleF(Width / 2f - 42, Height / 2f - 52, 84, 84), strFmt);
                    graphics.DrawString($"📹 {username} (Câmera Ativa)", fontSub, greenBrush, new PointF(Width / 2f, Height - 32), strFmt);
                }

                if (Interlocked.CompareExchange(ref frameInFlight, 1, 0) == 0)
                {
                    var targetBmp = writeableBitmaps[bufferIdx];
                    bufferIdx ^= 1;

                    var rect = new System.Drawing.Rectangle(0, 0, Width, Height);
                    var bmpData = gdiBitmap.LockBits(rect, ImageLockMode.ReadOnly, GdiPixelFormat.Format32bppPArgb);
                    try
                    {
                        using var locked = targetBmp.Lock();
                        var bytesToCopy = Math.Min(locked.RowBytes * Height, bmpData.Stride * Height);
                        CopyMemory(locked.Address, bmpData.Scan0, (uint)bytesToCopy);
                    }
                    finally
                    {
                        gdiBitmap.UnlockBits(bmpData);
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

                    if (EncodedCameraPacketReady is not null)
                    {
                        try
                        {
                            using var ms = new System.IO.MemoryStream();
                            ms.WriteByte(4); // Pacote tipo 4 = Quadro de Câmera (JPEG)
                            gdiBitmap.Save(ms, ImageFormat.Jpeg);
                            EncodedCameraPacketReady.Invoke(ms.ToArray());
                        }
                        catch
                        {
                        }
                    }
                }

                Thread.Sleep(50); // ~20 FPS
            }
        }
        finally
        {
            if (hasHardwareCam && hCapWnd != IntPtr.Zero)
            {
                try { SendMessage(hCapWnd, WM_CAP_DRIVER_DISCONNECT, 0, 0); } catch { }
            }
            if (hCapWnd != IntPtr.Zero)
            {
                try { DestroyWindow(hCapWnd); } catch { }
            }
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
    }

    [DllImport("avicap32.dll", EntryPoint = "capCreateCaptureWindowA", CharSet = CharSet.Ansi)]
    private static extern IntPtr capCreateCaptureWindowA(
        string lpszWindowName, int dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, int nID);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int Msg, int wParam, int lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(
        IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight,
        IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);

    [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory", SetLastError = false)]
    private static extern void CopyMemory(IntPtr dest, IntPtr src, uint count);
}

