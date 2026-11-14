using System;
using System.ComponentModel;
using System.IO;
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

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        KeyDown += OnWindowKeyDown;
        Closed += OnMainWindowClosed;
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
        if (e.Key == Key.Escape && DataContext is MainViewModel vm)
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

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        if (_floatingStreamWindow is not null)
        {
            var win = _floatingStreamWindow;
            _floatingStreamWindow = null;
            win.Close();
        }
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
        if (Resources.TryGetResource("MessageContextFlyout", ActualThemeVariant, out var msgFlyoutObj) &&
            msgFlyoutObj is Flyout msgFlyout)
        {
            msgFlyout.Hide();
        }

        if (Resources.TryGetResource("UserContextFlyout", ActualThemeVariant, out var userFlyoutObj) &&
            userFlyoutObj is Flyout userFlyout)
        {
            userFlyout.Hide();
        }
    }

    private void MessageItem_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Control control)
        {
            return;
        }

        if (control.DataContext is ChatMessage msg &&
            Resources.TryGetResource("MessageContextFlyout", ActualThemeVariant, out var flyoutObj) &&
            flyoutObj is Flyout flyout)
        {
            e.Handled = true;
            vm.PrepareMessageContextMenu(msg);
            flyout.ShowAt(control, showAtPointer: true);
        }
    }

    private void OpenMessageMenuButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Control control)
        {
            return;
        }

        if (control.DataContext is ChatMessage msg &&
            Resources.TryGetResource("MessageContextFlyout", ActualThemeVariant, out var flyoutObj) &&
            flyoutObj is Flyout flyout)
        {
            vm.PrepareMessageContextMenu(msg);
            flyout.ShowAt(control, showAtPointer: false);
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
        else if (control.DataContext is StageTile tile)
        {
            username = tile.Username;
        }
        else if (control is Button { CommandParameter: StageTile paramTile })
        {
            username = paramTile.Username;
        }

        if (!string.IsNullOrWhiteSpace(username) &&
            Resources.TryGetResource("UserContextFlyout", ActualThemeVariant, out var flyoutObj) &&
            flyoutObj is Flyout flyout)
        {
            e.Handled = true;
            vm.PrepareUserContextMenu(username, member);
            flyout.ShowAt(control, showAtPointer: true);
        }
    }

    private void CloseContextFlyout_Click(object? sender, RoutedEventArgs e)
    {
        HideAllContextFlyouts();
    }

    private void ReactMessageQuick_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is Button btn && btn.Tag is string emoji)
        {
            vm.ReactToContextMessageCommand.Execute(emoji);
        }
        HideAllContextFlyouts();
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
}
