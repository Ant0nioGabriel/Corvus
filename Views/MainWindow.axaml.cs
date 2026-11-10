using System;
using System.ComponentModel;
using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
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
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundViewModel is null)
        {
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.IsStreamFullscreen))
        {
            if (_boundViewModel.IsStreamFullscreen)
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
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is MainViewModel { IsStreamFullscreen: true } vm)
        {
            vm.IsStreamFullscreen = false;
            e.Handled = true;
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
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            e.Handled = true;
            _ = vm.SendChatMessageCommand.ExecuteAsync(null);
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
}
