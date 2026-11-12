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

    public string InvitedServerId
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

            var parts = raw.Trim('/').Split('/');
            if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[0]))
            {
                var id = System.Uri.UnescapeDataString(parts[0]);
                return string.IsNullOrWhiteSpace(id) ? "CORVUS" : id;
            }

            return "CORVUS";
        }
    }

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

            var parts = raw.Trim('/').Split('/');
            var namePart = parts.Length >= 2 ? parts[1] : (parts.Length == 1 ? parts[0] : "");
            var decoded = System.Uri.UnescapeDataString(namePart);
            return string.IsNullOrWhiteSpace(decoded) ? "CORVUS" : decoded;
        }
    }
}
