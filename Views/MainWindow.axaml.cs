using System;
using System.ComponentModel;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Corvus.Models;
using Corvus.ViewModels;

namespace Corvus.Views;

public partial class MainWindow : Window
{
    private WindowState _previousWindowState = WindowState.Normal;
    private FloatingStreamWindow? _floatingStreamWindow;
    private MainViewModel? _boundViewModel;
    private Avalonia.Point _lastPointerPosition = new(160, 160);

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        KeyDown += OnWindowKeyDown;
        Closed += OnMainWindowClosed;
        AddHandler(PointerMovedEvent, OnWindowPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void OnWindowPointerMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _lastPointerPosition.X) > 1.5 || Math.Abs(pos.Y - _lastPointerPosition.Y) > 1.5)
        {
            _lastPointerPosition = pos;
            _boundViewModel?.NoteUserCallActivity();
        }
    }

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _lastPointerPosition = e.GetPosition(this);
        _boundViewModel?.NoteUserCallActivity();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_boundViewModel is not null)
        {
            _boundViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _boundViewModel = DataContext as MainViewModel;
        if (_boundViewModel is not null)
        {
            _boundViewModel.PropertyChanged += OnViewModelPropertyChanged;
            ApplyTheme(_boundViewModel.SelectedThemeMode);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundViewModel is null)
        {
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.IsStreamFullscreen) ||
            e.PropertyName == nameof(MainViewModel.IsVoiceStageFullscreen))
        {
            var shouldBeFullscreen =
                _boundViewModel.IsStreamFullscreen || _boundViewModel.IsVoiceStageFullscreen;

            if (shouldBeFullscreen)
            {
                if (WindowState != WindowState.FullScreen)
                {
                    _previousWindowState = WindowState;
                }
                WindowState = WindowState.FullScreen;
            }
            else if (WindowState == WindowState.FullScreen)
            {
                WindowState = _previousWindowState;
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.IsStreamFloating))
        {
            if (_boundViewModel.IsStreamFloating)
            {
                if (_floatingStreamWindow is null)
                {
                    _floatingStreamWindow = new FloatingStreamWindow
                    {
                        DataContext = _boundViewModel
                    };
                    _floatingStreamWindow.Closed += (_, _) => _floatingStreamWindow = null;
                    _floatingStreamWindow.Show();
                }
                else
                {
                    _floatingStreamWindow.Activate();
                }
            }
            else if (_floatingStreamWindow is not null)
            {
                var win = _floatingStreamWindow;
                _floatingStreamWindow = null;
                win.Close();
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.SelectedThemeMode))
        {
            ApplyTheme(_boundViewModel.SelectedThemeMode);
        }
    }

    private void ApplyTheme(string? themeMode)
    {
        void SetBrushColor(string key, string hex)
        {
            if (Resources.TryGetResource(key, ActualThemeVariant, out var res) && res is SolidColorBrush brush)
            {
                brush.Color = Color.Parse(hex);
            }
        }

        switch (themeMode)
        {
            case "Cinza":
                RequestedThemeVariant = ThemeVariant.Dark;
                Background = new SolidColorBrush(Color.Parse("#232428"));
                SetBrushColor("CanvasBrush", "#313338");
                SetBrushColor("ServerRailBrush", "#1e1f22");
                SetBrushColor("SidebarBrush", "#2b2d31");
                SetBrushColor("HeaderBrush", "#2f3136");
                SetBrushColor("PanelBorderBrush", "#3f4147");
                SetBrushColor("RaisedSurfaceBrush", "#383a40");
                SetBrushColor("AccentBrush", "#e65b6c");
                SetBrushColor("AccentDeepBrush", "#9e293d");
                SetBrushColor("PrimaryTextBrush", "#f2f3f5");
                SetBrushColor("SecondaryTextBrush", "#b5bac1");
                break;

            case "Escuro":
                RequestedThemeVariant = ThemeVariant.Dark;
                Background = new SolidColorBrush(Color.Parse("#09090b"));
                SetBrushColor("CanvasBrush", "#111214");
                SetBrushColor("ServerRailBrush", "#09090b");
                SetBrushColor("SidebarBrush", "#16161a");
                SetBrushColor("HeaderBrush", "#131316");
                SetBrushColor("PanelBorderBrush", "#27272a");
                SetBrushColor("RaisedSurfaceBrush", "#222227");
                SetBrushColor("AccentBrush", "#e65b6c");
                SetBrushColor("AccentDeepBrush", "#991b1b");
                SetBrushColor("PrimaryTextBrush", "#f4f4f5");
                SetBrushColor("SecondaryTextBrush", "#a1a1aa");
                break;

            case "Claro":
                RequestedThemeVariant = ThemeVariant.Light;
                Background = new SolidColorBrush(Color.Parse("#eae2ef"));
                SetBrushColor("CanvasBrush", "#f4eff6");
                SetBrushColor("ServerRailBrush", "#ded5e3");
                SetBrushColor("SidebarBrush", "#eae2ef");
                SetBrushColor("HeaderBrush", "#f8f5fa");
                SetBrushColor("PanelBorderBrush", "#cbbcd4");
                SetBrushColor("RaisedSurfaceBrush", "#dfd4e6");
                SetBrushColor("AccentBrush", "#d63d52");
                SetBrushColor("AccentDeepBrush", "#9e293d");
                SetBrushColor("PrimaryTextBrush", "#1f1624");
                SetBrushColor("SecondaryTextBrush", "#574b60");
                break;

            default: // "Padrao" (Cores originais do Corvus)
                RequestedThemeVariant = ThemeVariant.Dark;
                Background = new SolidColorBrush(Color.Parse("#17121b"));
                SetBrushColor("CanvasBrush", "#211725");
                SetBrushColor("ServerRailBrush", "#17101b");
                SetBrushColor("SidebarBrush", "#271927");
                SetBrushColor("HeaderBrush", "#211724");
                SetBrushColor("PanelBorderBrush", "#38253a");
                SetBrushColor("RaisedSurfaceBrush", "#38263a");
                SetBrushColor("AccentBrush", "#e65b6c");
                SetBrushColor("AccentDeepBrush", "#9e293d");
                SetBrushColor("PrimaryTextBrush", "#f4f4f5");
                SetBrushColor("SecondaryTextBrush", "#a1a1aa");
                break;
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        _boundViewModel?.NoteUserCallActivity();

        if (e.Key == Key.Escape)
        {
            if (ContextMenuOverlayLayer?.IsVisible == true)
            {
                HideAllContextFlyouts();
                e.Handled = true;
                return;
            }

            if (DataContext is MainViewModel vm)
            {
                if (vm.IsStreamFullscreen || vm.IsVoiceStageFullscreen)
                {
                    vm.IsStreamFullscreen = false;
                    vm.IsVoiceStageFullscreen = false;
                    e.Handled = true;
                }
                else if (vm.HasReplyOrEditBanner)
                {
                    vm.CancelReplyOrEditCommand.Execute(null);
                    e.Handled = true;
                }
            }
        }
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        if (_floatingStreamWindow is not null)
        {
            var win = _floatingStreamWindow;
            _floatingStreamWindow = null;
            win.Close();
        }

        (_boundViewModel ?? DataContext as MainViewModel)?.Dispose();
    }

    private void ChatInputTextBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = vm.SendChatMessageCommand.ExecuteAsync(null);
        }
        else if (e.Key == Key.Escape && vm.HasReplyOrEditBanner)
        {
            e.Handled = true;
            vm.CancelReplyOrEditCommand.Execute(null);
        }
    }

    private async void UploadServerIcon_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Escolher ícone do servidor",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                FilePickerFileTypes.ImageAll
            }
        });

        if (files.Count > 0)
        {
            await using var stream = await files[0].OpenReadAsync();
            var bitmap = new Bitmap(stream);
            vm.SetNewServerIcon(bitmap);
        }
    }

    private async void UploadChatAttachment_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Enviar imagem ou arquivo no chat",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                FilePickerFileTypes.All,
                FilePickerFileTypes.ImageAll
            }
        });

        if (files.Count == 0)
        {
            return;
        }

        var file = files[0];
        await using var stream = await file.OpenReadAsync();
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        var bytes = ms.ToArray();

        var ext = Path.GetExtension(file.Name).ToLowerInvariant();
        var isImage = ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".gif";

        const int maxAttachmentBytes = 8 * 1024 * 1024;
        if (bytes.Length == 0 || bytes.Length > maxAttachmentBytes)
        {
            vm.ServerConnectionStatus = bytes.Length == 0
                ? "O arquivo selecionado está vazio."
                : "Arquivo muito grande (limite de 8 MB para envio no chat).";
            return;
        }

        if (isImage)
        {
            try
            {
                using var checkMs = new MemoryStream(bytes);
                using var _ = new Bitmap(checkMs);
            }
            catch
            {
                isImage = false;
            }
        }

        await vm.SendAttachmentAsync(file.Name, bytes, isImage);
    }

    private async void UploadUserAvatar_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Escolher foto de perfil (Avatar)",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                FilePickerFileTypes.ImageAll
            }
        });

        if (files.Count == 0)
        {
            return;
        }

        await using var stream = await files[0].OpenReadAsync();
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        await vm.SetUserAvatarAsync(ms.ToArray());
    }

    private void CloseUserProfileCard_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.CloseUserProfileCardCommand.Execute(null);
        }
    }

    private async void CopyVoiceInvite_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        if (Clipboard is not null)
        {
            await Clipboard.SetTextAsync(vm.CurrentServerInviteLink);
        }

        _ = vm.CopyVoiceInviteCommand.ExecuteAsync(null);
    }

    private void HideAllContextFlyouts()
    {
        if (MessageContextMenuCard is not null)
        {
            MessageContextMenuCard.IsVisible = false;
        }

        if (UserContextMenuCard is not null)
        {
            UserContextMenuCard.IsVisible = false;
        }

        if (ContextMenuOverlayLayer is not null)
        {
            ContextMenuOverlayLayer.IsVisible = false;
        }
    }

    private void ContextMenuBackdrop_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        HideAllContextFlyouts();
        e.Handled = true;
    }

    private void ContextMenuBackdrop_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        HideAllContextFlyouts();
        e.Handled = true;
    }

    private void ShowOverlayContextMenu(Border card, double cardWidth, double estimatedHeight, Control target, ContextRequestedEventArgs? contextEvent)
    {
        if (ContextMenuOverlayLayer is null || MessageContextMenuCard is null || UserContextMenuCard is null)
        {
            return;
        }

        MessageContextMenuCard.IsVisible = ReferenceEquals(card, MessageContextMenuCard);
        UserContextMenuCard.IsVisible = ReferenceEquals(card, UserContextMenuCard);
        ContextMenuOverlayLayer.IsVisible = true;

        var pt = _lastPointerPosition;
        if (contextEvent is not null && contextEvent.TryGetPosition(this, out var ctxPt) && (ctxPt.X > 1 || ctxPt.Y > 1))
        {
            pt = ctxPt;
        }
        else if (pt.X <= 1 && pt.Y <= 1 && target.TranslatePoint(new Avalonia.Point(0, target.Bounds.Height), this) is { } translated)
        {
            pt = translated;
        }

        var winW = Bounds.Width > 100 ? Bounds.Width : 1024;
        var winH = Bounds.Height > 100 ? Bounds.Height : 576;

        var left = Math.Clamp(pt.X, 8, Math.Max(8, winW - cardWidth - 12));
        var top = Math.Clamp(pt.Y, 8, Math.Max(8, winH - estimatedHeight - 12));

        Canvas.SetLeft(card, left);
        Canvas.SetTop(card, top);

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var actualH = card.Bounds.Height;
            if (actualH > 20)
            {
                var currentWinH = Bounds.Height > 100 ? Bounds.Height : 576;
                var adjustedTop = Math.Clamp(pt.Y, 8, Math.Max(8, currentWinH - actualH - 12));
                Canvas.SetTop(card, adjustedTop);
            }
        });
    }

    private void FocusChatComposer()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            MainChatInputBox?.Focus();
            if (MainChatInputBox?.Text is { Length: > 0 } text)
            {
                MainChatInputBox.CaretIndex = text.Length;
            }
        });
    }

    private void MessageItem_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Control control)
        {
            return;
        }

        if (control.DataContext is ChatMessage msg && MessageContextMenuCard is not null)
        {
            e.Handled = true;
            vm.PrepareMessageContextMenu(msg);
            ShowOverlayContextMenu(MessageContextMenuCard, 236, 420, control, e);
        }
    }

    private void OpenMessageMenuButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Control control)
        {
            return;
        }

        if (control.DataContext is ChatMessage msg && MessageContextMenuCard is not null)
        {
            vm.PrepareMessageContextMenu(msg);
            ShowOverlayContextMenu(MessageContextMenuCard, 236, 420, control, null);
        }
    }

    private async void QuickHoverReaction_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Button btn)
        {
            return;
        }

        var emoji = btn.Tag as string;
        if (!string.IsNullOrWhiteSpace(emoji) && btn.DataContext is ChatMessage msg)
        {
            await vm.ToggleReactionOnMessageAsync(msg, emoji);
        }
    }

    private async void ReactionBadge_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Control { DataContext: MessageReactionItem item })
        {
            return;
        }

        await vm.ClickReactionBadgeCommand.ExecuteAsync(item);
    }

    private void HoverReplyMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Control { DataContext: ChatMessage msg })
        {
            return;
        }

        vm.StartReplyMessageCommand.Execute(msg);
        FocusChatComposer();
    }

    private void HoverEditMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Control { DataContext: ChatMessage msg })
        {
            return;
        }

        vm.StartEditMessageCommand.Execute(msg);
        FocusChatComposer();
    }

    private void UserItem_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Control control)
        {
            return;
        }

        string? username = null;
        RoomMember? member = null;

        if (control.DataContext is RoomMember rm)
        {
            username = rm.Username;
            member = rm;
        }
        else if (control.DataContext is FriendItem friendItem)
        {
            username = friendItem.Username;
        }
        else if (control is Button { CommandParameter: FriendItem paramFriend })
        {
            username = paramFriend.Username;
        }
        else if (control.DataContext is StageTile tile)
        {
            username = tile.Username;
        }
        else if (control is Button { CommandParameter: StageTile paramTile })
        {
            username = paramTile.Username;
        }
        else if (control.Tag is string tagUser && !string.IsNullOrWhiteSpace(tagUser))
        {
            username = tagUser;
        }

        if (!string.IsNullOrWhiteSpace(username) && UserContextMenuCard is not null)
        {
            e.Handled = true;
            vm.PrepareUserContextMenu(username, member);
            ShowOverlayContextMenu(UserContextMenuCard, 262, 500, control, e);
        }
    }

    private void CloseContextFlyout_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
    }

    private void ToggleContextReactionPicker_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.ToggleContextReactionPickerCommand.Execute(null);
        }
    }

    private async void ReactMessageQuick_Click(object? sender, RoutedEventArgs e)
    {
        var emoji = (sender as Button)?.Tag as string;
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm && !string.IsNullOrWhiteSpace(emoji))
        {
            await vm.ReactToContextMessageCommand.ExecuteAsync(emoji);
        }
    }

    private void EditContextMessage_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.StartEditContextMessageCommand.Execute(null);
            FocusChatComposer();
        }
    }

    private void ReplyContextMessage_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.StartReplyContextMessageCommand.Execute(null);
            FocusChatComposer();
        }
    }

    private void ForwardContextMessage_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.StartForwardContextMessageCommand.Execute(null);
        }
    }

    private async void CreateTopicContextMessage_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            await vm.CreateTopicFromContextMessageCommand.ExecuteAsync(null);
        }
    }

    private async void TogglePinContextMessage_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            await vm.TogglePinContextMessageCommand.ExecuteAsync(null);
        }
    }

    private void ToggleBookmarkContextMessage_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.ToggleBookmarkContextMessageCommand.Execute(null);
        }
    }

    private void CreateReminderContextMessage_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.CreateReminderFromContextMessageCommand.Execute(null);
        }
    }

    private void MarkUnreadContextMessage_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.MarkContextMessageUnreadCommand.Execute(null);
        }
    }

    private void SpeakContextMessage_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.SpeakContextMessageCommand.Execute(null);
        }
    }

    private async void DeleteContextMessage_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            await vm.DeleteContextMessageCommand.ExecuteAsync(null);
        }
    }

    private async void UnpinMessageButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is Control { DataContext: ChatMessage msg })
        {
            await vm.UnpinMessageCommand.ExecuteAsync(msg);
        }
    }

    private async void ForwardToChannelButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is Control { DataContext: TextChannelItem ch })
        {
            await vm.ForwardToTextChannelCommand.ExecuteAsync(ch);
        }
    }

    private async void ForwardToFriendButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is Control { DataContext: FriendItem friend })
        {
            await vm.ForwardToFriendCommand.ExecuteAsync(friend);
        }
    }

    private void ContextUserMarkRead_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.ContextUserMarkReadCommand.Execute(null);
        }
    }

    private void ContextUserTogglePinDm_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.ContextUserTogglePinDmCommand.Execute(null);
        }
    }

    private void ContextUserToggleFavorite_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.ContextUserToggleFavoriteCommand.Execute(null);
        }
    }

    private void ContextUserToggleNickname_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.ContextUserToggleNicknameCommand.Execute(null);
        }
    }

    private void ContextUserCloseDm_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.ContextUserCloseDmCommand.Execute(null);
        }
    }

    private void ContextUserShowVerificationCode_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.ContextUserShowVerificationCodeCommand.Execute(null);
        }
    }

    private void ContextUserMuteNotifications_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.ContextUserMuteNotificationsCommand.Execute(null);
        }
    }

    private void ContextUserOpenPopout_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.ContextUserOpenPopoutCommand.Execute(null);
        }
    }

    private void ContextUserViewProfile_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.ContextUserViewProfileCommand.Execute(null);
        }
    }

    private void ContextUserMention_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.ContextUserMentionCommand.Execute(null);
            FocusChatComposer();
        }
    }

    private void ContextUserMessage_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.ContextUserMessageCommand.Execute(null);
            FocusChatComposer();
        }
    }

    private async void ContextUserStartCall_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            await vm.ContextUserStartCallCommand.ExecuteAsync(null);
        }
    }

    private void ContextUserToggleNote_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.ContextUserToggleNoteCommand.Execute(null);
        }
    }

    private async void ContextUserInviteToServer_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            await vm.ContextUserInviteToServerCommand.ExecuteAsync(null);
        }
    }

    private async void ContextUserAddFriend_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            await vm.ContextUserAddFriendCommand.ExecuteAsync(null);
        }
    }

    private void ContextUserIgnore_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            vm.ContextUserIgnoreCommand.Execute(null);
        }
    }

    private async void ContextUserBlock_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            await vm.ContextUserBlockCommand.ExecuteAsync(null);
        }
    }

    private async void ContextUserToggleRole_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            await vm.ContextUserToggleRoleCommand.ExecuteAsync(null);
        }
    }

    private async void ContextUserKick_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
        if (DataContext is MainViewModel vm)
        {
            await vm.ContextUserKickCommand.ExecuteAsync(null);
        }
    }

    private async void CopyContextMessageText_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel { ContextMenuMessage: not null } vm && Clipboard is not null)
        {
            await Clipboard.SetTextAsync(vm.ContextMenuMessage.Content ?? "");
        }
        HideAllContextFlyouts();
    }

    private async void CopyContextMessageLink_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel { ContextMenuMessage: not null } vm && Clipboard is not null)
        {
            var link = $"https://corvus-v51b.onrender.com/channels/{vm.CurrentServerId}/{vm.ActiveTextChannel}/{vm.ContextMenuMessage.MessageId}";
            await Clipboard.SetTextAsync(link);
        }
        HideAllContextFlyouts();
    }

    private async void CopyContextMessageId_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel { ContextMenuMessage: not null } vm && Clipboard is not null)
        {
            await Clipboard.SetTextAsync(vm.ContextMenuMessage.MessageId);
        }
        HideAllContextFlyouts();
    }

    private async void CopyContextUserId_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && Clipboard is not null)
        {
            await Clipboard.SetTextAsync(vm.GetContextUserUniqueId());
        }
        HideAllContextFlyouts();
    }

    private async void CopyContextChannelId_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && Clipboard is not null)
        {
            await Clipboard.SetTextAsync(vm.GetContextChannelUniqueId());
        }
        HideAllContextFlyouts();
    }
}
