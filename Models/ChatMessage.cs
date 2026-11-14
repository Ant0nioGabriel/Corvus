using System;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Corvus.Models;

public sealed record MessageReactionItem(
    string Emoji,
    int Count,
    string TooltipText,
    ChatMessage ParentMessage)
{
    public string BadgeText => $"{Emoji} {Count}";
    public string UsersTooltip => TooltipText;
    public bool IsBrazilFlag => Emoji == "🇧🇷";
    public bool IsStandardEmoji => Emoji != "🇧🇷";
}

public partial class ChatMessage : ObservableObject
{
    public string MessageId { get; }
    public string Sender { get; }
    public string Role { get; }
    public string Channel { get; }
    public string Timestamp { get; }
    public Bitmap? AttachmentImage { get; }
    public string? FileName { get; }
    public string? FileSizeText { get; }
    public byte[]? VoiceNoteBytes { get; }
    public string? VoiceNoteDuration { get; }
    public string? TargetUser { get; }
    public Bitmap? SenderAvatar { get; }
    public string? ReplyToId { get; }
    public string? ReplyToSender { get; }
    public string? ReplyToContent { get; }
    public bool IsForwarded { get; }

    [ObservableProperty]
    private string _content;

    [ObservableProperty]
    private bool _isEdited;

    [ObservableProperty]
    private bool _isPinned;

    [ObservableProperty]
    private bool _isBookmarked;

    private string _reactionsText = "";
    public string ReactionsText
    {
        get => _reactionsText;
        set
        {
            if (SetProperty(ref _reactionsText, value ?? ""))
            {
                RebuildReactions();
            }
        }
    }

    public ObservableCollection<MessageReactionItem> Reactions { get; } = new();

    public bool HasReactions => Reactions.Count > 0;

    public ChatMessage(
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
        Bitmap? SenderAvatar = null,
        string? MessageId = null,
        bool IsEdited = false,
        bool IsPinned = false,
        string? ReplyToId = null,
        string? ReplyToSender = null,
        string? ReplyToContent = null,
        bool IsForwarded = false,
        string? ReactionsText = null)
    {
        this.MessageId = string.IsNullOrWhiteSpace(MessageId)
            ? $"msg-{Guid.NewGuid():N}"[..16]
            : MessageId.Trim();
        this.Sender = Sender;
        this.Role = Role;
        this.Channel = Channel;
        _content = Content ?? "";
        this.Timestamp = Timestamp;
        this.AttachmentImage = AttachmentImage;
        this.FileName = FileName;
        this.FileSizeText = FileSizeText;
        this.VoiceNoteBytes = VoiceNoteBytes;
        this.VoiceNoteDuration = VoiceNoteDuration;
        this.TargetUser = TargetUser;
        this.SenderAvatar = SenderAvatar;
        _isEdited = IsEdited;
        _isPinned = IsPinned;
        this.ReplyToId = ReplyToId;
        this.ReplyToSender = ReplyToSender;
        this.ReplyToContent = ReplyToContent;
        this.IsForwarded = IsForwarded;
        _reactionsText = ReactionsText ?? "";
        RebuildReactions();
    }

    partial void OnContentChanged(string value)
    {
        OnPropertyChanged(nameof(HasText));
        OnPropertyChanged(nameof(HasServerInvite));
        OnPropertyChanged(nameof(InvitedServerId));
        OnPropertyChanged(nameof(InvitedServerName));
    }

    public bool HasText => !string.IsNullOrWhiteSpace(Content);
    public bool HasImage => AttachmentImage is not null;
    public bool HasFileCard => !string.IsNullOrWhiteSpace(FileName) && AttachmentImage is null;
    public bool HasVoiceNote => VoiceNoteBytes is { Length: > 0 };
    public bool HasSenderAvatar => SenderAvatar is not null;
    public bool HasReply => !string.IsNullOrWhiteSpace(ReplyToSender) || !string.IsNullOrWhiteSpace(ReplyToContent);
    public string ReplyHeaderSender => $"@{ReplyToSender ?? "Usuário"}";
    public string ReplyHeaderPreview
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ReplyToContent))
            {
                return "Clique para ver anexo";
            }

            var singleLine = ReplyToContent.Replace("\r", " ").Replace("\n", " ").Trim();
            return singleLine.Length > 72 ? singleLine[..72] + "…" : singleLine;
        }
    }

    public string VoiceNoteLabel => $"Mensagem de voz ({VoiceNoteDuration ?? "0:02"})";
    public string HeaderText => $"{Sender} [{Role}]  •  {Timestamp}";

    private void RebuildReactions()
    {
        Reactions.Clear();
        if (!string.IsNullOrWhiteSpace(_reactionsText))
        {
            var entries = _reactionsText.Split('|', StringSplitOptions.RemoveEmptyEntries);
            foreach (var entry in entries)
            {
                var eq = entry.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                var emoji = entry[..eq].Trim();
                var users = entry[(eq + 1)..]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (!string.IsNullOrEmpty(emoji) && users.Length > 0)
                {
                    Reactions.Add(new MessageReactionItem(
                        emoji,
                        users.Length,
                        $"{emoji} por {string.Join(", ", users)}",
                        this));
                }
            }
        }
        OnPropertyChanged(nameof(HasReactions));
    }

    public void ToggleReactionLocally(string emoji, string username)
    {
        if (string.IsNullOrWhiteSpace(emoji) || string.IsNullOrWhiteSpace(username))
        {
            return;
        }

        var map = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string>>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(_reactionsText))
        {
            foreach (var entry in _reactionsText.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = entry.IndexOf('=');
                if (eq <= 0) continue;
                var em = entry[..eq].Trim();
                var us = entry[(eq + 1)..]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (!string.IsNullOrEmpty(em) && us.Count > 0)
                {
                    map[em] = us;
                }
            }
        }

        if (!map.TryGetValue(emoji, out var list))
        {
            list = new System.Collections.Generic.List<string>();
            map[emoji] = list;
        }

        var existingIdx = list.FindIndex(u => u.Equals(username, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
        {
            list.RemoveAt(existingIdx);
            if (list.Count == 0)
            {
                map.Remove(emoji);
            }
        }
        else
        {
            list.Add(username);
        }

        ReactionsText = string.Join("|", map.Select(kvp => $"{kvp.Key}={string.Join(",", kvp.Value)}"));
    }

    public bool HasServerInvite =>
        !string.IsNullOrWhiteSpace(Content) &&
        Content.Contains("corvus://convite/", StringComparison.OrdinalIgnoreCase);

    public string InvitedServerId
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Content))
            {
                return "CORVUS";
            }

            var idx = Content.IndexOf("corvus://convite/", StringComparison.OrdinalIgnoreCase);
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
                var id = Uri.UnescapeDataString(parts[0]);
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

            var idx = Content.IndexOf("corvus://convite/", StringComparison.OrdinalIgnoreCase);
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
            var decoded = Uri.UnescapeDataString(namePart);
            return string.IsNullOrWhiteSpace(decoded) ? "CORVUS" : decoded;
        }
    }
}
