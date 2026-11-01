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
    string? VoiceNoteDuration = null)
{
    public bool HasText => !string.IsNullOrWhiteSpace(Content);
    public bool HasImage => AttachmentImage is not null;
    public bool HasFileCard => !string.IsNullOrWhiteSpace(FileName) && AttachmentImage is null;
    public bool HasVoiceNote => VoiceNoteBytes is { Length: > 0 };
    public string VoiceNoteLabel => $"Mensagem de voz ({VoiceNoteDuration ?? "0:02"})";
    public string HeaderText => $"{Sender} [{Role}]  •  {Timestamp}";
}
