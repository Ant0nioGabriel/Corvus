using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Corvus.Audio;
using Corvus.Models;
using Corvus.Services;

namespace Corvus.ViewModels;

public partial class MainViewModel
{
    public ObservableCollection<TextChannelItem> TextChannels { get; } = new()
    {
        new TextChannelItem { Name = "geral", IsSelected = true, Background = DefaultActiveChannelBrush, Foreground = "#ffffff" },
        new TextChannelItem { Name = "musga" },
        new TextChannelItem { Name = "gemi" },
        new TextChannelItem { Name = "munga" }
    };

    [ObservableProperty]
    private bool _isCreateTextChannelBoxVisible;

    [ObservableProperty]
    private string _newTextChannelName = "";

    [ObservableProperty]
    private string _activeTextChannel = "geral";

    [ObservableProperty]
    private string _chatPlaceholderText = "Enviar mensagem em #geral...";

    [ObservableProperty]
    private IBrush _geralTextChannelBackground = DefaultActiveChannelBrush;

    [ObservableProperty]
    private string _geralTextChannelForeground = "#ffffff";

    [ObservableProperty]
    private IBrush _musgaTextChannelBackground = InactiveChannelBrush;

    [ObservableProperty]
    private string _musgaTextChannelForeground = "#9e94a8";

    [ObservableProperty]
    private IBrush _gemiTextChannelBackground = InactiveChannelBrush;

    [ObservableProperty]
    private string _gemiTextChannelForeground = "#9e94a8";

    [ObservableProperty]
    private IBrush _mungaTextChannelBackground = InactiveChannelBrush;

    [ObservableProperty]
    private string _mungaTextChannelForeground = "#9e94a8";

    [ObservableProperty]
    private bool _isRecordingVoiceNote;

    [ObservableProperty]
    private string _voiceNoteButtonText = "🎙️";

    [ObservableProperty]
    private string _voiceNoteButtonBackground = "#18080a";

    [ObservableProperty]
    private string _chatInputText = "";

    [ObservableProperty]
    private bool _showChatAttachmentButton = true;

    [ObservableProperty]
    private bool _showVoiceNoteButton;

    [ObservableProperty]
    private bool _showChatSendButton;

    [ObservableProperty]
    private bool _showChatEmojiButton = true;

    [ObservableProperty]
    private bool _isChatComposerCompact = true;

    [ObservableProperty]
    private bool _isChatEmojiPickerOpen;

    [ObservableProperty]
    private string _chatComposerSettingsStatus = "";

    [ObservableProperty]
    private string _chatHeaderTitle = "Amigos";

    public Avalonia.Thickness ChatComposerPadding => IsChatComposerCompact
        ? new Avalonia.Thickness(8, 4)
        : new Avalonia.Thickness(12, 7);

    partial void OnIsChatComposerCompactChanged(bool value)
    {
        OnPropertyChanged(nameof(ChatComposerPadding));
    }

    [RelayCommand]
    private void SaveChatComposerSettings()
    {
        var settings = CorvusSettingsService.Load();
        settings.ShowChatAttachmentButton = ShowChatAttachmentButton;
        settings.ShowVoiceNoteButton = ShowVoiceNoteButton;
        settings.ShowChatSendButton = ShowChatSendButton;
        settings.ShowChatEmojiButton = ShowChatEmojiButton;
        settings.IsChatComposerCompact = IsChatComposerCompact;
        CorvusSettingsService.Save(settings);
        ChatComposerSettingsStatus = "Preferências da barra de mensagem salvas.";
    }

    [RelayCommand]
    private void ToggleChatEmojiPicker()
    {
        IsChatEmojiPickerOpen = !IsChatEmojiPickerOpen;
    }

    [RelayCommand]
    private void InsertChatEmoji(string? emoji)
    {
        if (string.IsNullOrEmpty(emoji))
        {
            return;
        }

        ChatInputText += emoji;
        IsChatEmojiPickerOpen = false;
    }

    [RelayCommand]
    private void ToggleCreateTextChannelBox()
    {
        IsCreateTextChannelBoxVisible = !IsCreateTextChannelBoxVisible;
    }

    [RelayCommand]
    private async Task CreateNewTextChannel()
    {
        var name = NewTextChannelName.Trim().ToLowerInvariant().Replace(" ", "-");
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        NewTextChannelName = "";
        IsCreateTextChannelBoxVisible = false;

        if (_networkClient.IsConnected)
        {
            await _networkClient.CreateChannelAsync(name, isVoice: false);
        }
        else if (!TextChannels.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            TextChannels.Add(new TextChannelItem { Name = name });
        }

        SelectTextChannel(name);
    }

    [RelayCommand]
    private async Task DeleteTextChannel(TextChannelItem? item)
    {
        if (item is null || TextChannels.Count <= 1 || !IsCurrentUserAdmin)
        {
            return;
        }

        if (_networkClient.IsConnected)
        {
            await _networkClient.DeleteChannelAsync(item.Name, isVoice: false);
        }
        else
        {
            TextChannels.Remove(item);
        }

        if (ActiveTextChannel.Equals(item.Name, StringComparison.OrdinalIgnoreCase))
        {
            var fallback = TextChannels.FirstOrDefault()?.Name ?? "geral";
            SelectTextChannel(fallback);
        }
    }

    [RelayCommand]
    private void SelectTextChannelItem(TextChannelItem? item)
    {
        if (item is not null)
        {
            SelectTextChannel(item.Name);
        }
    }

    private void SyncTextChannels(IReadOnlyList<string> serverTextChannels)
    {
        var existingNames = TextChannels.Select(c => c.Name).ToList();
        if (existingNames.SequenceEqual(serverTextChannels, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        TextChannels.Clear();
        foreach (var ch in serverTextChannels)
        {
            var selected = ch.Equals(ActiveTextChannel, StringComparison.OrdinalIgnoreCase);
            TextChannels.Add(new TextChannelItem
            {
                Name = ch,
                IsSelected = selected,
                Background = selected ? CurrentActiveChannelBrush : InactiveChannelBrush,
                Foreground = selected ? (SelectedThemeMode == "Claro" ? "#1f1624" : "#ffffff") : "#9e94a8"
            });
        }

        if (!TextChannels.Any(c => c.IsSelected) && TextChannels.Count > 0)
        {
            SelectTextChannel(TextChannels[0].Name);
        }
    }

    [RelayCommand]
    private void SelectGeralTextChannel() => SelectTextChannel("geral");

    [RelayCommand]
    private void SelectMusgaTextChannel() => SelectTextChannel("musga");

    [RelayCommand]
    private void SelectGemiTextChannel() => SelectTextChannel("gemi");

    [RelayCommand]
    private void SelectMungaTextChannel() => SelectTextChannel("munga");

    private void SelectTextChannel(string channel)
    {
        IsFriendsViewVisible = false;
        IsVoiceChannelStageVisible = false;
        ActiveDmTargetUser = null;
        EditingMessage = null;
        ActiveTextChannel = channel;
        ChatHeaderTitle = channel;
        ChatPlaceholderText = $"Enviar mensagem em #{channel}...";

        RefreshTextChannelBrushes();
        RefreshVisibleChatMessages();
    }

    public void RefreshTextChannelBrushes()
    {
        var channel = string.IsNullOrWhiteSpace(ActiveTextChannel) ? "geral" : ActiveTextChannel;
        var activeBrush = CurrentActiveChannelBrush;
        var activeFg = SelectedThemeMode == "Claro" ? "#1f1624" : "#ffffff";

        foreach (var item in TextChannels)
        {
            var isMatch = item.Name.Equals(channel, StringComparison.OrdinalIgnoreCase);
            item.IsSelected = isMatch;
            item.Background = isMatch ? activeBrush : InactiveChannelBrush;
            item.Foreground = isMatch ? activeFg : "#9e94a8";
            if (isMatch)
            {
                item.UnreadCount = 0;
            }
        }

        GeralTextChannelBackground = channel == "geral" ? activeBrush : InactiveChannelBrush;
        GeralTextChannelForeground = channel == "geral" ? activeFg : "#9e94a8";
        MusgaTextChannelBackground = channel == "musga" ? activeBrush : InactiveChannelBrush;
        MusgaTextChannelForeground = channel == "musga" ? activeFg : "#9e94a8";
        GemiTextChannelBackground = channel == "gemi" ? activeBrush : InactiveChannelBrush;
        GemiTextChannelForeground = channel == "gemi" ? activeFg : "#9e94a8";
        MungaTextChannelBackground = channel == "munga" ? activeBrush : InactiveChannelBrush;
        MungaTextChannelForeground = channel == "munga" ? activeFg : "#9e94a8";
    }

    [RelayCommand]
    private async Task ToggleRecordVoiceNote()
    {
        if (!IsRecordingVoiceNote)
        {
            _voiceNoteService.StartRecording(SelectedInputDevice?.Index);
            if (_voiceNoteService.IsRecording)
            {
                IsRecordingVoiceNote = true;
                VoiceNoteButtonText = "⏹️ Enviar áudio";
                VoiceNoteButtonBackground = "#dc2626";
            }
            return;
        }

        var (pcmBytes, duration) = _voiceNoteService.StopRecording();
        IsRecordingVoiceNote = false;
        VoiceNoteButtonText = "🎙️";
        VoiceNoteButtonBackground = "#18080a";

        if (pcmBytes.Length == 0)
        {
            return;
        }

        var scopedChannel = IsDirectMessageActive ? $"dm:{ActiveDmTargetUser}" : CurrentScopedChannelKey;
        var replyId = ReplyingToMessage?.MessageId;
        var replySender = ReplyingToMessage?.Sender;
        var replyContent = ReplyingToMessage?.Content;
        ReplyingToMessage = null;

        if (_networkClient.IsConnected)
        {
            await _networkClient.SendChatMessageAsync(
                content: "",
                voiceBase64: Convert.ToBase64String(pcmBytes),
                voiceDuration: duration,
                targetUser: ActiveDmTargetUser,
                channel: scopedChannel,
                replyToId: replyId,
                replyToSender: replySender,
                replyToContent: replyContent);
        }
        else
        {
            AddAndFilterMessage(new ChatMessage(
                Username,
                CurrentUserRoleText,
                scopedChannel,
                "",
                DateTime.Now.ToString("HH:mm"),
                VoiceNoteBytes: pcmBytes,
                VoiceNoteDuration: duration,
                TargetUser: ActiveDmTargetUser,
                SenderAvatar: UserAvatarBitmap,
                ReplyToId: replyId,
                ReplyToSender: replySender,
                ReplyToContent: replyContent));
        }
    }

    [RelayCommand]
    private void PlayVoiceNoteMessage(ChatMessage? message)
    {
        if (message?.VoiceNoteBytes is { Length: > 0 } bytes)
        {
            VoiceNoteService.PlayVoiceNote(bytes, SelectedOutputDevice?.Index);
        }
    }

    public async Task SendAttachmentAsync(string fileName, byte[] fileBytes, bool isImage)
    {
        const int maxAttachmentBytes = 8 * 1024 * 1024;
        if (fileBytes.Length == 0 || fileBytes.Length > maxAttachmentBytes)
        {
            ServerConnectionStatus = fileBytes.Length == 0
                ? "O arquivo selecionado está vazio."
                : "Arquivo muito grande (máximo 8 MB).";
            return;
        }

        Bitmap? bmp = null;
        if (isImage)
        {
            try
            {
                using var ms = new System.IO.MemoryStream(fileBytes);
                bmp = new Bitmap(ms);
            }
            catch
            {
                isImage = false;
            }
        }

        var sizeText = fileBytes.Length >= 1024 * 1024
            ? $"{fileBytes.Length / (1024.0 * 1024.0):0.00} MB"
            : $"{fileBytes.Length / 1024.0:0.00} KB";

        var scopedChannel = IsDirectMessageActive ? $"dm:{ActiveDmTargetUser}" : CurrentScopedChannelKey;
        var replyId = ReplyingToMessage?.MessageId;
        var replySender = ReplyingToMessage?.Sender;
        var replyContent = ReplyingToMessage?.Content;
        ReplyingToMessage = null;

        if (_networkClient.IsConnected)
        {
            bmp?.Dispose();
            await _networkClient.SendChatMessageAsync(
                content: ChatInputText.Trim(),
                imageBase64: isImage ? Convert.ToBase64String(fileBytes) : null,
                fileName: fileName,
                fileSizeText: sizeText,
                targetUser: ActiveDmTargetUser,
                channel: scopedChannel,
                replyToId: replyId,
                replyToSender: replySender,
                replyToContent: replyContent);
            ChatInputText = "";
        }
        else
        {
            AddAndFilterMessage(new ChatMessage(
                Username,
                CurrentUserRoleText,
                scopedChannel,
                ChatInputText.Trim(),
                DateTime.Now.ToString("HH:mm"),
                AttachmentImage: bmp,
                FileName: fileName,
                FileSizeText: sizeText,
                TargetUser: ActiveDmTargetUser,
                SenderAvatar: UserAvatarBitmap,
                ReplyToId: replyId,
                ReplyToSender: replySender,
                ReplyToContent: replyContent));
            ChatInputText = "";
        }
    }

    [RelayCommand]
    private async Task SendChatMessage()
    {
        var text = ChatInputText.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (EditingMessage is not null)
        {
            var msgToEdit = EditingMessage;
            EditingMessage = null;
            ChatInputText = "";
            msgToEdit.Content = text;
            msgToEdit.IsEdited = true;

            if (_networkClient.IsConnected)
            {
                await _networkClient.EditMessageAsync(msgToEdit.MessageId, text);
            }
            return;
        }

        ChatInputText = "";

        var scopedChannel = IsDirectMessageActive ? $"dm:{ActiveDmTargetUser}" : CurrentScopedChannelKey;
        var replyId = ReplyingToMessage?.MessageId;
        var replySender = ReplyingToMessage?.Sender;
        var replyContent = ReplyingToMessage is not null
            ? (!string.IsNullOrWhiteSpace(ReplyingToMessage.Content)
                ? ReplyingToMessage.Content
                : (ReplyingToMessage.FileName ?? "Mensagem de voz"))
            : null;
        ReplyingToMessage = null;

        if (_networkClient.IsConnected)
        {
            await _networkClient.SendChatMessageAsync(
                text,
                targetUser: ActiveDmTargetUser,
                channel: scopedChannel,
                replyToId: replyId,
                replyToSender: replySender,
                replyToContent: replyContent);
        }
        else
        {
            AddAndFilterMessage(new ChatMessage(
                Username,
                CurrentUserRoleText,
                scopedChannel,
                text,
                DateTime.Now.ToString("HH:mm"),
                TargetUser: ActiveDmTargetUser,
                SenderAvatar: UserAvatarBitmap,
                ReplyToId: replyId,
                ReplyToSender: replySender,
                ReplyToContent: replyContent));
        }
    }

    // =====================================================================
    // MENU DE CONTEXTO DE MENSAGEM (Editar, Responder, Fixar, Encaminhar...)
    // =====================================================================

    public ObservableCollection<ChatMessage> PinnedMessages { get; } = new();
    public ObservableCollection<ChatMessage> BookmarkedMessages { get; } = new();

    [ObservableProperty]
    private ChatMessage? _contextMenuMessage;

    [ObservableProperty]
    private bool _isContextReactionPickerOpen;

    [ObservableProperty]
    private ChatMessage? _replyingToMessage;

    [ObservableProperty]
    private ChatMessage? _editingMessage;

    [ObservableProperty]
    private ChatMessage? _forwardingMessage;

    [ObservableProperty]
    private bool _isForwardModalOpen;

    [ObservableProperty]
    private bool _isPinnedMessagesPopupOpen;

    [ObservableProperty]
    private bool _isBookmarkedMessagesPopupOpen;

    public bool IsContextMessageOwn =>
        ContextMenuMessage is not null &&
        ContextMenuMessage.Sender.Equals(Username, StringComparison.OrdinalIgnoreCase);

    public bool IsContextMessageDeletable => IsContextMessageOwn || IsCurrentUserAdmin;

    public string ContextMessagePinText =>
        ContextMenuMessage?.IsPinned == true ? "Desafixar mensagem" : "Fixar mensagem";

    public string ContextMessageBookmarkText =>
        ContextMenuMessage?.IsBookmarked == true ? "Remover dos favoritos" : "Favoritar mensagem";

    public bool IsReplyingToMessage => ReplyingToMessage is not null;
    public bool IsEditingMessage => EditingMessage is not null;
    public bool HasReplyOrEditBanner => IsReplyingToMessage || IsEditingMessage;

    public string ReplyOrEditBannerTitle => IsEditingMessage
        ? "✏️ Editando mensagem"
        : (ReplyingToMessage is not null ? $"↩️ Respondendo a @{ReplyingToMessage.Sender}" : "");

    public string ReplyOrEditBannerPreview => IsEditingMessage
        ? (EditingMessage?.Content ?? "")
        : (ReplyingToMessage?.ReplyHeaderPreview ?? "");

    public bool HasPinnedMessages => PinnedMessages.Count > 0;
    public bool HasBookmarkedMessages => BookmarkedMessages.Count > 0;

    partial void OnReplyingToMessageChanged(ChatMessage? value)
    {
        OnPropertyChanged(nameof(IsReplyingToMessage));
        OnPropertyChanged(nameof(HasReplyOrEditBanner));
        OnPropertyChanged(nameof(ReplyOrEditBannerTitle));
        OnPropertyChanged(nameof(ReplyOrEditBannerPreview));
    }

    partial void OnEditingMessageChanged(ChatMessage? value)
    {
        OnPropertyChanged(nameof(IsEditingMessage));
        OnPropertyChanged(nameof(HasReplyOrEditBanner));
        OnPropertyChanged(nameof(ReplyOrEditBannerTitle));
        OnPropertyChanged(nameof(ReplyOrEditBannerPreview));
    }

    public void PrepareMessageContextMenu(ChatMessage message)
    {
        ContextMenuMessage = message;
        IsContextReactionPickerOpen = false;
        OnPropertyChanged(nameof(IsContextMessageOwn));
        OnPropertyChanged(nameof(IsContextMessageDeletable));
        OnPropertyChanged(nameof(ContextMessagePinText));
        OnPropertyChanged(nameof(ContextMessageBookmarkText));
    }

    [RelayCommand]
    private void CancelReplyOrEdit()
    {
        if (IsEditingMessage)
        {
            ChatInputText = "";
        }
        EditingMessage = null;
        ReplyingToMessage = null;
    }

    [RelayCommand]
    private void ToggleContextReactionPicker()
    {
        IsContextReactionPickerOpen = !IsContextReactionPickerOpen;
    }

    [RelayCommand]
    private async Task ReactToContextMessage(string? emoji)
    {
        if (ContextMenuMessage is null || string.IsNullOrWhiteSpace(emoji))
        {
            return;
        }

        await ToggleReactionOnMessageAsync(ContextMenuMessage, emoji);
    }

    [RelayCommand]
    private async Task ClickReactionBadge(MessageReactionItem? item)
    {
        if (item?.ParentMessage is null || string.IsNullOrWhiteSpace(item.Emoji))
        {
            return;
        }

        await ToggleReactionOnMessageAsync(item.ParentMessage, item.Emoji);
    }

    public async Task ToggleReactionOnMessageAsync(ChatMessage message, string emoji)
    {
        message.ToggleReactionLocally(emoji, Username);
        if (_networkClient.IsConnected)
        {
            await _networkClient.ReactToMessageAsync(message.MessageId, emoji);
        }
    }

    [RelayCommand]
    private void StartEditContextMessage() => StartEditMessage(ContextMenuMessage);

    [RelayCommand]
    private void StartEditMessage(ChatMessage? message)
    {
        if (message is null || !message.Sender.Equals(Username, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ReplyingToMessage = null;
        EditingMessage = message;
        ChatInputText = message.Content;
    }

    [RelayCommand]
    private void StartReplyContextMessage() => StartReplyMessage(ContextMenuMessage);

    [RelayCommand]
    private void StartReplyMessage(ChatMessage? message)
    {
        if (message is null)
        {
            return;
        }

        EditingMessage = null;
        ReplyingToMessage = message;
    }

    [RelayCommand]
    private void StartForwardContextMessage() => StartForwardMessage(ContextMenuMessage);

    [RelayCommand]
    private void StartForwardMessage(ChatMessage? message)
    {
        if (message is null)
        {
            return;
        }

        ForwardingMessage = message;
        IsForwardModalOpen = true;
    }

    [RelayCommand]
    private void CloseForwardModal() => IsForwardModalOpen = false;

    private string? SerializeBitmapToBase64(Bitmap? bitmap)
    {
        if (bitmap is null || !_networkClient.IsConnected)
        {
            return null;
        }

        try
        {
            using var ms = new System.IO.MemoryStream();
            bitmap.Save(ms, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            return Convert.ToBase64String(ms.ToArray());
        }
        catch
        {
            return null;
        }
    }

    [RelayCommand]
    private async Task ForwardToTextChannel(TextChannelItem? channel)
    {
        if (ForwardingMessage is null || channel is null)
        {
            return;
        }

        var msg = ForwardingMessage;
        IsForwardModalOpen = false;
        var srvId = string.IsNullOrWhiteSpace(CurrentServerId) ? "CORVUS" : CurrentServerId.Trim();
        var scopedKey = $"{srvId}:#{channel.Name.Trim().ToLowerInvariant()}";
        var forwardedText = string.IsNullOrWhiteSpace(msg.Content)
            ? $"↪️ Mensagem de {msg.Sender}"
            : msg.Content;

        var forwardedImageBase64 = SerializeBitmapToBase64(msg.AttachmentImage);

        if (_networkClient.IsConnected)
        {
            await _networkClient.SendChatMessageAsync(
                content: forwardedText,
                imageBase64: forwardedImageBase64,
                fileName: msg.FileName,
                fileSizeText: msg.FileSizeText,
                voiceBase64: msg.VoiceNoteBytes is { Length: > 0 } ? Convert.ToBase64String(msg.VoiceNoteBytes) : null,
                voiceDuration: msg.VoiceNoteDuration,
                channel: scopedKey,
                isForwarded: true);
        }
        else
        {
            AddAndFilterMessage(new ChatMessage(
                Username,
                CurrentUserRoleText,
                scopedKey,
                forwardedText,
                DateTime.Now.ToString("HH:mm"),
                AttachmentImage: msg.AttachmentImage,
                FileName: msg.FileName,
                FileSizeText: msg.FileSizeText,
                VoiceNoteBytes: msg.VoiceNoteBytes,
                VoiceNoteDuration: msg.VoiceNoteDuration,
                SenderAvatar: UserAvatarBitmap,
                IsForwarded: true));
        }

        SelectTextChannel(channel.Name);
        ServerConnectionStatus = $"↪️ Mensagem encaminhada para #{channel.Name}.";
    }

    [RelayCommand]
    private async Task ForwardToFriend(FriendItem? friend)
    {
        if (ForwardingMessage is null || friend is null)
        {
            return;
        }

        var msg = ForwardingMessage;
        IsForwardModalOpen = false;
        var dmChannel = $"dm:{friend.Username}";
        var forwardedText = string.IsNullOrWhiteSpace(msg.Content)
            ? $"↪️ Mensagem de {msg.Sender}"
            : msg.Content;

        var forwardedImageBase64 = SerializeBitmapToBase64(msg.AttachmentImage);

        if (_networkClient.IsConnected)
        {
            await _networkClient.SendChatMessageAsync(
                content: forwardedText,
                imageBase64: forwardedImageBase64,
                fileName: msg.FileName,
                fileSizeText: msg.FileSizeText,
                voiceBase64: msg.VoiceNoteBytes is { Length: > 0 } ? Convert.ToBase64String(msg.VoiceNoteBytes) : null,
                voiceDuration: msg.VoiceNoteDuration,
                targetUser: friend.Username,
                channel: dmChannel,
                isForwarded: true);
        }
        else
        {
            AddAndFilterMessage(new ChatMessage(
                Username,
                CurrentUserRoleText,
                dmChannel,
                forwardedText,
                DateTime.Now.ToString("HH:mm"),
                AttachmentImage: msg.AttachmentImage,
                FileName: msg.FileName,
                FileSizeText: msg.FileSizeText,
                VoiceNoteBytes: msg.VoiceNoteBytes,
                VoiceNoteDuration: msg.VoiceNoteDuration,
                TargetUser: friend.Username,
                SenderAvatar: UserAvatarBitmap,
                IsForwarded: true));
        }

        StartDirectMessage(friend);
        ServerConnectionStatus = $"↪️ Mensagem encaminhada para @{friend.Username}.";
    }

    [RelayCommand]
    private async Task CreateTopicFromContextMessage()
    {
        if (ContextMenuMessage is null)
        {
            return;
        }

        var rawTopic = string.IsNullOrWhiteSpace(ContextMenuMessage.Content)
            ? $"topico-{ContextMenuMessage.Sender}"
            : string.Join("-", ContextMenuMessage.Content
                .ToLowerInvariant()
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Take(3));

        var cleanName = new string(rawTopic.Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray()).Trim('-');
        if (string.IsNullOrWhiteSpace(cleanName))
        {
            cleanName = $"topico-{ContextMenuMessage.Sender.ToLowerInvariant()}";
        }
        if (cleanName.Length > 24)
        {
            cleanName = cleanName[..24].TrimEnd('-');
        }

        NewTextChannelName = cleanName;
        await CreateNewTextChannel();
    }

    [RelayCommand]
    private async Task TogglePinContextMessage()
    {
        if (ContextMenuMessage is null)
        {
            return;
        }

        var msg = ContextMenuMessage;
        msg.IsPinned = !msg.IsPinned;
        RefreshPinnedMessages();
        OnPropertyChanged(nameof(ContextMessagePinText));

        if (_networkClient.IsConnected)
        {
            await _networkClient.PinMessageAsync(msg.MessageId, msg.IsPinned);
        }
    }

    [RelayCommand]
    private async Task UnpinMessage(ChatMessage? msg)
    {
        if (msg is null)
        {
            return;
        }

        msg.IsPinned = false;
        RefreshPinnedMessages();

        if (_networkClient.IsConnected)
        {
            await _networkClient.PinMessageAsync(msg.MessageId, false);
        }
    }

    [RelayCommand]
    private void TogglePinnedMessagesPopup()
    {
        RefreshPinnedMessages();
        IsPinnedMessagesPopupOpen = !IsPinnedMessagesPopupOpen;
    }

    [RelayCommand]
    private void ToggleBookmarkedMessagesPopup()
    {
        IsBookmarkedMessagesPopupOpen = !IsBookmarkedMessagesPopupOpen;
    }

    private void RefreshPinnedMessages()
    {
        PinnedMessages.Clear();
        foreach (var m in ChatMessages.Where(m => m.IsPinned))
        {
            PinnedMessages.Add(m);
        }
        OnPropertyChanged(nameof(HasPinnedMessages));
    }

    [RelayCommand]
    private void ToggleBookmarkContextMessage()
    {
        if (ContextMenuMessage is null)
        {
            return;
        }

        var msg = ContextMenuMessage;
        msg.IsBookmarked = !msg.IsBookmarked;
        if (msg.IsBookmarked)
        {
            if (!BookmarkedMessages.Contains(msg))
            {
                BookmarkedMessages.Add(msg);
            }
            ServerConnectionStatus = "🔖 Mensagem adicionada aos favoritos.";
        }
        else
        {
            BookmarkedMessages.Remove(msg);
            ServerConnectionStatus = "Mensagem removida dos favoritos.";
        }
        OnPropertyChanged(nameof(HasBookmarkedMessages));
        OnPropertyChanged(nameof(ContextMessageBookmarkText));
    }

    [RelayCommand]
    private void CreateReminderFromContextMessage()
    {
        if (ContextMenuMessage is null)
        {
            return;
        }

        var msg = ContextMenuMessage;
        ServerConnectionStatus = $"⏰ Lembrete agendado para a mensagem de {msg.Sender} (em 5 min).";
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMinutes(5));
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                _sfx.PlayJoinCall();
                ServerConnectionStatus = $"⏰ Lembrete de @{msg.Sender}: {msg.ReplyHeaderPreview}";
            });
        });
    }

    [RelayCommand]
    private void MarkContextMessageUnread()
    {
        if (IsDirectMessageActive && !string.IsNullOrWhiteSpace(ActiveDmTargetUser))
        {
            _unreadDmCounts[ActiveDmTargetUser] = 1;
            for (var i = 0; i < FriendsList.Count; i++)
            {
                if (FriendsList[i].Username.Equals(ActiveDmTargetUser, StringComparison.OrdinalIgnoreCase))
                {
                    FriendsList[i] = FriendsList[i] with { UnreadCount = 1 };
                    break;
                }
            }
        }
        else
        {
            var ch = TextChannels.FirstOrDefault(c => c.Name.Equals(ActiveTextChannel, StringComparison.OrdinalIgnoreCase));
            if (ch is not null)
            {
                ch.UnreadCount = Math.Max(1, ch.UnreadCount);
            }
        }
        ServerConnectionStatus = "🔔 Marcado como não lido.";
    }

    [RelayCommand]
    private void SpeakContextMessage()
    {
        if (ContextMenuMessage is null || string.IsNullOrWhiteSpace(ContextMenuMessage.Content))
        {
            return;
        }

        var textToSpeak = $"{ContextMenuMessage.Sender} disse: {ContextMenuMessage.Content}";
        var escaped = textToSpeak.Replace("'", "''").Replace("\"", "");
        _ = Task.Run(() =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell",
                    Arguments = $"-NoProfile -WindowStyle Hidden -Command \"Add-Type -AssemblyName System.Speech; (New-Object System.Speech.Synthesis.SpeechSynthesizer).Speak('{escaped}')\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }
            catch
            {
            }
        });
    }

    [RelayCommand]
    private async Task DeleteContextMessage() => await DeleteChatMessage(ContextMenuMessage);

    [RelayCommand]
    private async Task DeleteChatMessage(ChatMessage? msg)
    {
        if (msg is null)
        {
            return;
        }

        var canDelete = msg.Sender.Equals(Username, StringComparison.OrdinalIgnoreCase) || IsCurrentUserAdmin;
        if (!canDelete)
        {
            return;
        }

        _allMessages.Remove(msg);
        ChatMessages.Remove(msg);
        PinnedMessages.Remove(msg);
        BookmarkedMessages.Remove(msg);
        OnPropertyChanged(nameof(HasPinnedMessages));
        OnPropertyChanged(nameof(HasBookmarkedMessages));

        if (_networkClient.IsConnected)
        {
            await _networkClient.DeleteMessageAsync(msg.MessageId);
        }
    }

    private void HandleMessageEdited(string messageId, string newContent)
    {
        foreach (var msg in _allMessages.Where(m => m.MessageId.Equals(messageId, StringComparison.OrdinalIgnoreCase)))
        {
            msg.Content = newContent;
            msg.IsEdited = true;
        }
    }

    private void HandleMessageDeleted(string messageId)
    {
        var matches = _allMessages.Where(m => m.MessageId.Equals(messageId, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var m in matches)
        {
            _allMessages.Remove(m);
            ChatMessages.Remove(m);
            PinnedMessages.Remove(m);
            BookmarkedMessages.Remove(m);
        }
        OnPropertyChanged(nameof(HasPinnedMessages));
        OnPropertyChanged(nameof(HasBookmarkedMessages));
    }

    private void HandleMessagePinned(string messageId, bool isPinned)
    {
        foreach (var msg in _allMessages.Where(m => m.MessageId.Equals(messageId, StringComparison.OrdinalIgnoreCase)))
        {
            msg.IsPinned = isPinned;
        }
        RefreshPinnedMessages();
    }

    private void HandleMessageReactionsUpdated(string messageId, string reactionsText)
    {
        foreach (var msg in _allMessages.Where(m => m.MessageId.Equals(messageId, StringComparison.OrdinalIgnoreCase)))
        {
            msg.ReactionsText = reactionsText;
        }
    }
}
