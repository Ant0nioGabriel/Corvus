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
        ActiveTextChannel = channel;
        ChatHeaderTitle = channel;
        ChatPlaceholderText = $"Enviar mensagem em #{channel}...";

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
        RefreshVisibleChatMessages();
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

        if (_networkClient.IsConnected)
        {
            await _networkClient.SendChatMessageAsync(
                content: "",
                voiceBase64: Convert.ToBase64String(pcmBytes),
                voiceDuration: duration,
                targetUser: ActiveDmTargetUser,
                channel: scopedChannel);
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
                SenderAvatar: UserAvatarBitmap));
        }
    }

    [RelayCommand]
    private void PlayVoiceNoteMessage(ChatMessage? message)
    {
        if (message?.VoiceNoteBytes is { Length: > 0 } bytes)
        {
            VoiceNoteService.PlayVoiceNote(bytes);
        }
    }

    public async Task SendAttachmentAsync(string fileName, byte[] fileBytes, bool isImage)
    {
        var sizeText = fileBytes.Length >= 1024 * 1024
            ? $"{fileBytes.Length / (1024.0 * 1024.0):0.00} MB"
            : $"{fileBytes.Length / 1024.0:0.00} KB";

        var scopedChannel = IsDirectMessageActive ? $"dm:{ActiveDmTargetUser}" : CurrentScopedChannelKey;

        if (_networkClient.IsConnected)
        {
            await _networkClient.SendChatMessageAsync(
                content: ChatInputText.Trim(),
                imageBase64: isImage ? Convert.ToBase64String(fileBytes) : null,
                fileName: fileName,
                fileSizeText: sizeText,
                targetUser: ActiveDmTargetUser,
                channel: scopedChannel);
            ChatInputText = "";
        }
        else
        {
            Bitmap? bmp = null;
            if (isImage)
            {
                using var ms = new System.IO.MemoryStream(fileBytes);
                bmp = new Bitmap(ms);
            }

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
                SenderAvatar: UserAvatarBitmap));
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

        ChatInputText = "";

        var scopedChannel = IsDirectMessageActive ? $"dm:{ActiveDmTargetUser}" : CurrentScopedChannelKey;

        if (_networkClient.IsConnected)
        {
            await _networkClient.SendChatMessageAsync(
                text,
                targetUser: ActiveDmTargetUser,
                channel: scopedChannel);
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
                SenderAvatar: UserAvatarBitmap));
        }
    }
}
