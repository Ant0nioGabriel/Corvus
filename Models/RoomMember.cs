using Avalonia.Media.Imaging;

namespace Corvus.Models;

public sealed record RoomMember(
    string Id,
    string Username,
    string Role,
    string Channel,
    bool IsStreaming,
    bool IsSpeaking = false,
    bool IsCameraOn = false,
    string CustomStatus = "",
    Bitmap? AvatarBitmap = null)
{
    public bool IsAdmin => Role.Contains("Mestre", System.StringComparison.OrdinalIgnoreCase);

    public string RoleBadge => IsAdmin ? "👑" : "";

    public string SpeakingBorderBrush => IsSpeaking ? "#ef4444" : "#27272a";

    public string AvatarBackground => IsSpeaking ? "#450a0a" : "#141417";

    public string UsernameForeground => IsSpeaking ? "#23a55a" : "#18181b";

    public bool HasCustomAvatar => AvatarBitmap is not null;

    public string ActivitySubtitle => Channel.StartsWith("direct-call:", System.StringComparison.Ordinal)
        ? "Em ligação direta"
        : !string.IsNullOrWhiteSpace(CustomStatus)
            ? CustomStatus
            : string.IsNullOrEmpty(Channel)
                ? "Conectado ao servidor"
                : IsStreaming
                    ? $"🔴 Transmitindo em {Channel}"
                    : $"🔊 Em voz ({Channel})";

    public string DisplayText => IsStreaming
        ? $"🐦‍⬛ {Username} [{Role}]  🔴 AO VIVO"
        : $"🐦‍⬛ {Username} [{Role}]";
}
