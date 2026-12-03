using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Corvus.Models;
using Corvus.Video;

namespace Corvus.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty]
    private bool _isStreamFullscreen;

    [ObservableProperty]
    private bool _isStreamFloating;

    [ObservableProperty]
    private Bitmap? _remoteScreenFrame;

    [ObservableProperty]
    private bool _isSomeoneStreamingInChannel;

    [ObservableProperty]
    private bool _showWatchStreamInvite;

    [ObservableProperty]
    private bool _isWatchingRemoteStream;

    [ObservableProperty]
    private string _remoteStreamerLabel = "Transmissão ao vivo disponível na sala";

    [ObservableProperty]
    private bool _isRemoteStreamMuted;

    [ObservableProperty]
    private string _remoteStreamMuteButtonText = "🔊";

    [ObservableProperty]
    private string _remoteStreamMuteBackground = "#232428";

    private double _remoteStreamVolumePercent = 100.0;

    public double RemoteStreamVolumePercent
    {
        get => _remoteStreamVolumePercent;
        set
        {
            var clamped = Math.Clamp(value, 0.0, 200.0);
            if (SetProperty(ref _remoteStreamVolumePercent, clamped))
            {
                _streamAudioService.ViewerVolume = (float)(clamped / 100.0);
                if (clamped > 0.5 && IsRemoteStreamMuted)
                {
                    IsRemoteStreamMuted = false;
                    _streamAudioService.ViewerMuted = false;
                    RemoteStreamMuteButtonText = "🔊 Som ativo";
                    RemoteStreamMuteBackground = "#232428";
                }
                OnPropertyChanged(nameof(IsRemoteStreamAudioSilenced));
                OnPropertyChanged(nameof(StreamVolumeIconFill));
            }
        }
    }

    public bool IsRemoteStreamAudioSilenced => IsRemoteStreamMuted || RemoteStreamVolumePercent <= 0.5;
    public string StreamVolumeIconFill => IsRemoteStreamAudioSilenced ? "#ef4444" : "#d4d4d8";

    partial void OnIsRemoteStreamMutedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsRemoteStreamAudioSilenced));
        OnPropertyChanged(nameof(StreamVolumeIconFill));
    }

    public ObservableCollection<ScreenResolutionOption> ResolutionOptions { get; } = new()
    {
        new ScreenResolutionOption("720p", 1280, 720),
        new ScreenResolutionOption("1080p", 1920, 1080),
        new ScreenResolutionOption("1440p", 2560, 1440),
        new ScreenResolutionOption("Fonte (Nativa)", 0, 0)
    };

    public ObservableCollection<int> FpsOptions { get; } = new()
    {
        15,
        30,
        60,
        120
    };

    public ObservableCollection<ScreenCaptureSource> AvailableCaptureSources { get; } = new();

    private ScreenCaptureSource? _selectedCaptureSource;
    private ScreenResolutionOption _selectedResolution = null!;
    private int _selectedFps = 30;
    private bool _showingAppsTab = true;
    private bool _suppressConfigRestart;
    private string _screenShareStatusText = "Captura de tela desativada.";

    public ScreenResolutionOption SelectedResolution
    {
        get => _selectedResolution;
        set
        {
            if (SetProperty(ref _selectedResolution, value))
            {
                UpdateStreamPresetSummary();
                if (!_suppressConfigRestart && IsScreenSharing)
                {
                    _ = RestartScreenShareForConfigChangeAsync();
                }
            }
        }
    }

    public int SelectedFps
    {
        get => _selectedFps;
        set
        {
            if (SetProperty(ref _selectedFps, value))
            {
                UpdateStreamPresetSummary();
                if (!_suppressConfigRestart && IsScreenSharing)
                {
                    _ = RestartScreenShareForConfigChangeAsync();
                }
            }
        }
    }

    [ObservableProperty]
    private WriteableBitmap? _currentScreenFrame;

    [ObservableProperty]
    private bool _isScreenSharing;

    [ObservableProperty]
    private bool _isScreenSharePanelVisible;

    [ObservableProperty]
    private bool _isStreamSettingsPopupOpen;

    [ObservableProperty]
    private bool _isGamesPreset = true;

    [ObservableProperty]
    private bool _isClearTextPreset;

    [ObservableProperty]
    private bool _isCustomStreamPreset;

    private bool _muteStreamAudio;

    public bool MuteStreamAudio
    {
        get => _muteStreamAudio;
        set
        {
            if (SetProperty(ref _muteStreamAudio, value))
            {
                _streamAudioService.MuteOutgoingStreamAudio = value;
            }
        }
    }

    [ObservableProperty]
    private string _appsTabBackground = "#24070a";

    [ObservableProperty]
    private string _screensTabBackground = "Transparent";

    [ObservableProperty]
    private string _sdButtonBackground = "#24070a";

    [ObservableProperty]
    private string _hdButtonBackground = "Transparent";

    [ObservableProperty]
    private string _streamPresetTitle = "Jogos";

    [ObservableProperty]
    private string _streamPresetSubtitle = "Vídeo mais suave  •  720p  •  30fps";

    [ObservableProperty]
    private string _screenShareBackground = "#121214";

    [ObservableProperty]
    private string _screenShareForeground = "#a1a1aa";

    [ObservableProperty]
    private string _screenShareButtonText = "🖥️ Iniciar transmissão";

    [ObservableProperty]
    private string _screenShareBadgeText = "CAPTURA LOCAL";

    public string ScreenShareStatusText
    {
        get => _screenShareStatusText;
        set => SetProperty(ref _screenShareStatusText, value);
    }

    public bool HasActiveStream => IsWatchingRemoteStream || IsScreenSharing;
    public IImage? ActiveStreamFrame => IsWatchingRemoteStream ? RemoteScreenFrame : CurrentScreenFrame;
    public string ActiveStreamTitle => IsWatchingRemoteStream ? RemoteStreamerLabel : ScreenShareBadgeText;

    private void NotifyActiveStreamStateChanged()
    {
        OnPropertyChanged(nameof(HasActiveStream));
        OnPropertyChanged(nameof(ActiveStreamFrame));
        OnPropertyChanged(nameof(ActiveStreamTitle));
        NotifyStageControlsChanged();
        RebuildStageTiles();

        if (HasActiveStream)
        {
            NoteUserCallActivity();
        }
        else
        {
            IsStreamFullscreen = false;
            IsStreamFloating = false;
        }
    }

    partial void OnRemoteScreenFrameChanged(Bitmap? value) => OnPropertyChanged(nameof(ActiveStreamFrame));
    partial void OnCurrentScreenFrameChanged(WriteableBitmap? value) => OnPropertyChanged(nameof(ActiveStreamFrame));
    partial void OnIsWatchingRemoteStreamChanged(bool value) => NotifyActiveStreamStateChanged();
    partial void OnIsScreenSharingChanged(bool value) => NotifyActiveStreamStateChanged();
    partial void OnRemoteStreamerLabelChanged(string value) => OnPropertyChanged(nameof(ActiveStreamTitle));
    partial void OnScreenShareBadgeTextChanged(string value) => OnPropertyChanged(nameof(ActiveStreamTitle));

    [RelayCommand]
    private void ToggleStreamFullscreen()
    {
        if (!HasActiveStream)
        {
            return;
        }

        IsStreamFullscreen = !IsStreamFullscreen;
        if (IsStreamFullscreen)
        {
            IsStreamFloating = false;
        }
    }

    [RelayCommand]
    private void ExitStreamFullscreen() => IsStreamFullscreen = false;

    [RelayCommand]
    private void ToggleStreamFloating()
    {
        if (!HasActiveStream)
        {
            return;
        }

        IsStreamFloating = !IsStreamFloating;
        if (IsStreamFloating)
        {
            IsStreamFullscreen = false;
        }
    }

    [RelayCommand]
    private void CloseStreamFloating() => IsStreamFloating = false;

    [RelayCommand]
    private async Task WatchRemoteStream()
    {
        if (IsScreenSharing)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_remoteStreamerName))
        {
            _remoteStreamerName = ActiveVoiceChannelMembers
                .FirstOrDefault(m => !m.Username.Equals(Username, StringComparison.OrdinalIgnoreCase) && m.IsStreaming)
                ?.Username;
        }

        IsWatchingRemoteStream = true;
        ShowWatchStreamInvite = false;
        await _networkClient.SetWatchingStreamAsync(true, _remoteStreamerName);
    }

    [RelayCommand]
    private async Task WatchMemberStream(RoomMember? member)
    {
        if (member is null || !member.IsStreaming || IsScreenSharing)
        {
            return;
        }

        if (!string.Equals(_remoteStreamerName, member.Username, StringComparison.OrdinalIgnoreCase))
        {
            var oldFrame = RemoteScreenFrame;
            RemoteScreenFrame = null;
            DisposeBitmapDeferred(oldFrame);
            _streamAudioService.StopViewerPlayback();
        }

        _remoteStreamerName = member.Username;
        _focusedStageTileId = $"s:{member.Username}";
        await WatchRemoteStream();
        RebuildStageTiles();
    }

    [RelayCommand]
    private async Task StopWatchingRemoteStream()
    {
        IsWatchingRemoteStream = false;
        _remoteStreamerName = null;
        var oldFrame = RemoteScreenFrame;
        RemoteScreenFrame = null;
        DisposeBitmapDeferred(oldFrame);
        _streamAudioService.StopViewerPlayback();
        ShowWatchStreamInvite = IsSomeoneStreamingInChannel && !IsScreenSharing;
        await _networkClient.SetWatchingStreamAsync(false, null);
    }

    [RelayCommand]
    private void ToggleRemoteStreamMute()
    {
        IsRemoteStreamMuted = !IsRemoteStreamMuted;
        _streamAudioService.ViewerMuted = IsRemoteStreamMuted;

        if (IsRemoteStreamMuted)
        {
            RemoteStreamMuteButtonText = "🔇 Mutado";
            RemoteStreamMuteBackground = "#3b1419";
        }
        else
        {
            RemoteStreamMuteButtonText = "🔊 Som ativo";
            RemoteStreamMuteBackground = "#232428";
        }
    }

    private void OnRemoteFrameReceived(Bitmap frame)
    {
        if (!IsWatchingRemoteStream)
        {
            DisposeBitmapDeferred(frame);
            return;
        }

        var previous = RemoteScreenFrame;
        RemoteScreenFrame = frame;
        DisposeBitmapDeferred(previous);
    }

    private void OnRemoteAudioReceived(byte[] data, int offset, int count)
    {
        if (!IsWatchingRemoteStream || IsDeafened)
        {
            return;
        }

        _streamAudioService.PlayReceivedAudioPacket(data, offset, count);
    }

    [RelayCommand]
    private void SelectApplicationsTab()
    {
        _showingAppsTab = true;
        AppsTabBackground = "#24070a";
        ScreensTabBackground = "Transparent";
        RefreshCaptureSources();
    }

    [RelayCommand]
    private void SelectScreensTab()
    {
        _showingAppsTab = false;
        AppsTabBackground = "Transparent";
        ScreensTabBackground = "#24070a";
        RefreshCaptureSources();
    }

    [RelayCommand]
    private void RefreshCaptureSources()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        AvailableCaptureSources.Clear();
        var sources = _showingAppsTab
            ? WindowEnumerationService.GetWindowSources()
            : WindowEnumerationService.GetScreenSources();

        foreach (var source in sources)
        {
            AvailableCaptureSources.Add(source);
        }
    }

    [RelayCommand]
    private void ToggleStreamSettingsPopup()
    {
        IsStreamSettingsPopupOpen = !IsStreamSettingsPopupOpen;
    }

    [RelayCommand]
    private void SelectGamesPreset()
    {
        _suppressConfigRestart = true;
        try
        {
            IsGamesPreset = true;
            IsClearTextPreset = false;
            IsCustomStreamPreset = false;
            StreamPresetTitle = "Jogos";
            SelectedResolution = ResolutionOptions[0]; // 720p
            SelectedFps = 30;
            SdButtonBackground = "#24070a";
            HdButtonBackground = "Transparent";
            UpdateStreamPresetSummary();
        }
        finally
        {
            _suppressConfigRestart = false;
        }

        if (_screenShareService.IsSharing)
        {
            _ = RestartScreenShareForConfigChangeAsync();
        }
    }

    [RelayCommand]
    private void SelectClearTextPreset()
    {
        _suppressConfigRestart = true;
        try
        {
            IsGamesPreset = false;
            IsClearTextPreset = true;
            IsCustomStreamPreset = false;
            StreamPresetTitle = "Compartilhamento de tela";
            SelectedResolution = ResolutionOptions[3]; // Fonte (Nativa)
            SelectedFps = 15;
            SdButtonBackground = "Transparent";
            HdButtonBackground = "#24070a";
            UpdateStreamPresetSummary();
        }
        finally
        {
            _suppressConfigRestart = false;
        }

        if (_screenShareService.IsSharing)
        {
            _ = RestartScreenShareForConfigChangeAsync();
        }
    }

    [RelayCommand]
    private void SelectCustomPreset()
    {
        IsGamesPreset = false;
        IsClearTextPreset = false;
        IsCustomStreamPreset = true;
        StreamPresetTitle = "Personalizada";
        UpdateStreamPresetSummary();
    }

    [RelayCommand]
    private void SelectSdPreset() => SelectGamesPreset();

    [RelayCommand]
    private void SelectHdPreset()
    {
        _suppressConfigRestart = true;
        try
        {
            IsGamesPreset = false;
            IsClearTextPreset = false;
            IsCustomStreamPreset = true;
            StreamPresetTitle = "Personalizada (HD)";
            SelectedResolution = ResolutionOptions[1]; // 1080p
            SelectedFps = 60;
            SdButtonBackground = "Transparent";
            HdButtonBackground = "#24070a";
            UpdateStreamPresetSummary();
        }
        finally
        {
            _suppressConfigRestart = false;
        }

        if (_screenShareService.IsSharing)
        {
            _ = RestartScreenShareForConfigChangeAsync();
        }
    }

    private void UpdateStreamPresetSummary()
    {
        var resLabel = _selectedResolution?.DisplayName ?? "720p";
        var modeDesc = IsGamesPreset
            ? "Vídeo mais suave"
            : IsClearTextPreset
                ? "Texto mais claro"
                : "Configuração manual";

        StreamPresetSubtitle = $"{modeDesc}  •  {resLabel}  •  {_selectedFps}fps";
    }

    [RelayCommand]
    private void SelectCaptureSource(ScreenCaptureSource? source)
    {
        if (source is null)
        {
            return;
        }

        if (!IsInVoiceCall)
        {
            IsScreenSharePanelVisible = false;
            ScreenShareStatusText = "Você precisa estar em um canal de voz para transmitir.";
            return;
        }

        _selectedCaptureSource = source;
        IsStreamSettingsPopupOpen = false;
        IsScreenSharePanelVisible = false;
        StartScreenShareInternal();
    }

    [RelayCommand]
    private async Task ChangeCaptureSource()
    {
        if (_screenShareService.IsSharing)
        {
            await _screenShareService.StopAsync();
        }

        _streamAudioService.StopLoopbackCapture();
        IsScreenSharing = false;
        IsStreamSettingsPopupOpen = false;
        CurrentScreenFrame = null;
        ScreenShareBackground = "#121214";
        ScreenShareForeground = "#a1a1aa";
        ScreenShareButtonText = "🖥️ Iniciar transmissão";
        _ = _networkClient.SetStreamingStatusAsync(false);
        RefreshCaptureSources();
        IsScreenSharePanelVisible = true;
    }

    [RelayCommand]
    private async Task OpenOrStopScreenShare()
    {
        if (_screenShareService.IsSharing)
        {
            await ToggleScreenShare();
            return;
        }

        if (!IsInVoiceCall)
        {
            ScreenShareStatusText = "Você precisa estar em um canal de voz para compartilhar sua tela.";
            ServerConnectionStatus = "Entre em uma chamada ou canal de voz para transmitir a tela.";
            return;
        }

        IsScreenSharePanelVisible = !IsScreenSharePanelVisible;
        IsStreamSettingsPopupOpen = false;
        if (IsScreenSharePanelVisible)
        {
            RefreshCaptureSources();
            ScreenShareStatusText = "Selecione um aplicativo ou tela para transmitir.";
        }
    }

    [RelayCommand]
    private async Task ToggleScreenShare()
    {
        if (_isRestartingScreenShare)
        {
            return;
        }

        if (!_screenShareService.IsSharing && !IsInVoiceCall)
        {
            ScreenShareStatusText = "Você precisa estar em um canal de voz para transmitir.";
            ServerConnectionStatus = "Entre em uma chamada ou canal de voz para transmitir a tela.";
            return;
        }

        try
        {
            if (_screenShareService.IsSharing)
            {
                await _screenShareService.StopAsync();
                _streamAudioService.StopLoopbackCapture();
                IsScreenSharing = false;
                IsScreenSharePanelVisible = false;
                IsStreamSettingsPopupOpen = false;
                CurrentScreenFrame = null;
                ScreenShareBackground = "#121214";
                ScreenShareForeground = "#a1a1aa";
                ScreenShareButtonText = "🖥️ Iniciar transmissão";
                ScreenShareStatusText = "Captura de tela desativada.";
                _ = _networkClient.SetStreamingStatusAsync(false);
            }
            else
            {
                _selectedCaptureSource ??= AvailableCaptureSources.FirstOrDefault();
                StartScreenShareInternal();
            }
        }
        catch (Exception exception)
        {
            _streamAudioService.StopLoopbackCapture();
            IsScreenSharing = false;
            CurrentScreenFrame = null;
            ScreenShareBackground = "#121214";
            ScreenShareForeground = "#ef4444";
            ScreenShareButtonText = "🖥️ Iniciar transmissão";
            ScreenShareStatusText = $"Falha na captura: {exception.Message}";
        }
    }

    private async Task RestartScreenShareForConfigChangeAsync()
    {
        if (_isRestartingScreenShare)
        {
            return;
        }

        _isRestartingScreenShare = true;
        try
        {
            await _screenShareService.StopAsync();
            StartScreenShareInternal();
        }
        catch (Exception exception)
        {
            _streamAudioService.StopLoopbackCapture();
            IsScreenSharing = false;
            CurrentScreenFrame = null;
            ScreenShareBackground = "#121214";
            ScreenShareForeground = "#ef4444";
            ScreenShareButtonText = "🖥️ Iniciar transmissão";
            ScreenShareStatusText = $"Falha ao aplicar configuração: {exception.Message}";
        }
        finally
        {
            _isRestartingScreenShare = false;
        }
    }

    private void StartScreenShareInternal()
    {
        if (IsWatchingRemoteStream)
        {
            _ = StopWatchingRemoteStream();
        }

        _screenShareService.Start(
            targetFps: SelectedFps,
            captureWidth: SelectedResolution.Width,
            captureHeight: SelectedResolution.Height,
            source: _selectedCaptureSource);

        _streamAudioService.StopLoopbackCapture();
        _streamAudioService.MuteOutgoingStreamAudio = MuteStreamAudio;
        var targetHwnd = _selectedCaptureSource?.Kind == Models.CaptureSourceKind.Window
            ? _selectedCaptureSource.WindowHandle
            : IntPtr.Zero;
        _streamAudioService.StartLoopbackCapture(targetHwnd);

        IsScreenSharing = true;
        ShowWatchStreamInvite = false;
        ScreenShareBackground = "#991b1b";
        ScreenShareForeground = "#ffffff";
        ScreenShareButtonText = "⏹️ Parar transmissão";
        var targetTitle = _selectedCaptureSource?.Title ?? "Tela Principal";
        ScreenShareBadgeText = $"AO VIVO • {targetTitle} • {SelectedFps} FPS";
        ScreenShareStatusText = $"Transmitindo: {targetTitle} ({SelectedResolution.DisplayName} @ {SelectedFps} FPS)";
        _ = _networkClient.SetStreamingStatusAsync(true);
    }

    private void OnScreenShareEnded()
    {
        if (_isRestartingScreenShare || !IsScreenSharing)
        {
            return;
        }

        _streamAudioService.StopLoopbackCapture();
        IsScreenSharing = false;
        CurrentScreenFrame = null;
        RefreshMediaButtonsForTheme();
        ScreenShareButtonText = "🖥️ Iniciar transmissão";
        ScreenShareStatusText = "Transmissão encerrada.";
        _ = _networkClient.SetStreamingStatusAsync(false);
    }

    private void OnScreenShareFailed(Exception exception)
    {
        _streamAudioService.StopLoopbackCapture();
        IsScreenSharing = false;
        CurrentScreenFrame = null;
        ScreenShareBackground = "#121214";
        ScreenShareForeground = "#ef4444";
        ScreenShareButtonText = "🖥️ Iniciar transmissão";
        ScreenShareStatusText = $"Falha na captura: {exception.Message}";
        _ = _networkClient.SetStreamingStatusAsync(false);
    }

    private void OnFrameCaptured(WriteableBitmap frame, ScreenFrameMetrics metrics)
    {
        CurrentScreenFrame = frame;
        var targetTitle = _selectedCaptureSource?.Title ?? "Tela";
        ScreenShareBadgeText =
            $"AO VIVO • {targetTitle} • {metrics.Width}x{metrics.Height} • {metrics.MeasuredFps:0.0} / {metrics.TargetFps} FPS";
    }
}
