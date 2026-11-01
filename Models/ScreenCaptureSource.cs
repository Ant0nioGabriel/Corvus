using System;
using Avalonia.Media.Imaging;

namespace Corvus.Models;

public enum CaptureSourceKind
{
    Window,
    Screen
}

public sealed record ScreenCaptureSource(
    CaptureSourceKind Kind,
    string Title,
    IntPtr WindowHandle,
    int BoundsX,
    int BoundsY,
    int BoundsWidth,
    int BoundsHeight,
    WriteableBitmap? Thumbnail);
