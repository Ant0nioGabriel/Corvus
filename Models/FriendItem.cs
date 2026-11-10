using Avalonia.Media.Imaging;

namespace Corvus.Models;

public sealed record FriendItem(
    string Username,
    string StatusText,
    bool IsOnline,
    string Role = "Amigo",
    string RelationState = "accepted",
    Bitmap? AvatarBitmap = null)
{
    public string StatusDotColor => IsOnline ? "#23a55a" : "#52525b";

    public bool IsAccepted => RelationState == "accepted";

    public bool IsIncomingPending => RelationState == "incoming_pending";

    public bool IsOutgoingPending => RelationState == "outgoing_pending";

    public bool HasCustomAvatar => AvatarBitmap is not null;
}
