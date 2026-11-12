using Avalonia.Media.Imaging;

namespace Corvus.Models;

public sealed record ServerNode(
    string ServerId,
    string Name,
    string Address,
    string Initials,
    Bitmap? IconBitmap = null)
{
    public bool HasCustomIcon => IconBitmap is not null;
    public string TooltipText => $"{Name}";
}
