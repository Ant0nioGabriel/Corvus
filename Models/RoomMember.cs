namespace Corvus.Models;

public sealed record RoomMember(
    string Id,
    string Username,
    string Role,
    string Channel,
    bool IsStreaming,
    bool IsSpeaking = false)
{
    public bool IsAdmin => Role.Contains("Mestre", System.StringComparison.OrdinalIgnoreCase);

    public string RoleBadge => IsAdmin ? "👑" : "";

    public string SpeakingBorderBrush => IsSpeaking ? "#23a55a" : "Transparent";

    public string AvatarBackground => IsSpeaking ? "#143321" : "#232428";

    public string UsernameForeground => IsSpeaking ? "#ffffff" : "#c9c5d0";

    public string ActivitySubtitle => IsStreaming
        ? $"🔴 Transmitindo em {Channel}"
        : $"🔊 Em voz ({Channel})";

    public string DisplayText => IsStreaming
        ? $"🐦‍⬛ {Username} [{Role}]  🔴 AO VIVO"
        : $"🐦‍⬛ {Username} [{Role}]";
}
