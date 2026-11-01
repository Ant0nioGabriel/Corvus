using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Corvus.Models;
using GdiBitmap = System.Drawing.Bitmap;
using GdiCopyPixelOperation = System.Drawing.CopyPixelOperation;
using GdiGraphics = System.Drawing.Graphics;
using GdiImageLockMode = System.Drawing.Imaging.ImageLockMode;
using GdiInterpolationMode = System.Drawing.Drawing2D.InterpolationMode;
using GdiPixelFormat = System.Drawing.Imaging.PixelFormat;
using GdiRectangle = System.Drawing.Rectangle;
using GdiSize = System.Drawing.Size;

namespace Corvus.Video;

public static class WindowEnumerationService
{
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private const int DwmwaCloaked = 14;
    private const uint PwRenderFullContent = 0x00000002;
    private const int ThumbnailWidth = 320;
    private const int ThumbnailHeight = 180;

    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<ScreenCaptureSource> GetWindowSources()
    {
        var results = new List<ScreenCaptureSource>();
        var currentProcessMainWindow = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;

        EnumWindows((hWnd, _) =>
        {
            if (hWnd == currentProcessMainWindow || !IsWindowVisible(hWnd) || IsIconic(hWnd))
            {
                return true;
            }

            var exStyle = GetWindowLongPtr(hWnd, GwlExStyle).ToInt64();
            if ((exStyle & WsExToolWindow) != 0)
            {
                return true;
            }

            if (DwmGetWindowAttribute(hWnd, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                return true;
            }

            var length = GetWindowTextLength(hWnd);
            if (length <= 0)
            {
                return true;
            }

            var builder = new StringBuilder(length + 1);
            GetWindowText(hWnd, builder, builder.Capacity);
            var title = builder.ToString().Trim();
            if (string.IsNullOrWhiteSpace(title) || title == "Program Manager")
            {
                return true;
            }

            if (!GetWindowRect(hWnd, out var rect))
            {
                return true;
            }

            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width < 100 || height < 100)
            {
                return true;
            }

            var thumbnail = CaptureWindowThumbnail(hWnd, width, height);
            results.Add(new ScreenCaptureSource(
                CaptureSourceKind.Window,
                title,
                hWnd,
                rect.Left,
                rect.Top,
                width,
                height,
                thumbnail));

            return true;
        }, IntPtr.Zero);

        return results;
    }

    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<ScreenCaptureSource> GetScreenSources()
    {
        var results = new List<ScreenCaptureSource>();
        var index = 1;

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr _, IntPtr _, ref Rect lprcMonitor, IntPtr _) =>
        {
            var width = lprcMonitor.Right - lprcMonitor.Left;
            var height = lprcMonitor.Bottom - lprcMonitor.Top;
            if (width > 0 && height > 0)
            {
                var thumbnail = CaptureScreenThumbnail(lprcMonitor.Left, lprcMonitor.Top, width, height);
                results.Add(new ScreenCaptureSource(
                    CaptureSourceKind.Screen,
                    $"Tela {index} ({width}x{height})",
                    IntPtr.Zero,
                    lprcMonitor.Left,
                    lprcMonitor.Top,
                    width,
                    height,
                    thumbnail));
                index++;
            }

            return true;
        }, IntPtr.Zero);

        return results;
    }

    [SupportedOSPlatform("windows")]
    private static WriteableBitmap? CaptureWindowThumbnail(IntPtr hWnd, int width, int height)
    {
        try
        {
            using var fullBitmap = new GdiBitmap(width, height, GdiPixelFormat.Format32bppArgb);
            using (var g = GdiGraphics.FromImage(fullBitmap))
            {
                var hdc = g.GetHdc();
                try
                {
                    PrintWindow(hWnd, hdc, PwRenderFullContent);
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
            }

            return ConvertResizeToAvaloniaBitmap(fullBitmap, ThumbnailWidth, ThumbnailHeight);
        }
        catch
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static WriteableBitmap? CaptureScreenThumbnail(int x, int y, int width, int height)
    {
        try
        {
            using var fullBitmap = new GdiBitmap(width, height, GdiPixelFormat.Format32bppArgb);
            using (var g = GdiGraphics.FromImage(fullBitmap))
            {
                g.CopyFromScreen(x, y, 0, 0, new GdiSize(width, height), GdiCopyPixelOperation.SourceCopy);
            }

            return ConvertResizeToAvaloniaBitmap(fullBitmap, ThumbnailWidth, ThumbnailHeight);
        }
        catch
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static WriteableBitmap ConvertResizeToAvaloniaBitmap(GdiBitmap source, int targetW, int targetH)
    {
        using var resized = new GdiBitmap(targetW, targetH, GdiPixelFormat.Format32bppArgb);
        using (var g = GdiGraphics.FromImage(resized))
        {
            g.InterpolationMode = GdiInterpolationMode.Bilinear;
            g.DrawImage(source, new GdiRectangle(0, 0, targetW, targetH));
        }

        var output = new WriteableBitmap(
            new PixelSize(targetW, targetH),
            new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888,
            AlphaFormat.Opaque);

        var data = resized.LockBits(
            new GdiRectangle(0, 0, targetW, targetH),
            GdiImageLockMode.ReadOnly,
            GdiPixelFormat.Format32bppArgb);

        try
        {
            using var fb = output.Lock();
            var rowBytes = targetW * 4;
            var tempRow = new byte[rowBytes];
            for (var r = 0; r < targetH; r++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, r * data.Stride), tempRow, 0, rowBytes);
                Marshal.Copy(tempRow, 0, IntPtr.Add(fb.Address, r * fb.RowBytes), rowBytes);
            }
        }
        finally
        {
            resized.UnlockBits(data);
        }

        return output;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);
}
