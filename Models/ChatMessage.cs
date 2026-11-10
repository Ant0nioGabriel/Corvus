using Avalonia.Media.Imaging;

namespace Corvus.Models;

public sealed record ChatMessage(
    string Sender,
    string Role,
    string Channel,
    string Content,
    string Timestamp,
    Bitmap? AttachmentImage = null,
    string? FileName = null,
    string? FileSizeText = null,
    byte[]? VoiceNoteBytes = null,
    string? VoiceNoteDuration = null,
    string? TargetUser = null,
    Bitmap? SenderAvatar = null)
{
    public bool HasText => !string.IsNullOrWhiteSpace(Content);
    public bool HasImage => AttachmentImage is not null;
    public bool HasFileCard => !string.IsNullOrWhiteSpace(FileName) && AttachmentImage is null;
    public bool HasVoiceNote => VoiceNoteBytes is { Length: > 0 };
    public bool HasSenderAvatar => SenderAvatar is not null;
    public string VoiceNoteLabel => $"Mensagem de voz ({VoiceNoteDuration ?? "0:02"})";
    public string HeaderText => $"{Sender} [{Role}]  •  {Timestamp}";

    public bool HasServerInvite =>
        !string.IsNullOrWhiteSpace(Content) &&
        Content.Contains("corvus://convite/", System.StringComparison.OrdinalIgnoreCase);

    public string InvitedServerName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Content))
            {
                return "CORVUS";
            }

            var idx = Content.IndexOf("corvus://convite/", System.StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return "CORVUS";
            }

            var raw = Content[(idx + "corvus://convite/".Length)..].Trim();
            var endIdx = raw.IndexOfAny(new[] { ' ', '\r', '\n', '\t' });
            if (endIdx >= 0)
            {
                raw = raw[..endIdx];
            }

            var decoded = System.Uri.UnescapeDataString(raw.Trim('/'));
            return string.IsNullOrWhiteSpace(decoded) ? "CORVUS" : decoded;
        }
    }
}
