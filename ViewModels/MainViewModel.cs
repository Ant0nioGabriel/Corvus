using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Media.Imaging;
using Corvus.Audio;
using Corvus.Models;
using Corvus.Network;
using Corvus.Services;
using Corvus.Video;

namespace Corvus.ViewModels;



public partial class MainViewModel : ViewModelBase, IDisposable
{
    private readonly SoundEffectsService _sfx = new();

    private static readonly IBrush ActiveChannelBrush = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
        GradientStops = new GradientStops
        {
            new GradientStop(Color.Parse("#1d1522"), 0.0),
            new GradientStop(Color.Parse("#521627"), 0.45),
            new GradientStop(Color.Parse("#9e243b"), 1.0)
        }
    };

    private static readonly IBrush InactiveChannelBrush = Brushes.Transparent;

    private readonly AudioMonitorService _audioMonitorService = new();
    private readonly StreamAudioService _streamAudioService = new();
    private readonly VoiceChatService _voiceChatService = new();
    private readonly VoiceNoteService _voiceNoteService = new();
    private readonly CameraCaptureService _cameraService = new();
    private readonly ScreenShareService _screenShareService = new();
    private readonly CorvusNetworkClient _networkClient = new();
    private bool _isRestartingScreenShare;
    private CancellationTokenSource? _directCallTimeout;
    private string? _directCallId;
    private string? _directCallPeer;
    private readonly HashSet<string> _cancelledDirectCallIds = new(StringComparer.Ordinal);
    private string _activeChannelName = "Catacumba Geral";
    private string? _joinSoundChannel;
    private HashSet<string> _joinSoundMembers = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<RoomMember> CatacumbaMembers { get; } = new();
    public ObservableCollection<RoomMember> CriptaMembers { get; } = new();
    public ObservableCollection<RoomMember> AllServerMembers { get; } = new();
    public ObservableCollection<RoomMember> ActiveVoiceChannelMembers { get; } = new();
    public ObservableCollection<VoiceChannelGroup> CustomChannels { get; } = new();
    public ObservableCollection<ServerNode> Servers { get; } = new();
    public ObservableCollection<ChatMessage> ChatMessages { get; } = new();
    public ObservableCollection<FriendItem> FriendsList { get; } = new()
    {
        new FriendItem("Noctis", "Jogando Minecraft", true, "Amigo"),
        new FriendItem("Vesper", "Disponível nas Sombras", true, "Amigo")
    };

    [ObservableProperty]
    private bool _hasJoinedPrimaryServer;

    [ObservableProperty]
    private bool _isVoiceChannelStageVisible;

    [ObservableProperty]
    private string _voiceInviteButtonText = "Convidar para voz";

    [ObservableProperty]
    private bool _isFriendsViewVisible = true;

    [ObservableProperty]
    private bool _isMembersSidebarOpen = true;

    [ObservableProperty]
    private string _newFriendUsername = "";

    [ObservableProperty]
    private string? _activeDmTargetUser;

    public bool IsDirectMessageActive => !string.IsNullOrWhiteSpace(ActiveDmTargetUser);

    public bool IsDirectMessageContext => IsFriendsViewVisible || IsDirectMessageActive;

    public bool IsServerChannelContext => !IsDirectMessageContext;

    public bool ShowServerMembersSidebar => IsServerChannelContext && IsMembersSidebarOpen && !IsVoiceChannelStageVisible;

    public bool ShowChatFeedAndComposer => !IsFriendsViewVisible && !IsVoiceChannelStageVisible;

    public string ChannelTopicText => IsVoiceChannelStageVisible
        ? $"Canal de voz ativo em {CurrentServerName}"
        : $"Este é um bom lugar para conversar em #{ActiveTextChannel}";

    public string SearchPlaceholderText => IsDirectMessageActive
        ? $"Buscar {ActiveDmTargetUser}"
        : (IsFriendsViewVisible ? "Buscar amigos" : $"Buscar {CurrentServerName}");

    public string ChatWelcomeTitle => IsDirectMessageActive
        ? (ActiveDmTargetUser ?? "")
        : $"Bem-vindo(a) a #{ChatHeaderTitle}!";

    public string ChatWelcomeSubtitle => IsDirectMessageActive
        ? $"Este é o começo do seu histórico de mensagens diretas com {ActiveDmTargetUser}."
        : $"Este é o início do canal #{ChatHeaderTitle} no servidor {CurrentServerName}.";

    private void NotifyHeaderAndSidebarStateChanged()
    {
        OnPropertyChanged(nameof(IsDirectMessageActive));
        OnPropertyChanged(nameof(IsDirectMessageContext));
        OnPropertyChanged(nameof(IsServerChannelContext));
        OnPropertyChanged(nameof(ShowServerMembersSidebar));
        OnPropertyChanged(nameof(ShowChatFeedAndComposer));
        OnPropertyChanged(nameof(ChannelTopicText));
        OnPropertyChanged(nameof(SearchPlaceholderText));
        OnPropertyChanged(nameof(ChatWelcomeTitle));
        OnPropertyChanged(nameof(ChatWelcomeSubtitle));
    }

    partial void OnIsVoiceChannelStageVisibleChanged(bool value)
    {
        NotifyHeaderAndSidebarStateChanged();
        OnPropertyChanged(nameof(VoiceStageColumn));
        OnPropertyChanged(nameof(VoiceStageColumnSpan));
        if (!value)
        {
            IsVoiceStageMenuOpen = false;
        }
    }

    partial void OnActiveDmTargetUserChanged(string? value)
    {
        NotifyHeaderAndSidebarStateChanged();
    }

    partial void OnIsFriendsViewVisibleChanged(bool value)
    {
        NotifyHeaderAndSidebarStateChanged();
    }

    partial void OnIsMembersSidebarOpenChanged(bool value)
    {
        NotifyHeaderAndSidebarStateChanged();
    }

    partial void OnActiveTextChannelChanged(string value)
    {
        NotifyHeaderAndSidebarStateChanged();
    }

    partial void OnCurrentServerNameChanged(string value)
    {
        NotifyHeaderAndSidebarStateChanged();
    }

    partial void OnChatHeaderTitleChanged(string value)
    {
        NotifyHeaderAndSidebarStateChanged();
    }

    [RelayCommand]
    private void ToggleMembersSidebar()
    {
        IsMembersSidebarOpen = !IsMembersSidebarOpen;
    }

    [ObservableProperty]
    private bool _isDirectCallOverlayVisible;

    [ObservableProperty]
    private bool _isIncomingDirectCall;

    [ObservableProperty]
    private bool _isInDirectCall;

    [ObservableProperty]
    private string _directCallStatusText = "";

    public bool IsDirectCallStageVisible => IsDirectCallOverlayVisible || IsInDirectCall;

    public string DirectCallPeerName => _directCallPeer ?? ActiveDmTargetUser ?? "Amigo";

    partial void OnIsDirectCallOverlayVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(IsDirectCallStageVisible));
        OnPropertyChanged(nameof(DirectCallPeerName));
    }

    partial void OnIsInDirectCallChanged(bool value)
    {
        OnPropertyChanged(nameof(IsDirectCallStageVisible));
        OnPropertyChanged(nameof(DirectCallPeerName));
    }

    [ObservableProperty]
    private bool _isStreamFullscreen;

    [ObservableProperty]
    private bool _isStreamFloating;

    public bool HasActiveStream => IsWatchingRemoteStream || IsScreenSharing;

    public IImage? ActiveStreamFrame => IsWatchingRemoteStream ? RemoteScreenFrame : CurrentScreenFrame;

    public string ActiveStreamTitle => IsWatchingRemoteStream ? RemoteStreamerLabel : ScreenShareBadgeText;

    private void NotifyActiveStreamStateChanged()
    {
        OnPropertyChanged(nameof(HasActiveStream));
        OnPropertyChanged(nameof(ActiveStreamFrame));
        OnPropertyChanged(nameof(ActiveStreamTitle));

        if (!HasActiveStream)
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
    private void ExitStreamFullscreen()
    {
        IsStreamFullscreen = false;
    }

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
    private void CloseStreamFloating()
    {
        IsStreamFloating = false;
    }

    [ObservableProperty]
    private bool _isCameraEnabled;

    [ObservableProperty]
    private WriteableBitmap? _currentCameraFrame;

    [ObservableProperty]
    private Bitmap? _remoteCameraFrame;

    [ObservableProperty]
    private bool _isRemoteCameraActive;

    [ObservableProperty]
    private string _customStatusText = "Disponível nas Sombras";

    [ObservableProperty]
    private Bitmap? _userAvatarBitmap;

    private string? _userAvatarBase64;

    public bool HasUserAvatar => UserAvatarBitmap is not null;

    partial void OnUserAvatarBitmapChanged(Bitmap? value)
    {
        OnPropertyChanged(nameof(HasUserAvatar));
    }

    public async Task SetUserAvatarAsync(byte[] imageBytes)
    {
        try
        {
            using var ms = new System.IO.MemoryStream(imageBytes);
            var bmp = new Bitmap(ms);
            var old = UserAvatarBitmap;
            UserAvatarBitmap = bmp;
            old?.Dispose();
            _userAvatarBase64 = Convert.ToBase64String(imageBytes);

            var settings = CorvusSettingsService.Load();
            settings.AvatarBase64 = _userAvatarBase64;
            settings.CustomStatus = CustomStatusText;
            CorvusSettingsService.Save(settings);

            if (_networkClient.IsConnected)
            {
                await _networkClient.UpdateProfileAsync(CustomStatusText, _userAvatarBase64);
            }
        }
        catch
        {
        }
    }

    [ObservableProperty]
    private string _cameraButtonBackground = "#121214";

    [ObservableProperty]
    private string _cameraButtonForeground = "#a1a1aa";

    [ObservableProperty]
    private bool _isRecordingVoiceNote;

    [ObservableProperty]
    private string _voiceNoteButtonText = "🎙️";

    [ObservableProperty]
    private string _voiceNoteButtonBackground = "#18080a";

    [ObservableProperty]
    private string _currentServerName = "CORVUS";

    [ObservableProperty]
    private string _onlineMembersHeader = "MEMBROS ONLINE — 0";

    [ObservableProperty]
    private string _activeTextChannel = "geral";

    [ObservableProperty]
    private string _chatPlaceholderText = "Enviar mensagem em #geral...";

    [ObservableProperty]
    private IBrush _geralTextChannelBackground = ActiveChannelBrush;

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
    private bool _isServerModalOpen;

    [ObservableProperty]
    private bool _isServerStep1;

    [ObservableProperty]
    private bool _isServerStep2;

    [ObservableProperty]
    private bool _isServerStep3;

    [ObservableProperty]
    private bool _isServerStepJoin;

    [ObservableProperty]
    private Bitmap? _newServerIconPreview;

    [ObservableProperty]
    private bool _hasNewServerIcon;

    [ObservableProperty]
    private bool _isAudioSettingsModalOpen;

    [ObservableProperty]
    private bool _isConnectedToServer;

    [ObservableProperty]
    private bool _isInVoiceCall;

    [ObservableProperty]
    private string _userStatusText = "Online";

    [ObservableProperty]
    private bool _isCurrentUserAdmin = true;

    [ObservableProperty]
    private string _currentUserRoleText = "👑 Mestre (Admin)";

    [ObservableProperty]
    private bool _isAddServerPopupOpen;

    [ObservableProperty]
    private string _newServerName = "";

    [ObservableProperty]
    private string _newServerAddress = CorvusUserSettings.DefaultCloudServer;

    [ObservableProperty]
    private bool _isCreateChannelBoxVisible;

    [ObservableProperty]
    private string _newChannelName = "";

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

    [ObservableProperty]
    private string _searchQuery = "";

    [ObservableProperty]
    private string _serverAddress = CorvusUserSettings.DefaultCloudServer;

    [ObservableProperty]
    private string _username = "Mestre";

    [ObservableProperty]
    private string _serverConnectionStatus = "Offline (Servidor desconectado)";

    [ObservableProperty]
    private string _connectButtonText = "🔗 Conectar";

    [ObservableProperty]
    private string _currentVoiceChannel = "Sem chamada";

    [ObservableProperty]
    private string _catacumbaChannelTitle = "🕯️ Catacumba Geral (0/4)";

    [ObservableProperty]
    private string _criptaChannelTitle = "🥀 Cripta dos Jogos (0/4)";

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
            }
        }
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

    public ScreenResolutionOption SelectedResolution
    {
        get => _selectedResolution;
        set
        {
            if (SetProperty(ref _selectedResolution, value))
            {
                UpdateStreamPresetSummary();
                if (IsScreenSharing)
                {
                    _ = RestartScreenShareForConfigChangeAsync();
                }
            }
        }
    }

    private int _selectedFps = 30;

    public int SelectedFps
    {
        get => _selectedFps;
        set
        {
            if (SetProperty(ref _selectedFps, value))
            {
                UpdateStreamPresetSummary();
                if (IsScreenSharing)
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

    private bool _showingAppsTab = true;
    private string _screenShareStatusText = "Captura de tela desativada.";

    public string ScreenShareStatusText
    {
        get => _screenShareStatusText;
        set => SetProperty(ref _screenShareStatusText, value);
    }

    public MainViewModel()
    {
        _selectedResolution = ResolutionOptions[0];
        _screenShareService.ShouldEncodeNetworkFrame = () => _networkClient.CanSendVideoFrame();
        _screenShareService.FrameCaptured += OnFrameCaptured;
        _screenShareService.EncodedJpegPacketReady += _networkClient.TrySendEncodedVideoPacket;
        _screenShareService.CaptureFailed += OnScreenShareFailed;

        _streamAudioService.AudioPacketCaptured += _networkClient.TrySendAudioPacket;
        _voiceChatService.VoicePacketCaptured += _networkClient.TrySendVoicePacket;
        _cameraService.FrameCaptured += frame => CurrentCameraFrame = frame;
        _cameraService.EncodedCameraPacketReady += _networkClient.TrySendCameraPacket;
        _voiceChatService.SpeakingStateChanged += isSpeaking =>
        {
            _ = _networkClient.SetSpeakingStatusAsync(isSpeaking);
        };
        _audioMonitorService.LevelMeasured += level =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                MicTestMeterWidth = Math.Clamp(level * 136.0, 0.0, 136.0);
            });
        };

        _networkClient.ServerMetadataUpdated += OnServerMetadataUpdated;
        _networkClient.ChatMessageReceived += msg => ChatMessages.Add(msg);
        _networkClient.RoomStateUpdated += OnRoomStateUpdated;
        _networkClient.RemoteScreenFrameReceived += OnRemoteFrameReceived;
        _networkClient.RemoteCameraFrameReceived += frame =>
        {
            var old = RemoteCameraFrame;
            RemoteCameraFrame = frame;
            IsRemoteCameraActive = true;
            old?.Dispose();
        };
        _networkClient.FriendsStateUpdated += friends =>
        {
            FriendsList.Clear();
            foreach (var f in friends)
            {
                FriendsList.Add(f);
            }
        };
        _networkClient.RemoteStreamAudioReceived += OnRemoteAudioReceived;
        _networkClient.RemoteVoiceReceived += OnRemoteVoiceReceived;
        _networkClient.DirectCallSignalReceived += HandleDirectCallSignal;
        _networkClient.ConnectionStatusChanged += status =>
        {
            ServerConnectionStatus = status;
            if (!_networkClient.IsConnected)
            {
                _sfx.StopDirectCallRinging();
                CancelDirectCallTimeout();
                if (IsInVoiceCall)
                {
                    _sfx.PlayLeaveCall();
                }

                _directCallId = null;
                _directCallPeer = null;
                IsDirectCallOverlayVisible = false;
                IsIncomingDirectCall = false;
                IsConnectedToServer = false;
                IsInVoiceCall = false;
                IsRemoteCameraActive = false;
                UserStatusText = "Online";
                ConnectButtonText = "🔗 Conectar";
                CurrentVoiceChannel = "Sem chamada";
                _voiceChatService.StopCapture();
                _voiceChatService.StopPlayback();
            }
        };

        var savedSettings = CorvusSettingsService.Load();
        Username = savedSettings.Username;
        UserEmail = savedSettings.Email ?? "";
        AuthEmailInput = UserEmail;
        AuthUsernameInput = Username;
        IsAuthScreenVisible = !savedSettings.IsAuthenticated || string.IsNullOrWhiteSpace(UserEmail);
        HasJoinedPrimaryServer = savedSettings.HasJoinedServer;
        if (!string.IsNullOrWhiteSpace(savedSettings.JoinedServerName))
        {
            CurrentServerName = savedSettings.JoinedServerName;
        }
        IsFriendsViewVisible = true;
        IsVoiceChannelStageVisible = false;
        ChatHeaderTitle = "Amigos";
        CurrentVoiceChannel = "Sem chamada";
        CustomStatusText = savedSettings.CustomStatus;
        _userAvatarBase64 = savedSettings.AvatarBase64;
        if (!string.IsNullOrWhiteSpace(_userAvatarBase64))
        {
            try
            {
                var bytes = Convert.FromBase64String(_userAvatarBase64);
                using var ms = new System.IO.MemoryStream(bytes);
                UserAvatarBitmap = new Bitmap(ms);
            }
            catch
            {
            }
        }
        ServerAddress = savedSettings.ServerAddress;
        IsNoiseSuppressionEnabled = savedSettings.IsNoiseSuppressionEnabled;
        AudioGain = savedSettings.AudioGain;
        ShowChatAttachmentButton = savedSettings.ShowChatAttachmentButton;
        ShowVoiceNoteButton = savedSettings.ShowVoiceNoteButton;
        ShowChatSendButton = savedSettings.ShowChatSendButton;
        ShowChatEmojiButton = savedSettings.ShowChatEmojiButton;
        IsChatComposerCompact = savedSettings.IsChatComposerCompact;
        SelectedThemeMode = string.IsNullOrWhiteSpace(savedSettings.ThemeMode) ? "Padrao" : savedSettings.ThemeMode;
        RefreshMediaButtonsForTheme();

        if (!IsAuthScreenVisible)
        {
            _ = AutoConnectOnStartupAsync();
        }
    }

    private async Task AutoConnectOnStartupAsync()
    {
        await Task.Delay(300);
        if (_networkClient.IsConnected)
        {
            return;
        }

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await ConnectToServerInternalAsync();
                return;
            }
            catch
            {
                if (ServerAddress.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
                    ServerAddress.StartsWith("127.0.0.1", StringComparison.OrdinalIgnoreCase))
                {
                    TryStartLocalServerInBackground();
                    await Task.Delay(1800);
                }
                else
                {
                    ServerConnectionStatus = $"Acordando servidor na nuvem (tentativa {attempt}/3)...";
                    await Task.Delay(2500);
                }
            }
        }
    }

    private static void TryStartLocalServerInBackground()
    {
        try
        {
            var baseDir = AppContext.BaseDirectory;
            var candidateExe = System.IO.Path.GetFullPath(
                System.IO.Path.Combine(baseDir, "..", "..", "..", "..", "Corvus.Server", "bin", "Debug", "net10.0", "Corvus.Server.exe"));

            if (System.IO.File.Exists(candidateExe))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = candidateExe,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                });
            }
        }
        catch
        {
        }
    }

    private async Task ConnectToServerInternalAsync()
    {
        ServerConnectionStatus = "Conectando...";
        ChatMessages.Clear();
        try
        {
            await _networkClient.ConnectAsync(ServerAddress, Username);
        }
        catch (SessionExpiredException)
        {
            // sem sessão válida (primeira vez após a atualização, ou token expirado): pede o login de novo
            ServerConnectionStatus = "Sessão expirada. Entre novamente.";
            AuthEmailInput = UserEmail;
            AuthUsernameInput = Username;
            AuthPasswordInput = "";
            AuthStatusBrush = "#ef4444";
            AuthStatusMessage = "Sua sessão expirou. Entre novamente com seu e-mail e senha.";
            IsRegisterMode = false;
            IsAuthScreenVisible = true;
            throw;
        }

        await _networkClient.LeaveVoiceCallAsync();
        await _networkClient.UpdateProfileAsync(CustomStatusText, _userAvatarBase64);
        IsConnectedToServer = true;
        IsInVoiceCall = false;
        UserStatusText = "Online";
        CurrentVoiceChannel = "Sem chamada";
        ConnectButtonText = "❌ Desconectar";
    }

    [RelayCommand]
    private async Task SaveProfileSettings()
    {
        CorvusSettingsService.Save(new CorvusUserSettings
        {
            Username = Username.Trim(),
            Email = UserEmail.Trim(),
            IsAuthenticated = !string.IsNullOrWhiteSpace(UserEmail),
            CustomStatus = CustomStatusText.Trim(),
            AvatarBase64 = _userAvatarBase64,
            ServerAddress = ServerAddress.Trim(),
            IsNoiseSuppressionEnabled = IsNoiseSuppressionEnabled,
            AudioGain = AudioGain,
            ShowChatAttachmentButton = ShowChatAttachmentButton,
            ShowVoiceNoteButton = ShowVoiceNoteButton,
            ShowChatSendButton = ShowChatSendButton,
            ShowChatEmojiButton = ShowChatEmojiButton,
            IsChatComposerCompact = IsChatComposerCompact,
            ThemeMode = SelectedThemeMode,
            HasJoinedServer = HasJoinedPrimaryServer,
            JoinedServerName = CurrentServerName
        });

        try
        {
            if (_networkClient.IsConnected)
            {
                await _networkClient.DisconnectAsync();
            }
            await ConnectToServerInternalAsync();
        }
        catch (Exception ex)
        {
            IsConnectedToServer = false;
            ServerConnectionStatus = $"Falha ao conectar: {ex.Message}";
        }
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

    public Avalonia.Thickness ChatComposerPadding => IsChatComposerCompact
        ? new Avalonia.Thickness(8, 4)
        : new Avalonia.Thickness(12, 7);

    partial void OnIsChatComposerCompactChanged(bool value)
    {
        OnPropertyChanged(nameof(ChatComposerPadding));
    }

    [RelayCommand]
    private async Task ToggleServerConnection()
    {
        try
        {
            if (_networkClient.IsConnected)
            {
                await StopWatchingRemoteStream();
                _voiceChatService.StopCapture();
                _voiceChatService.StopPlayback();
                if (IsInVoiceCall)
                {
                    _sfx.PlayLeaveCall();
                    IsInVoiceCall = false;
                }

                await _networkClient.DisconnectAsync();
                IsConnectedToServer = false;
                IsVoiceChannelStageVisible = false;
                UserStatusText = "Online";
                ConnectButtonText = "🔗 Conectar";
                CurrentVoiceChannel = "Sem chamada";
                ServerConnectionStatus = "Desconectado.";
                IsSomeoneStreamingInChannel = false;
                ShowWatchStreamInvite = false;
            }
            else
            {
                await ConnectToServerInternalAsync();
            }
        }
        catch (Exception ex)
        {
            IsConnectedToServer = false;
            IsInVoiceCall = false;
            IsVoiceChannelStageVisible = false;
            UserStatusText = "Online";
            ConnectButtonText = "🔗 Conectar";
            ServerConnectionStatus = $"Falha ao conectar: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task LeaveVoiceCall()
    {
        if (!_networkClient.IsConnected || !IsInVoiceCall)
        {
            return;
        }

        try
        {
            if (_directCallId is not null)
            {
                var callId = _directCallId;
                RememberCancelledDirectCall(callId);
                await _networkClient.EndDirectCallAsync(callId);
                _sfx.PlayLeaveCall();
                FinishDirectCallLocally();
                return;
            }

            await StopWatchingRemoteStream();
            if (IsScreenSharing)
            {
                await ToggleScreenShare();
            }

            _voiceChatService.StopCapture();
            _voiceChatService.StopPlayback();
            IsInVoiceCall = false;
            IsVoiceChannelStageVisible = false;
            ActiveVoiceChannelMembers.Clear();
            CurrentVoiceChannel = "Sem chamada";
            UserStatusText = "Online";
            IsSomeoneStreamingInChannel = false;
            ShowWatchStreamInvite = false;
            _sfx.PlayLeaveCall();
            await _networkClient.LeaveVoiceCallAsync();
        }
        catch (Exception ex)
        {
            ServerConnectionStatus = $"Falha ao sair da chamada: {ex.Message}";
        }
    }

    [RelayCommand]
    private void SelectGeralTextChannel()
    {
        SelectTextChannel("geral");
    }

    [RelayCommand]
    private void SelectMusgaTextChannel()
    {
        SelectTextChannel("musga");
    }

    [RelayCommand]
    private void SelectGemiTextChannel()
    {
        SelectTextChannel("gemi");
    }

    [RelayCommand]
    private void SelectMungaTextChannel()
    {
        SelectTextChannel("munga");
    }

    private void SelectTextChannel(string channel)
    {
        IsFriendsViewVisible = false;
        IsVoiceChannelStageVisible = false;
        ActiveDmTargetUser = null;
        ActiveTextChannel = channel;
        ChatHeaderTitle = channel;
        ChatPlaceholderText = $"Enviar mensagem em #{channel}...";

        GeralTextChannelBackground = channel == "geral" ? ActiveChannelBrush : InactiveChannelBrush;
        GeralTextChannelForeground = channel == "geral" ? "#ffffff" : "#9e94a8";
        MusgaTextChannelBackground = channel == "musga" ? ActiveChannelBrush : InactiveChannelBrush;
        MusgaTextChannelForeground = channel == "musga" ? "#ffffff" : "#9e94a8";
        GemiTextChannelBackground = channel == "gemi" ? ActiveChannelBrush : InactiveChannelBrush;
        GemiTextChannelForeground = channel == "gemi" ? "#ffffff" : "#9e94a8";
        MungaTextChannelBackground = channel == "munga" ? ActiveChannelBrush : InactiveChannelBrush;
        MungaTextChannelForeground = channel == "munga" ? "#ffffff" : "#9e94a8";
    }

    [ObservableProperty]
    private string _friendActionFeedbackText = "";

    [ObservableProperty]
    private bool _hasFriendActionFeedback;

    [ObservableProperty]
    private bool _isServerInviteModalOpen;

    private async Task ShowFriendFeedbackAsync(string text)
    {
        FriendActionFeedbackText = text;
        HasFriendActionFeedback = !string.IsNullOrWhiteSpace(text);
        await Task.Delay(3500);
        if (FriendActionFeedbackText == text)
        {
            HasFriendActionFeedback = false;
            FriendActionFeedbackText = "";
        }
    }

    [RelayCommand]
    private void OpenFriendsView()
    {
        ActiveDmTargetUser = null;
        IsVoiceChannelStageVisible = false;
        IsFriendsViewVisible = true;
        ChatHeaderTitle = "Amigos";
    }

    [RelayCommand]
    private void OpenServerInviteModal()
    {
        IsServerInviteModalOpen = true;
    }

    [RelayCommand]
    private void CloseServerInviteModal()
    {
        IsServerInviteModalOpen = false;
    }

    [RelayCommand]
    private async Task AddFriend()
    {
        var raw = NewFriendUsername.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return;
        }

        // Se o usuário digitou "Nome#1234", extrai o nome de usuário
        var hashIdx = raw.IndexOf('#');
        var name = hashIdx > 0 ? raw[..hashIdx].Trim() : raw;
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        NewFriendUsername = "";

        if (!_networkClient.IsConnected)
        {
            try
            {
                await ConnectToServerInternalAsync();
            }
            catch
            {
            }
        }

        if (_networkClient.IsConnected)
        {
            await _networkClient.SendFriendRequestAsync(name);
        }

        if (!FriendsList.Any(f => f.Username.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            FriendsList.Add(new FriendItem(name, "Pedido de amizade enviado (Pendente)", false, "Amigo", "outgoing_pending"));
        }

        _ = ShowFriendFeedbackAsync($"✓ Pedido de amizade enviado para {name}!");
    }

    [RelayCommand]
    private async Task InviteFriendToServer(FriendItem? friend)
    {
        if (friend is null || string.IsNullOrWhiteSpace(friend.Username))
        {
            return;
        }

        await SendServerInviteToUserAsync(friend.Username);
    }

    [RelayCommand]
    private async Task InviteActiveDmFriendToServer()
    {
        if (string.IsNullOrWhiteSpace(ActiveDmTargetUser))
        {
            return;
        }

        await SendServerInviteToUserAsync(ActiveDmTargetUser);
    }

    private async Task SendServerInviteToUserAsync(string targetUsername)
    {
        var serverName = string.IsNullOrWhiteSpace(CurrentServerName) ? "CORVUS" : CurrentServerName;
        HasJoinedPrimaryServer = true;
        SaveJoinedServerSetting(serverName);

        var inviteLink = CurrentServerInviteLink;
        var messageText = $"📩 Convite para entrar no servidor {serverName}: {inviteLink}";

        if (!_networkClient.IsConnected)
        {
            try
            {
                await ConnectToServerInternalAsync();
            }
            catch
            {
            }
        }

        if (_networkClient.IsConnected)
        {
            await _networkClient.SendChatMessageAsync(messageText, targetUser: targetUsername);
        }
        else
        {
            ChatMessages.Add(new ChatMessage(
                Username,
                CurrentUserRoleText,
                $"dm:{targetUsername}",
                messageText,
                DateTime.Now.ToString("HH:mm"),
                TargetUser: targetUsername,
                SenderAvatar: UserAvatarBitmap));
        }

        _ = ShowFriendFeedbackAsync($"✓ Convite do servidor {serverName} enviado para {targetUsername}!");
    }

    [RelayCommand]
    private async Task AcceptServerInviteFromMessage(ChatMessage? message)
    {
        var serverName = message?.InvitedServerName;
        if (string.IsNullOrWhiteSpace(serverName))
        {
            serverName = "CORVUS";
        }

        HasJoinedPrimaryServer = true;
        CurrentServerName = serverName.ToUpperInvariant();
        SaveJoinedServerSetting(CurrentServerName);
        await SelectPrimaryServer();
    }

    [RelayCommand]
    private async Task AcceptFriendRequest(FriendItem? friend)
    {
        if (friend is null)
        {
            return;
        }

        if (_networkClient.IsConnected)
        {
            await _networkClient.RespondToFriendRequestAsync(friend.Username, accept: true);
        }
    }

    [RelayCommand]
    private async Task DeclineFriendRequest(FriendItem? friend)
    {
        if (friend is null)
        {
            return;
        }

        if (_networkClient.IsConnected)
        {
            await _networkClient.RespondToFriendRequestAsync(friend.Username, accept: false);
        }
    }

    [RelayCommand]
    private void StartDirectMessage(FriendItem? friend)
    {
        if (friend is null)
        {
            return;
        }

        IsFriendsViewVisible = false;
        IsVoiceChannelStageVisible = false;
        ActiveDmTargetUser = friend.Username;
        ChatHeaderTitle = friend.Username;
        ChatPlaceholderText = $"Conversar com @{friend.Username}";
        GeralTextChannelBackground = InactiveChannelBrush;
        GeralTextChannelForeground = "#9e94a8";
        MusgaTextChannelBackground = InactiveChannelBrush;
        MusgaTextChannelForeground = "#9e94a8";
        GemiTextChannelBackground = InactiveChannelBrush;
        GemiTextChannelForeground = "#9e94a8";
        MungaTextChannelBackground = InactiveChannelBrush;
        MungaTextChannelForeground = "#9e94a8";
    }

    [RelayCommand]
    private async Task StartDirectCall()
    {
        var targetUser = ActiveDmTargetUser?.Trim();
        if (string.IsNullOrEmpty(targetUser) || IsDirectCallOverlayVisible || IsInDirectCall)
        {
            return;
        }

        // Inicia o toque da chamada imediatamente (antes de sair de qualquer canal para evitar que LeaveCall cancele o loop)
        _cancelDirectCallRequested = false;
        _directCallPeer = targetUser;
        var localCallId = $"local-{Guid.NewGuid():N}";
        _directCallId = localCallId;
        IsIncomingDirectCall = false;
        IsDirectCallOverlayVisible = true;
        DirectCallStatusText = $"Chamando {targetUser}...";
        OnPropertyChanged(nameof(DirectCallPeerName));
        _sfx.StartDirectCallRinging();
        StartDirectCallTimeout(localCallId);

        if (IsInVoiceCall)
        {
            await StopWatchingRemoteStream();
            _voiceChatService.StopCapture();
            _voiceChatService.StopPlayback();
            if (_networkClient.IsConnected)
            {
                await _networkClient.LeaveVoiceCallAsync();
            }
            IsInVoiceCall = false;
            CurrentVoiceChannel = $"Chamando {targetUser}...";
            UserStatusText = "Chamando...";
        }

        ChatMessages.Add(new ChatMessage(
            Username,
            CurrentUserRoleText,
            $"dm:{targetUser}",
            $"📞 {Username} iniciou uma chamada.",
            DateTime.Now.ToString("HH:mm")));

        if (_networkClient.IsConnected)
        {
            await _networkClient.RequestDirectCallAsync(targetUser);
        }
    }

    [RelayCommand]
    private async Task AcceptDirectCall()
    {
        if (!IsIncomingDirectCall || string.IsNullOrEmpty(_directCallId))
        {
            return;
        }

        try
        {
            if (IsInVoiceCall)
            {
                await StopWatchingRemoteStream();
                _voiceChatService.StopCapture();
                _voiceChatService.StopPlayback();
                await _networkClient.LeaveVoiceCallAsync();
                IsInVoiceCall = false;
            }

            DirectCallStatusText = $"Conectando com {_directCallPeer}...";
            await _networkClient.RespondToDirectCallAsync(_directCallId, accept: true);
        }
        catch (Exception ex)
        {
            ServerConnectionStatus = $"Falha ao atender ligação: {ex.Message}";
            await _networkClient.RespondToDirectCallAsync(_directCallId, accept: false);
        }
    }

    [RelayCommand]
    private async Task DeclineDirectCall()
    {
        if (!string.IsNullOrEmpty(_directCallId) && !_directCallId.StartsWith("local-", StringComparison.Ordinal))
        {
            var callId = _directCallId;
            RememberCancelledDirectCall(callId);
            if (_networkClient.IsConnected)
            {
                await _networkClient.RespondToDirectCallAsync(callId, accept: false);
            }
        }

        FinishDirectCallLocally();
    }

    [RelayCommand]
    private async Task CancelDirectCall()
    {
        if (IsInDirectCall)
        {
            await LeaveVoiceCall();
            return;
        }

        if (IsIncomingDirectCall)
        {
            await DeclineDirectCall();
            return;
        }

        var callId = _directCallId;
        if (!string.IsNullOrEmpty(callId) && !callId.StartsWith("local-", StringComparison.Ordinal))
        {
            RememberCancelledDirectCall(callId);
            if (_networkClient.IsConnected)
            {
                await _networkClient.CancelDirectCallAsync(callId);
            }
        }
        else
        {
            _cancelDirectCallRequested = true;
        }

        FinishDirectCallLocally();
    }

    private bool _cancelDirectCallRequested;

    private void HandleDirectCallSignal(DirectCallSignal signal)
    {
        switch (signal.Type)
        {
            case "direct_call_incoming":
                if (IsDirectCallOverlayVisible || IsInDirectCall)
                {
                    _ = _networkClient.RespondToDirectCallAsync(signal.CallId, accept: false);
                    return;
                }

                _directCallId = signal.CallId;
                _directCallPeer = signal.Username;
                if (string.IsNullOrWhiteSpace(ActiveDmTargetUser))
                {
                    IsFriendsViewVisible = false;
                    ActiveDmTargetUser = signal.Username;
                    ChatHeaderTitle = signal.Username;
                }
                IsIncomingDirectCall = true;
                IsDirectCallOverlayVisible = true;
                DirectCallStatusText = $"{signal.Username} está ligando para você...";
                OnPropertyChanged(nameof(DirectCallPeerName));
                _sfx.StartDirectCallRinging();
                StartDirectCallTimeout(signal.CallId);
                break;

            case "direct_call_ringing":
                _directCallId = signal.CallId;
                _directCallPeer = signal.Username;
                if (_cancelDirectCallRequested)
                {
                    RememberCancelledDirectCall(signal.CallId);
                    _ = _networkClient.CancelDirectCallAsync(signal.CallId);
                    FinishDirectCallLocally();
                    return;
                }

                IsIncomingDirectCall = false;
                IsDirectCallOverlayVisible = true;
                DirectCallStatusText = $"Chamando {signal.Username}...";
                OnPropertyChanged(nameof(DirectCallPeerName));
                _sfx.StartDirectCallRinging();
                StartDirectCallTimeout(signal.CallId);
                break;

            case "direct_call_failed":
                if (_directCallId is not null &&
                    !_directCallId.StartsWith("local-", StringComparison.Ordinal) &&
                    !string.IsNullOrEmpty(signal.CallId) &&
                    _directCallId != signal.CallId)
                {
                    return;
                }

                // Se o amigo de teste (ex.: Noctis/Vesper) não estiver conectado no servidor,
                // mantém o palco de chamada tocando localmente até o usuário desligar ou dar o timeout de 1 minuto.
                ServerConnectionStatus = signal.Message;
                break;

            case "direct_call_declined":
            case "direct_call_cancelled":
                if (_directCallId != signal.CallId)
                {
                    return;
                }

                ServerConnectionStatus = signal.Type == "direct_call_declined"
                    ? $"{signal.Username} recusou a ligação."
                    : "Ligação cancelada.";
                FinishDirectCallLocally();
                break;

            case "direct_call_connected":
                if (_cancelledDirectCallIds.Contains(signal.CallId))
                {
                    _ = _networkClient.EndDirectCallAsync(signal.CallId);
                    return;
                }

                if (_directCallId is not null &&
                    !_directCallId.StartsWith("local-", StringComparison.Ordinal) &&
                    _directCallId != signal.CallId)
                {
                    return;
                }

                _directCallId = signal.CallId;
                _directCallPeer = signal.Username;
                _sfx.StopDirectCallRinging();
                CancelDirectCallTimeout();
                IsDirectCallOverlayVisible = false;
                IsIncomingDirectCall = false;
                IsInDirectCall = true;
                IsInVoiceCall = true;
                DirectCallStatusText = $"Em voz com {signal.Username}";
                UserStatusText = "Ligação direta";
                CurrentVoiceChannel = $"Ligação direta com {signal.Username}";
                OnPropertyChanged(nameof(DirectCallPeerName));
                StartVoiceCapture();
                break;

            case "direct_call_ended":
                _cancelledDirectCallIds.Remove(signal.CallId);
                if (_directCallId == signal.CallId)
                {
                    ServerConnectionStatus = $"Ligação encerrada por {signal.Username}.";
                    FinishDirectCallLocally();
                }
                break;
        }
    }

    private void StartDirectCallTimeout(string callId)
    {
        CancelDirectCallTimeout();
        _directCallTimeout = new CancellationTokenSource();
        _ = ExpireDirectCallAsync(callId, _directCallTimeout.Token);
    }

    private async Task ExpireDirectCallAsync(string callId, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
            if (_directCallId != callId || !IsDirectCallOverlayVisible || IsInVoiceCall)
            {
                return;
            }

            if (!callId.StartsWith("local-", StringComparison.Ordinal) && _networkClient.IsConnected)
            {
                RememberCancelledDirectCall(callId);
                await _networkClient.CancelDirectCallAsync(callId);
            }
            ServerConnectionStatus = "Ninguém atendeu à ligação.";
            FinishDirectCallLocally();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CancelDirectCallTimeout()
    {
        var timeout = _directCallTimeout;
        _directCallTimeout = null;
        if (timeout is not null)
        {
            timeout.Cancel();
            timeout.Dispose();
        }
    }

    private void RememberCancelledDirectCall(string callId)
    {
        _cancelledDirectCallIds.Add(callId);
        if (_cancelledDirectCallIds.Count > 32)
        {
            _cancelledDirectCallIds.Remove(_cancelledDirectCallIds.First());
        }
    }

    private void FinishDirectCallLocally()
    {
        _sfx.StopDirectCallRinging();
        CancelDirectCallTimeout();
        _voiceChatService.StopCapture();
        _voiceChatService.StopPlayback();
        _directCallId = null;
        _directCallPeer = null;
        _cancelDirectCallRequested = false;
        IsDirectCallOverlayVisible = false;
        IsIncomingDirectCall = false;
        IsInDirectCall = false;
        IsInVoiceCall = false;
        UserStatusText = "Online";
        CurrentVoiceChannel = "Sem chamada";
        OnPropertyChanged(nameof(DirectCallPeerName));
    }

    [RelayCommand]
    private async Task ToggleCamera()
    {
        if (IsCameraEnabled)
        {
            await _cameraService.StopAsync();
            IsCameraEnabled = false;
            CurrentCameraFrame = null;
            RefreshMediaButtonsForTheme();
            _ = _networkClient.SetCameraStatusAsync(false);
        }
        else
        {
            _cameraService.Start(Username);
            IsCameraEnabled = true;
            CameraButtonBackground = "#991b1b";
            CameraButtonForeground = "#ffffff";
            _ = _networkClient.SetCameraStatusAsync(true);
        }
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

        if (_networkClient.IsConnected)
        {
            await _networkClient.SendChatMessageAsync(
                content: "",
                voiceBase64: Convert.ToBase64String(pcmBytes),
                voiceDuration: duration,
                targetUser: ActiveDmTargetUser);
        }
        else
        {
            ChatMessages.Add(new ChatMessage(
                Username,
                CurrentUserRoleText,
                _activeChannelName,
                "",
                DateTime.Now.ToString("HH:mm"),
                VoiceNoteBytes: pcmBytes,
                VoiceNoteDuration: duration,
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

        if (_networkClient.IsConnected)
        {
            await _networkClient.SendChatMessageAsync(
                content: ChatInputText.Trim(),
                imageBase64: isImage ? Convert.ToBase64String(fileBytes) : null,
                fileName: fileName,
                fileSizeText: sizeText,
                targetUser: ActiveDmTargetUser);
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

            ChatMessages.Add(new ChatMessage(
                Username,
                CurrentUserRoleText,
                _activeChannelName,
                ChatInputText.Trim(),
                DateTime.Now.ToString("HH:mm"),
                AttachmentImage: bmp,
                FileName: fileName,
                FileSizeText: sizeText,
                SenderAvatar: UserAvatarBitmap));
            ChatInputText = "";
        }
    }

    [RelayCommand]
    private Task JoinCatacumba() => JoinVoiceChannelAsync("Catacumba Geral");

    [RelayCommand]
    private Task JoinCripta() => JoinVoiceChannelAsync("Cripta dos Jogos");

    [RelayCommand]
    private async Task JoinCustomChannel(VoiceChannelGroup? channel)
    {
        if (channel is not null)
        {
            await JoinVoiceChannelAsync(channel.Name);
        }
    }

    private async Task JoinVoiceChannelAsync(string channelName)
    {
        if (!_networkClient.IsConnected)
        {
            try
            {
                await ConnectToServerInternalAsync();
            }
            catch
            {
                return;
            }
        }

        var alreadyInThisChannel = IsInVoiceCall &&
                                   string.Equals(_activeChannelName, channelName, StringComparison.OrdinalIgnoreCase);

        if (!alreadyInThisChannel)
        {
            var rejoiningCall = !IsInVoiceCall;
            await StopWatchingRemoteStream();
            await _networkClient.JoinChannelAsync(channelName);
            _activeChannelName = channelName;
            CurrentVoiceChannel = $"{channelName} / {CurrentServerName}";
            IsInVoiceCall = true;
            UserStatusText = "Voz conectada";

            if (rejoiningCall)
            {
                StartVoiceCapture();
                _sfx.PlayJoinCall();
            }
        }

        // Ao clicar no canal de voz, abre o palco estilo Discord na área central
        ActiveDmTargetUser = null;
        IsFriendsViewVisible = false;
        IsVoiceChannelStageVisible = true;
        ChatHeaderTitle = channelName;
        RefreshActiveVoiceChannelMembers();
    }

    [RelayCommand]
    private void OpenActiveVoiceStage()
    {
        if (!IsInVoiceCall || IsInDirectCall)
        {
            return;
        }

        ActiveDmTargetUser = null;
        IsFriendsViewVisible = false;
        IsVoiceChannelStageVisible = true;
        ChatHeaderTitle = _activeChannelName;
        RefreshActiveVoiceChannelMembers();
    }

    public string CurrentServerInviteLink =>
        $"corvus://convite/{Uri.EscapeDataString(string.IsNullOrWhiteSpace(CurrentServerName) ? "CORVUS" : CurrentServerName)}";

    [RelayCommand]
    private async Task CopyVoiceInvite()
    {
        VoiceInviteButtonText = "✓ Convite copiado!";
        await Task.Delay(2200);
        VoiceInviteButtonText = "Convidar para voz";
    }

    private void RefreshActiveVoiceChannelMembers()
    {
        ActiveVoiceChannelMembers.Clear();
        if (!IsInVoiceCall)
        {
            return;
        }

        IEnumerable<RoomMember> source = _activeChannelName switch
        {
            "Catacumba Geral" => CatacumbaMembers,
            "Cripta dos Jogos" => CriptaMembers,
            _ => CustomChannels.FirstOrDefault(c => c.Name.Equals(_activeChannelName, StringComparison.OrdinalIgnoreCase))?.Members
                 ?? Enumerable.Empty<RoomMember>()
        };

        foreach (var member in source)
        {
            ActiveVoiceChannelMembers.Add(member);
        }

        if (ActiveVoiceChannelMembers.Count == 0)
        {
            ActiveVoiceChannelMembers.Add(new RoomMember(
                Id: "local",
                Username: Username,
                Channel: _activeChannelName,
                Role: CurrentUserRoleText,
                IsStreaming: IsScreenSharing,
                IsSpeaking: false,
                IsCameraOn: IsCameraEnabled,
                CustomStatus: CustomStatusText,
                AvatarBitmap: UserAvatarBitmap));
        }

        RebuildStageTiles();
    }

    // =====================================================================
    // PALCO DA CHAMADA DE VOZ ESTILO DISCORD (Grade / Foco + Miniaturas)
    // =====================================================================

    public ObservableCollection<StageTile> StageTiles { get; } = new();
    public ObservableCollection<StageTile> StageSecondaryTiles { get; } = new();

    private readonly Dictionary<string, StageTile> _stageTileCache = new(StringComparer.OrdinalIgnoreCase);
    private string? _focusedStageTileId;
    private string? _remoteStreamerName;
    private CancellationTokenSource? _stagePreviewCts;
    private bool _forceStageGridView;

    [ObservableProperty]
    private StageTile? _focusedStageTile;

    [ObservableProperty]
    private bool _showOwnCameraInStage = true;

    [ObservableProperty]
    private bool _showParticipantsWithoutVideo = true;

    [ObservableProperty]
    private bool _showNewMessagePreview = true;

    [ObservableProperty]
    private bool _isStageStripCollapsed;

    [ObservableProperty]
    private bool _isVoiceStageMenuOpen;

    [ObservableProperty]
    private bool _isVoiceStageFullscreen;

    [ObservableProperty]
    private string _stageMessagePreviewText = "";

    [ObservableProperty]
    private bool _isStageMessagePreviewVisible;

    /// <summary>"Exibição em grade" (menu dos 3 pontos). Desmarcar foca o primeiro quadro.</summary>
    public bool IsStageGridView
    {
        get => _forceStageGridView || FocusedStageTile is null;
        set
        {
            _forceStageGridView = value;
            if (value)
            {
                FocusStageTileInternal(null);
            }
            else if (FocusedStageTile is null)
            {
                FocusStageTileInternal(StageTiles.FirstOrDefault(t => t.IsStream) ?? StageTiles.FirstOrDefault());
            }
            OnPropertyChanged();
        }
    }

    public bool IsStageFocusView => FocusedStageTile is not null;

    public bool HasStageTiles => StageTiles.Count > 0;

    public bool ShowStageEmptyMessage => IsStageGridView && StageTiles.Count == 0;

    public bool ShowStageSecondaryStrip => IsStageFocusView && !IsVoiceStageFullscreen &&
                                           !IsStageStripCollapsed && StageSecondaryTiles.Count > 0;

    public bool ShowStageStripToggle => IsStageFocusView && StageSecondaryTiles.Count > 0;

    public bool ShowStageDecorationCard => IsStageGridView && StageTiles.Count <= 2;

    public bool IsFocusedTileStream => FocusedStageTile?.IsStream == true;

    public string FocusedStreamTitle => FocusedStageTile is { IsStream: true } tile ? tile.DisplayTitle : "";

    public Bitmap? FocusedStreamAvatar => FocusedStageTile?.AvatarBitmap;

    public bool FocusedStreamHasAvatar => FocusedStageTile?.AvatarBitmap is not null;

    public string StageStreamQualityText
    {
        get
        {
            if (FocusedStageTile is not { IsStream: true, IsLocal: true })
            {
                return "";
            }

            var res = SelectedResolution?.Width > 0 ? $"{SelectedResolution.Height}p" : "Fonte";
            return $"{res} {SelectedFps}FPS";
        }
    }

    public bool ShowStageQualityBadge => !string.IsNullOrEmpty(StageStreamQualityText);

    public string StageChannelTitle => _activeChannelName;

    public int VoiceStageColumn => IsVoiceStageFullscreen ? 0 : 2;

    public Avalonia.Thickness VoiceStageMargin => IsVoiceStageFullscreen
        ? new Avalonia.Thickness(0)
        : new Avalonia.Thickness(18, 12);

    public Avalonia.Thickness VoiceStageMediaMargin => IsVoiceStageFullscreen
        ? new Avalonia.Thickness(0)
        : new Avalonia.Thickness(0, 0, 0, 54);

    public Avalonia.Thickness StageTileBorderThickness => IsVoiceStageFullscreen
        ? new Avalonia.Thickness(0)
        : new Avalonia.Thickness(2);

    public Avalonia.CornerRadius StageTileCornerRadius => IsVoiceStageFullscreen
        ? new Avalonia.CornerRadius(0)
        : new Avalonia.CornerRadius(10);

    public int VoiceStageColumnSpan => !IsVoiceChannelStageVisible
        ? 1
        : IsVoiceStageFullscreen ? 4 : 2;

    public bool IsScreenSharePickerVisible => IsScreenSharePanelVisible && !IsScreenSharing;

    public bool ShowInlineSharePreview => IsScreenSharePanelVisible && IsScreenSharing && !IsVoiceChannelStageVisible;

    public string StageShareButtonBackground => IsScreenSharing ? "#1d3b29" : "Transparent";

    public string StageShareIconFill => IsScreenSharing ? "#23a55a" : "#f4f4f5";

    public string StageMicIconFill => IsMuted ? "#ef4444" : "#f4f4f5";

    public string StageDeafenIconFill => IsDeafened ? "#ef4444" : "#f4f4f5";

    public string StageCameraIconFill => IsCameraEnabled ? "#23a55a" : "#f4f4f5";

    private void NotifyStageLayoutChanged()
    {
        OnPropertyChanged(nameof(IsStageGridView));
        OnPropertyChanged(nameof(IsStageFocusView));
        OnPropertyChanged(nameof(HasStageTiles));
        OnPropertyChanged(nameof(ShowStageEmptyMessage));
        OnPropertyChanged(nameof(ShowStageSecondaryStrip));
        OnPropertyChanged(nameof(ShowStageStripToggle));
        OnPropertyChanged(nameof(ShowStageDecorationCard));
        OnPropertyChanged(nameof(IsFocusedTileStream));
        OnPropertyChanged(nameof(FocusedStreamTitle));
        OnPropertyChanged(nameof(FocusedStreamAvatar));
        OnPropertyChanged(nameof(FocusedStreamHasAvatar));
        OnPropertyChanged(nameof(StageStreamQualityText));
        OnPropertyChanged(nameof(ShowStageQualityBadge));
        OnPropertyChanged(nameof(StageChannelTitle));
    }

    private void NotifyStageControlsChanged()
    {
        OnPropertyChanged(nameof(IsScreenSharePickerVisible));
        OnPropertyChanged(nameof(ShowInlineSharePreview));
        OnPropertyChanged(nameof(StageShareButtonBackground));
        OnPropertyChanged(nameof(StageShareIconFill));
        OnPropertyChanged(nameof(StageMicIconFill));
        OnPropertyChanged(nameof(StageDeafenIconFill));
        OnPropertyChanged(nameof(StageCameraIconFill));
    }

    partial void OnFocusedStageTileChanged(StageTile? value) => NotifyStageLayoutChanged();

    partial void OnIsStageStripCollapsedChanged(bool value) => NotifyStageLayoutChanged();

    partial void OnShowOwnCameraInStageChanged(bool value) => RebuildStageTiles();

    partial void OnShowParticipantsWithoutVideoChanged(bool value) => RebuildStageTiles();

    partial void OnIsVoiceStageFullscreenChanged(bool value)
    {
        OnPropertyChanged(nameof(VoiceStageColumn));
        OnPropertyChanged(nameof(VoiceStageColumnSpan));
        OnPropertyChanged(nameof(VoiceStageMargin));
        OnPropertyChanged(nameof(VoiceStageMediaMargin));
        OnPropertyChanged(nameof(StageTileBorderThickness));
        OnPropertyChanged(nameof(StageTileCornerRadius));
        NotifyStageLayoutChanged();
    }

    partial void OnIsMutedChanged(bool value) => NotifyStageControlsChanged();

    partial void OnIsDeafenedChanged(bool value) => NotifyStageControlsChanged();

    partial void OnIsCameraEnabledChanged(bool value)
    {
        NotifyStageControlsChanged();
        RebuildStageTiles();
    }

    partial void OnIsRemoteCameraActiveChanged(bool value) => RebuildStageTiles();

    partial void OnIsScreenSharePanelVisibleChanged(bool value) => NotifyStageControlsChanged();

    partial void OnIsInVoiceCallChanged(bool value)
    {
        if (!value)
        {
            _focusedStageTileId = null;
            IsVoiceStageFullscreen = false;
            IsVoiceChannelStageVisible = false;
        }
        RebuildStageTiles();
    }

    private StageTile GetOrCreateStageTile(string id, string username, bool isStream, bool isLocal)
    {
        if (!_stageTileCache.TryGetValue(id, out var tile))
        {
            tile = new StageTile(id, username, isStream, isLocal);
            _stageTileCache[id] = tile;
        }
        return tile;
    }

    private static void SyncCollection(ObservableCollection<StageTile> target, IReadOnlyList<StageTile> desired)
    {
        if (target.Count == desired.Count && target.SequenceEqual(desired))
        {
            return;
        }

        target.Clear();
        foreach (var tile in desired)
        {
            target.Add(tile);
        }
    }

    private void RebuildStageTiles()
    {
        if (!IsInVoiceCall || IsInDirectCall)
        {
            _forceStageGridView = false;
            StageTiles.Clear();
            StageSecondaryTiles.Clear();
            _stageTileCache.Clear();
            FocusedStageTile = null;
            NotifyStageLayoutChanged();
            return;
        }

        var desired = new List<StageTile>();
        var members = ActiveVoiceChannelMembers.ToList();
        var localMember = members.FirstOrDefault(m => m.Username.Equals(Username, StringComparison.OrdinalIgnoreCase));

        // 1) Transmissão local (minha tela)
        if (IsScreenSharing)
        {
            var tile = GetOrCreateStageTile($"s:{Username}", Username, isStream: true, isLocal: true);
            tile.AvatarBitmap = UserAvatarBitmap ?? localMember?.AvatarBitmap;
            tile.ShowLocalScreen = true;
            tile.ShowRemoteScreen = false;
            tile.ShowAvatar = false;
            tile.ShowWatchOverlay = false;
            desired.Add(tile);
        }

        // 2) Transmissões remotas
        foreach (var member in members.Where(m => m.IsStreaming &&
                                                  !m.Username.Equals(Username, StringComparison.OrdinalIgnoreCase)))
        {
            var tile = GetOrCreateStageTile($"s:{member.Username}", member.Username, isStream: true, isLocal: false);
            var watchingThis = IsWatchingRemoteStream &&
                               (_remoteStreamerName is null ||
                                _remoteStreamerName.Equals(member.Username, StringComparison.OrdinalIgnoreCase));
            tile.AvatarBitmap = member.AvatarBitmap;
            tile.ShowLocalScreen = false;
            tile.ShowRemoteScreen = watchingThis;
            tile.ShowAvatar = false;
            tile.ShowWatchOverlay = !watchingThis;
            desired.Add(tile);
        }

        // 3) Participantes (avatar ou câmera)
        var remoteCameraAssigned = false;
        foreach (var member in members)
        {
            var isLocal = member.Username.Equals(Username, StringComparison.OrdinalIgnoreCase);
            var tile = GetOrCreateStageTile($"m:{member.Username}", member.Username, isStream: false, isLocal: isLocal);
            tile.AvatarBitmap = isLocal ? (UserAvatarBitmap ?? member.AvatarBitmap) : member.AvatarBitmap;
            tile.RoleBadge = member.RoleBadge;
            tile.IsSpeaking = member.IsSpeaking;

            if (isLocal)
            {
                tile.ShowLocalCamera = IsCameraEnabled && ShowOwnCameraInStage;
                tile.ShowRemoteCamera = false;
            }
            else
            {
                var showCam = member.IsCameraOn && IsRemoteCameraActive && !remoteCameraAssigned;
                remoteCameraAssigned |= showCam;
                tile.ShowLocalCamera = false;
                tile.ShowRemoteCamera = showCam;
            }

            tile.ShowAvatar = !tile.ShowLocalCamera && !tile.ShowRemoteCamera;

            if (!ShowParticipantsWithoutVideo && !tile.HasVideo)
            {
                continue;
            }

            desired.Add(tile);
        }

        if (!_forceStageGridView && _focusedStageTileId is null && desired.Count > 0)
        {
            _focusedStageTileId = desired.FirstOrDefault(tile => tile.IsStream)?.Id
                                  ?? desired[0].Id;
        }

        // Remove do cache quadros que não existem mais
        foreach (var staleId in _stageTileCache.Keys.Where(k => desired.All(t => !t.Id.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList())
        {
            _stageTileCache.Remove(staleId);
        }

        var focused = _focusedStageTileId is null
            ? null
            : desired.FirstOrDefault(t => t.Id.Equals(_focusedStageTileId, StringComparison.OrdinalIgnoreCase));
        if (focused is null)
        {
            _focusedStageTileId = null;
        }

        foreach (var tile in desired)
        {
            tile.IsFocused = ReferenceEquals(tile, focused);
        }

        SyncCollection(StageTiles, desired);
        SyncCollection(StageSecondaryTiles, focused is null ? Array.Empty<StageTile>() : desired.Where(t => !ReferenceEquals(t, focused)).ToList());
        FocusedStageTile = focused;
        NotifyStageLayoutChanged();
    }

    private void FocusStageTileInternal(StageTile? tile)
    {
        _focusedStageTileId = tile?.Id;
        RebuildStageTiles();
    }

    /// <summary>Clique em um quadro: vira o principal (clicar de novo no principal volta para a grade).</summary>
    [RelayCommand]
    private async Task FocusStageTile(StageTile? tile)
    {
        if (tile is null)
        {
            return;
        }

        if (tile.IsStream && !tile.IsLocal && !IsWatchingRemoteStream)
        {
            _remoteStreamerName = tile.Username;
            _focusedStageTileId = tile.Id;
            await WatchRemoteStream();
            RebuildStageTiles();
            return;
        }

        if (FocusedStageTile is not null && ReferenceEquals(FocusedStageTile, tile))
        {
            _forceStageGridView = true;
            FocusStageTileInternal(null);
        }
        else
        {
            _forceStageGridView = false;
            FocusStageTileInternal(tile);
        }
    }

    [RelayCommand]
    private void ToggleStageStripCollapsed()
    {
        IsStageStripCollapsed = !IsStageStripCollapsed;
    }

    [RelayCommand]
    private void ToggleVoiceStageMenu()
    {
        IsVoiceStageMenuOpen = !IsVoiceStageMenuOpen;
    }

    [RelayCommand]
    private void ToggleVoiceStageFullscreen()
    {
        if (!IsVoiceStageFullscreen && IsStageGridView && StageTiles.Count > 0)
        {
            _forceStageGridView = false;
            FocusStageTileInternal(StageTiles.FirstOrDefault(tile => tile.IsStream) ?? StageTiles[0]);
        }

        IsVoiceStageMenuOpen = false;
        IsVoiceStageFullscreen = !IsVoiceStageFullscreen;
    }

    [RelayCommand]
    private void ExitVoiceStageFullscreen()
    {
        IsVoiceStageFullscreen = false;
    }

    [RelayCommand]
    private void ToggleStagePopOut()
    {
        if (HasActiveStream)
        {
            IsVoiceStageFullscreen = false;
            ToggleStreamFloating();
        }
    }

    [RelayCommand]
    private void CloseVoiceStageToChat()
    {
        IsVoiceStageFullscreen = false;
        IsStageMessagePreviewVisible = false;
        SelectTextChannel(string.IsNullOrWhiteSpace(ActiveTextChannel) ? "geral" : ActiveTextChannel);
    }

    private void HandleIncomingChatMessage(ChatMessage message)
    {
        ChatMessages.Add(message);

        if (!IsVoiceChannelStageVisible || !ShowNewMessagePreview ||
            message.Sender.Equals(Username, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var text = string.IsNullOrWhiteSpace(message.Content) ? "enviou um anexo" : message.Content;
        StageMessagePreviewText = $"{message.Sender}: {text}";
        IsStageMessagePreviewVisible = true;

        _stagePreviewCts?.Cancel();
        var cts = new CancellationTokenSource();
        _stagePreviewCts = cts;
        _ = HideStageMessagePreviewAsync(cts.Token);
    }

    private async Task HideStageMessagePreviewAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            IsStageMessagePreviewVisible = false;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void StartVoiceCapture()
    {
        _voiceChatService.IsMuted = IsMuted;
        _voiceChatService.IsDeafened = IsDeafened;
        _voiceChatService.NoiseSuppressionEnabled = IsNoiseSuppressionEnabled;
        _voiceChatService.Gain = (float)AudioGain;
        _voiceChatService.StartCapture(SelectedInputDevice?.Index);
    }

    private void SetServerModalStep(int step)
    {
        IsServerModalOpen = step > 0;
        IsServerStep1 = step == 1;
        IsServerStep2 = step == 2;
        IsServerStep3 = step == 3;
        IsServerStepJoin = step == 4;
    }

    [RelayCommand]
    private void ToggleAddServerPopup()
    {
        if (IsServerModalOpen)
        {
            SetServerModalStep(0);
            return;
        }

        NewServerName = $"Servidor de {Username}";
        NewServerIconPreview = null;
        HasNewServerIcon = false;
        SetServerModalStep(1);
    }

    [RelayCommand]
    private void CloseServerModal()
    {
        SetServerModalStep(0);
    }

    [RelayCommand]
    private void GoToServerStep2()
    {
        SetServerModalStep(2);
    }

    [RelayCommand]
    private void GoToServerStep3()
    {
        SetServerModalStep(3);
    }

    [RelayCommand]
    private void GoToJoinServerStep()
    {
        NewServerName = "";
        NewServerAddress = "";
        SetServerModalStep(4);
    }

    [RelayCommand]
    private void BackServerModalStep()
    {
        if (IsServerStep3)
        {
            SetServerModalStep(2);
        }
        else
        {
            SetServerModalStep(1);
        }
    }

    public void SetNewServerIcon(Bitmap bitmap)
    {
        NewServerIconPreview = bitmap;
        HasNewServerIcon = true;
    }

    [RelayCommand]
    private async Task CreateServer()
    {
        var rawInviteOrAddress = (NewServerAddress ?? "").Trim();
        var rawName = (NewServerName ?? "").Trim();

        // Se o usuário entrou pelo passo de Convite ("Entrar em um servidor")
        if (IsServerStepJoin)
        {
            var invite = !string.IsNullOrWhiteSpace(rawInviteOrAddress) ? rawInviteOrAddress : rawName;
            if (string.IsNullOrWhiteSpace(invite))
            {
                invite = "CORVUS";
            }

            string parsedServerName = rawName;
            string parsedAddress = CorvusUserSettings.DefaultCloudServer;

            if (invite.StartsWith("corvus://convite/", StringComparison.OrdinalIgnoreCase))
            {
                var slug = Uri.UnescapeDataString(invite["corvus://convite/".Length..].Trim('/'));
                if (!string.IsNullOrWhiteSpace(slug))
                {
                    parsedServerName = slug;
                }
            }
            else if (invite.Contains('.') || invite.Contains(':') || invite.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                parsedAddress = invite;
                if (string.IsNullOrWhiteSpace(parsedServerName))
                {
                    parsedServerName = "CORVUS";
                }
            }
            else if (string.IsNullOrWhiteSpace(parsedServerName))
            {
                parsedServerName = invite;
            }

            if (string.IsNullOrWhiteSpace(parsedServerName))
            {
                parsedServerName = "CORVUS";
            }

            if (parsedServerName.Equals("CORVUS", StringComparison.OrdinalIgnoreCase))
            {
                HasJoinedPrimaryServer = true;
                SaveJoinedServerSetting("CORVUS");
                SetServerModalStep(0);
                await SelectPrimaryServer();
                return;
            }

            rawName = parsedServerName;
            rawInviteOrAddress = parsedAddress;
        }

        var name = string.IsNullOrWhiteSpace(rawName)
            ? $"Santuário de {Username}"
            : rawName;
        var addr = string.IsNullOrWhiteSpace(rawInviteOrAddress)
            ? CorvusUserSettings.DefaultCloudServer
            : rawInviteOrAddress;

        var initials = string.Concat(
            name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Take(2)
                .Select(w => char.ToUpperInvariant(w[0])));
        if (string.IsNullOrEmpty(initials))
        {
            initials = "CV";
        }

        var node = new ServerNode(name, addr, initials, NewServerIconPreview);
        Servers.Add(node);
        CurrentServerName = name.ToUpperInvariant();
        SaveJoinedServerSetting(CurrentServerName);
        SetServerModalStep(0);
        await SelectServer(node);
    }

    private void SaveJoinedServerSetting(string serverName)
    {
        var settings = CorvusSettingsService.Load();
        settings.HasJoinedServer = HasJoinedPrimaryServer || Servers.Count > 0;
        settings.JoinedServerName = serverName;
        CorvusSettingsService.Save(settings);
    }

    [RelayCommand]
    private async Task SelectPrimaryServer()
    {
        HasJoinedPrimaryServer = true;
        CurrentServerName = "CORVUS";
        SelectTextChannel(string.IsNullOrWhiteSpace(ActiveTextChannel) ? "geral" : ActiveTextChannel);
        ServerAddress = CorvusUserSettings.DefaultCloudServer;
        if (!_networkClient.IsConnected)
        {
            await ConnectToServerInternalAsync();
        }
    }

    [RelayCommand]
    private async Task SelectServer(ServerNode? server)
    {
        if (server is null)
        {
            return;
        }

        CurrentServerName = server.Name.ToUpperInvariant();
        SelectTextChannel(string.IsNullOrWhiteSpace(ActiveTextChannel) ? "geral" : ActiveTextChannel);
        var targetAddr = string.IsNullOrWhiteSpace(server.Address) ? CorvusUserSettings.DefaultCloudServer : server.Address;
        if (!string.Equals(ServerAddress, targetAddr, StringComparison.OrdinalIgnoreCase) || !_networkClient.IsConnected)
        {
            ServerAddress = targetAddr;
            if (_networkClient.IsConnected)
            {
                await _networkClient.DisconnectAsync();
            }
            await ConnectToServerInternalAsync();
        }
    }

    [RelayCommand]
    private void ToggleCreateChannelBox()
    {
        IsCreateChannelBoxVisible = !IsCreateChannelBoxVisible;
    }

    [RelayCommand]
    private async Task CreateNewChannel()
    {
        var name = NewChannelName.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        NewChannelName = "";
        IsCreateChannelBoxVisible = false;

        if (_networkClient.IsConnected)
        {
            await _networkClient.CreateChannelAsync(name, isVoice: true);
        }
        else if (!CustomChannels.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            CustomChannels.Add(new VoiceChannelGroup { Name = name, Icon = "🌙" });
        }
    }

    [RelayCommand]
    private async Task PromoteOrDemoteMember(RoomMember? member)
    {
        if (member is null || !IsCurrentUserAdmin)
        {
            return;
        }

        await _networkClient.ToggleMemberRoleAsync(member.Id);
    }

    [RelayCommand]
    private async Task KickMember(RoomMember? member)
    {
        if (member is null || !IsCurrentUserAdmin)
        {
            return;
        }

        await _networkClient.KickMemberAsync(member.Id);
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

        if (_networkClient.IsConnected)
        {
            await _networkClient.SendChatMessageAsync(text, targetUser: ActiveDmTargetUser);
        }
        else
        {
            ChatMessages.Add(new ChatMessage(
                Username,
                CurrentUserRoleText,
                _activeChannelName,
                text,
                DateTime.Now.ToString("HH:mm"),
                SenderAvatar: UserAvatarBitmap));
        }
    }

    private void OnServerMetadataUpdated(
        IReadOnlyList<string> textChannels,
        IReadOnlyList<string> serverChannels,
        string selfId,
        string selfRole)
    {
        IsCurrentUserAdmin = selfRole.Contains("Mestre", StringComparison.OrdinalIgnoreCase);
        CurrentUserRoleText = IsCurrentUserAdmin ? "👑 Mestre (Admin)" : "🐦‍⬛ Acólito";

        foreach (var chName in serverChannels)
        {
            if (chName == "Catacumba Geral" || chName == "Cripta dos Jogos")
            {
                continue;
            }

            if (!CustomChannels.Any(c => c.Name.Equals(chName, StringComparison.OrdinalIgnoreCase)))
            {
                CustomChannels.Add(new VoiceChannelGroup { Name = chName, Icon = "🌙" });
            }
        }
    }

    [RelayCommand]
    private async Task WatchRemoteStream()
    {
        IsWatchingRemoteStream = true;
        ShowWatchStreamInvite = false;
        await _networkClient.SetWatchingStreamAsync(true);
    }

    [RelayCommand]
    private async Task WatchMemberStream(RoomMember? member)
    {
        if (member is null || !member.IsStreaming || IsScreenSharing)
        {
            return;
        }

        await WatchRemoteStream();
    }

    [RelayCommand]
    private async Task StopWatchingRemoteStream()
    {
        IsWatchingRemoteStream = false;
        var oldFrame = RemoteScreenFrame;
        RemoteScreenFrame = null;
        oldFrame?.Dispose();
        _streamAudioService.StopViewerPlayback();
        ShowWatchStreamInvite = IsSomeoneStreamingInChannel && !IsScreenSharing;
        await _networkClient.SetWatchingStreamAsync(false);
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

    private void OnRoomStateUpdated(IReadOnlyList<RoomMember> members)
    {
        CatacumbaMembers.Clear();
        CriptaMembers.Clear();
        AllServerMembers.Clear();
        foreach (var custom in CustomChannels)
        {
            custom.Members.Clear();
        }

        foreach (var member in members)
        {
            AllServerMembers.Add(member);

            if (string.IsNullOrEmpty(member.Channel) ||
                member.Channel.StartsWith("direct-call:", StringComparison.Ordinal))
            {
                continue;
            }

            if (member.Channel == "Cripta dos Jogos")
            {
                CriptaMembers.Add(member);
            }
            else if (member.Channel == "Catacumba Geral")
            {
                CatacumbaMembers.Add(member);
            }
            else
            {
                var customGroup = CustomChannels.FirstOrDefault(c =>
                    c.Name.Equals(member.Channel, StringComparison.OrdinalIgnoreCase));
                if (customGroup is null)
                {
                    customGroup = new VoiceChannelGroup { Name = member.Channel, Icon = "🔊" };
                    CustomChannels.Add(customGroup);
                }
                customGroup.Members.Add(member);
            }
        }

        NotifyVoiceJoins(members);

        OnlineMembersHeader = $"MEMBROS ONLINE — {AllServerMembers.Count}";
        CatacumbaChannelTitle = $"Catacumba Geral ({CatacumbaMembers.Count}/4)";
        CriptaChannelTitle = $"Cripta dos Jogos ({CriptaMembers.Count}/4)";
        RefreshActiveVoiceChannelMembers();

        var activeStreamer = members.FirstOrDefault(m =>
            !m.Username.Equals(Username, StringComparison.OrdinalIgnoreCase) &&
            m.IsStreaming &&
            (m.Channel == _activeChannelName ||
             (IsInDirectCall && m.Channel.StartsWith("direct-call:", StringComparison.Ordinal))));

        var someoneHasCamera = members.Any(m =>
            !m.Username.Equals(Username, StringComparison.OrdinalIgnoreCase) &&
            m.IsCameraOn &&
            (m.Channel == _activeChannelName ||
             (IsInDirectCall && m.Channel.StartsWith("direct-call:", StringComparison.Ordinal))));
        if (!someoneHasCamera && IsRemoteCameraActive)
        {
            IsRemoteCameraActive = false;
            var oldCam = RemoteCameraFrame;
            RemoteCameraFrame = null;
            oldCam?.Dispose();
        }

        if (activeStreamer is not null && !IsScreenSharing)
        {
            IsSomeoneStreamingInChannel = true;
            RemoteStreamerLabel = $"{activeStreamer.Username} está transmitindo";
            ShowWatchStreamInvite = !IsWatchingRemoteStream;
        }
        else
        {
            IsSomeoneStreamingInChannel = false;
            ShowWatchStreamInvite = false;
            if (IsWatchingRemoteStream)
            {
                IsWatchingRemoteStream = false;
                var oldFrame = RemoteScreenFrame;
                RemoteScreenFrame = null;
                oldFrame?.Dispose();
                _streamAudioService.StopViewerPlayback();
            }
        }
    }

    /// <summary>
    /// Toca o som de entrada quando outra pessoa aparece na chamada em que estou.
    /// O som da minha própria entrada já é tocado em Connect (_sfx.PlayJoinCall).
    /// </summary>
    private void NotifyVoiceJoins(IReadOnlyList<RoomMember> members)
    {
        if (!IsConnectedToServer || !IsInVoiceCall)
        {
            _joinSoundChannel = null;
            _joinSoundMembers.Clear();
            return;
        }

        var current = new HashSet<string>(
            members.Where(m => m.Channel == _activeChannelName).Select(m => m.Username),
            StringComparer.OrdinalIgnoreCase);

        var firstSnapshot = _joinSoundChannel is null;
        var switchedChannel = !firstSnapshot && _joinSoundChannel != _activeChannelName;
        var someoneNew = !firstSnapshot && !switchedChannel &&
                         current.Any(u => !_joinSoundMembers.Contains(u));

        _joinSoundChannel = _activeChannelName;
        _joinSoundMembers = current;

        if ((someoneNew || switchedChannel) && !IsDeafened)
        {
            _sfx.PlayJoinCall();
        }
    }

    private void OnRemoteFrameReceived(Bitmap frame)
    {
        if (!IsWatchingRemoteStream)
        {
            frame.Dispose();
            return;
        }

        var previous = RemoteScreenFrame;
        RemoteScreenFrame = frame;
        previous?.Dispose();
    }

    private void OnRemoteAudioReceived(byte[] data, int offset, int count)
    {
        if (!IsWatchingRemoteStream || IsDeafened)
        {
            return;
        }

        _streamAudioService.PlayReceivedAudioPacket(data, offset, count);
    }

    private void OnRemoteVoiceReceived(byte[] data, int offset, int count)
    {
        if (IsInVoiceCall)
        {
            _voiceChatService.PlayIncomingVoicePacket(data, offset, count);
        }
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

    [RelayCommand]
    private void SelectClearTextPreset()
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
    private void SelectSdPreset()
    {
        SelectGamesPreset();
    }

    [RelayCommand]
    private void SelectHdPreset()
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
            ScreenShareButtonText = "🖥️ Capturar tela";
            ScreenShareStatusText = $"Falha ao aplicar configuração: {exception.Message}";
        }
        finally
        {
            _isRestartingScreenShare = false;
        }
    }

    private void StartScreenShareInternal()
    {
        _screenShareService.Start(
            targetFps: SelectedFps,
            captureWidth: SelectedResolution.Width,
            captureHeight: SelectedResolution.Height,
            source: _selectedCaptureSource);

        _streamAudioService.MuteOutgoingStreamAudio = MuteStreamAudio;
        _streamAudioService.StartLoopbackCapture();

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

    private void OnScreenShareFailed(Exception exception)
    {
        _streamAudioService.StopLoopbackCapture();
        IsScreenSharing = false;
        CurrentScreenFrame = null;
        ScreenShareBackground = "#121214";
        ScreenShareForeground = "#ef4444";
        ScreenShareButtonText = "🖥️ Capturar tela";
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

    private ObservableCollection<AudioDeviceOption> _inputDevices = new();

    public ObservableCollection<AudioDeviceOption> InputDevices
    {
        get => _inputDevices;
        set => SetProperty(ref _inputDevices, value);
    }

    private ObservableCollection<AudioDeviceOption> _outputDevices = new();

    public ObservableCollection<AudioDeviceOption> OutputDevices
    {
        get => _outputDevices;
        set => SetProperty(ref _outputDevices, value);
    }

    private AudioDeviceOption? _selectedInputDevice;

    private bool _showDetectButton = true;

    public bool ShowDetectButton
    {
        get => _showDetectButton;
        set => SetProperty(ref _showDetectButton, value);
    }

    private bool _showDeviceSelectors;

    public bool ShowDeviceSelectors
    {
        get => _showDeviceSelectors;
        set => SetProperty(ref _showDeviceSelectors, value);
    }

    public AudioDeviceOption? SelectedInputDevice
    {
        get => _selectedInputDevice;
        set
        {
            if (SetProperty(ref _selectedInputDevice, value))
            {
                RestartMonitorForDeviceChange();
                if (_networkClient.IsConnected && IsInVoiceCall && value is not null)
                {
                    _voiceChatService.StartCapture(value.Index);
                }
            }
        }
    }

    private AudioDeviceOption? _selectedOutputDevice;

    public AudioDeviceOption? SelectedOutputDevice
    {
        get => _selectedOutputDevice;
        set
        {
            if (SetProperty(ref _selectedOutputDevice, value))
            {
                RestartMonitorForDeviceChange();
            }
        }
    }

    private double _audioGain = 1.0;
    public double AudioGain
    {
        get => _audioGain;
        set
        {
            var clampedValue = Math.Clamp(value, 1.0, 4.0);

            if (SetProperty(ref _audioGain, clampedValue))
            {
                _audioMonitorService.Gain = (float)clampedValue;
                _voiceChatService.Gain = (float)clampedValue;
            }
        }
    }

    private string _audioDevicesText =
        "Clique para listar os dispositivos de áudio.";

    public string AudioDevicesText
    {
        get => _audioDevicesText;
        set => SetProperty(ref _audioDevicesText, value);
    }

    private string _audioMonitorStatus = "Monitoramento desligado.";

    public string AudioMonitorStatusText
    {
        get => _audioMonitorStatus;
        set => SetProperty(ref _audioMonitorStatus, value);
    }

    private string _audioMonitorButtonText = "Ativar";

    public string AudioMonitorButtonText
    {
        get => _audioMonitorButtonText;
        set => SetProperty(ref _audioMonitorButtonText, value);
    }

    [ObservableProperty]
    private bool _isMuted = true;

    [ObservableProperty]
    private string _micBackground = "#2b090c";

    [ObservableProperty]
    private string _micForeground = "#ef4444";

    [ObservableProperty]
    private string _micStatusText = "Mutado";

    [ObservableProperty]
    private bool _isDeafened;

    [ObservableProperty]
    private string _deafenBackground = "#121214";

    [ObservableProperty]
    private string _deafenForeground = "#a1a1aa";

    [ObservableProperty]
    private bool _isNoiseSuppressionPopupOpen;

    [ObservableProperty]
    private string _noiseSuppressionButtonBackground = "Transparent";

    [ObservableProperty]
    private string _micTestButtonText = "Testar";

    [ObservableProperty]
    private double _micTestMeterWidth;

    private bool _isNoiseSuppressionEnabled = true;

    public bool IsNoiseSuppressionEnabled
    {
        get => _isNoiseSuppressionEnabled;
        set
        {
            if (SetProperty(ref _isNoiseSuppressionEnabled, value))
            {
                _voiceChatService.NoiseSuppressionEnabled = value;
                _audioMonitorService.NoiseSuppressionEnabled = value;
            }
        }
    }

    [RelayCommand]
    private void ListAudioDevices()
    {
        try
        {
            var options = AudioDeviceService.ListDeviceOptions();

            InputDevices = new ObservableCollection<AudioDeviceOption>(
                DeduplicateDevices(
                    options.Where(device => device.MaxInputChannels > 0),
                    device => device.IsDefaultInput));

            OutputDevices = new ObservableCollection<AudioDeviceOption>(
                DeduplicateDevices(
                    options.Where(device => device.MaxOutputChannels > 0),
                    device => device.IsDefaultOutput));

            SelectedInputDevice =
                InputDevices.FirstOrDefault(device => device.IsDefaultInput);

            SelectedOutputDevice =
                OutputDevices.FirstOrDefault(device => device.IsDefaultOutput);

            ShowDeviceSelectors =
                InputDevices.Count > 0 && OutputDevices.Count > 0;
            ShowDetectButton = !ShowDeviceSelectors;

            AudioDevicesText = ShowDeviceSelectors
                ? $"Entradas: {InputDevices.Count}; saídas: {OutputDevices.Count}."
                : "Nenhum dispositivo de entrada e saída foi encontrado.";
        }
        catch (Exception ex)
        {
            ShowDeviceSelectors = false;
            ShowDetectButton = true;
            AudioDevicesText = $"Falha ao listar dispositivos: {ex.Message}";
        }
    }

    private static IEnumerable<AudioDeviceOption> DeduplicateDevices(
        IEnumerable<AudioDeviceOption> devices,
        Func<AudioDeviceOption, bool> isDefault)
    {
        return devices
            .GroupBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var preferred = group
                    .OrderByDescending(device => device.DefaultSampleRate == 48000)
                    .ThenByDescending(isDefault)
                    .First();

                return preferred with
                {
                    IsDefaultInput = group.Any(device => device.IsDefaultInput),
                    IsDefaultOutput = group.Any(device => device.IsDefaultOutput)
                };
            });
    }

    [RelayCommand]
    private void ToggleAudioMonitor()
    {
        try
        {
            if (_audioMonitorService.IsRunning)
            {
                _audioMonitorService.Stop();
                AudioMonitorButtonText = "Ativar";
                MicTestButtonText = "Testar";
                AudioMonitorStatusText = "Monitoramento parado.";
            }
            else
            {
                _audioMonitorService.NoiseSuppressionEnabled = IsNoiseSuppressionEnabled;
                _audioMonitorService.Start(
                    SelectedInputDevice?.Index,
                    SelectedOutputDevice?.Index);
                AudioMonitorButtonText = "Desativar";
                MicTestButtonText = "Parar";
                AudioMonitorStatusText = "Retorno ativo. Fale para testar.";
            }
        }
        catch (Exception ex)
        {
            AudioMonitorButtonText = "Ativar";
            MicTestButtonText = "Testar";
            AudioMonitorStatusText = $"Falha no áudio: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ToggleNoiseSuppressionPopup()
    {
        IsNoiseSuppressionPopupOpen = !IsNoiseSuppressionPopupOpen;
        NoiseSuppressionButtonBackground = IsNoiseSuppressionPopupOpen ? "#2b090c" : "Transparent";
    }

    [RelayCommand]
    private void ToggleMicTest()
    {
        ToggleAudioMonitor();
    }

    private void RestartMonitorForDeviceChange()
    {
        if (!_audioMonitorService.IsRunning)
        {
            return;
        }

        if (SelectedInputDevice is null || SelectedOutputDevice is null)
        {
            _audioMonitorService.Stop();
            AudioMonitorButtonText = "Ativar";
            AudioMonitorStatusText = "Selecione uma entrada e uma saída de áudio.";
            return;
        }

        try
        {
            _audioMonitorService.Stop();
            _audioMonitorService.Start(
                SelectedInputDevice.Index,
                SelectedOutputDevice.Index);
            AudioMonitorButtonText = "Desativar";
            AudioMonitorStatusText = "Retorno ativo. Fale para testar.";
        }
        catch (Exception ex)
        {
            AudioMonitorButtonText = "Ativar";
            AudioMonitorStatusText = $"Falha ao trocar o dispositivo: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ToggleMicrophone()
    {
        IsMuted = !IsMuted;
        _voiceChatService.IsMuted = IsMuted;

        if (IsMuted)
        {
            _sfx.PlayMute();
            MicStatusText = "Mutado";
        }
        else
        {
            _sfx.PlayUnmute();
            MicStatusText = "Ativo";
        }
        RefreshMediaButtonsForTheme();
    }

    [RelayCommand]
    private void ToggleDeafen()
    {
        IsDeafened = !IsDeafened;
        _voiceChatService.IsDeafened = IsDeafened;

        if (IsDeafened)
        {
            _streamAudioService.ViewerMuted = true;
        }
        else
        {
            _streamAudioService.ViewerMuted = IsRemoteStreamMuted;
        }
        RefreshMediaButtonsForTheme();
    }

    [RelayCommand]
    private void ToggleAudioSettings()
    {
        IsAudioSettingsModalOpen = !IsAudioSettingsModalOpen;

        if (IsAudioSettingsModalOpen && !ShowDeviceSelectors)
        {
            ListAudioDevices();
        }
    }

    [RelayCommand]
    private void CloseAudioSettingsModal()
    {
        IsAudioSettingsModalOpen = false;
    }

    [ObservableProperty]
    private bool _isUserProfileCardOpen;

    [ObservableProperty]
    private string _userPresenceText = "Online";

    [ObservableProperty]
    private string _userPresenceBrush = "#4ade80";

    private static string ComputeUniqueUserTag(string username, string email)
    {
        var seed = $"{username.Trim().ToLowerInvariant()}|{email.Trim().ToLowerInvariant()}";
        uint hash = 2166136261u;
        foreach (var ch in seed)
        {
            hash ^= ch;
            hash *= 16777619u;
        }
        var num = (int)(hash % 9000u) + 1000;
        if (num == 143)
        {
            num = 5821;
        }
        return num.ToString("D4");
    }

    public string UserHandleText
    {
        get
        {
            var clean = string.IsNullOrWhiteSpace(Username)
                ? "corvus"
                : Username.Trim().ToLowerInvariant().Replace(" ", "");
            return $"{clean}#{ComputeUniqueUserTag(clean, UserEmail)}";
        }
    }

    partial void OnUsernameChanged(string value)
    {
        OnPropertyChanged(nameof(UserHandleText));
    }

    [RelayCommand]
    private void ToggleUserProfileCard()
    {
        IsUserProfileCardOpen = !IsUserProfileCardOpen;
    }

    [RelayCommand]
    private void CloseUserProfileCard()
    {
        IsUserProfileCardOpen = false;
    }

    [RelayCommand]
    private void OpenEditProfileFromCard()
    {
        IsUserProfileCardOpen = false;
        IsAudioSettingsModalOpen = true;
        if (!ShowDeviceSelectors)
        {
            ListAudioDevices();
        }
    }

    [RelayCommand]
    private void CycleUserPresence()
    {
        (UserPresenceText, UserPresenceBrush) = UserPresenceText switch
        {
            "Online" => ("Ausente", "#facc15"),
            "Ausente" => ("Não Perturbe", "#ef4444"),
            "Não Perturbe" => ("Invisível", "#a1a1aa"),
            _ => ("Online", "#4ade80")
        };
    }

    [ObservableProperty]
    private string _selectedThemeMode = "Padrao";

    public string DefaultThemeBorderBrush => SelectedThemeMode == "Padrao" ? "#e65b6c" : "#38253a";
    public string GrayThemeBorderBrush => SelectedThemeMode == "Cinza" ? "#e65b6c" : "#38253a";
    public string DarkThemeBorderBrush => SelectedThemeMode == "Escuro" ? "#e65b6c" : "#38253a";
    public string LightThemeBorderBrush => SelectedThemeMode == "Claro" ? "#e65b6c" : "#38253a";

    private (string InactiveBg, string InactiveFg, string MutedBg) GetThemeButtonPalette() =>
        SelectedThemeMode switch
        {
            "Cinza" => ("#2b2d31", "#b5bac1", "#3b181d"),
            "Escuro" => ("#141417", "#a1a1aa", "#2b090c"),
            "Claro" => ("#f4eff6", "#4b3b54", "#fce4e8"),
            _ => ("#271927", "#d4c5d8", "#3b121c") // Padrao Corvus
        };

    private void RefreshMediaButtonsForTheme()
    {
        var (inactiveBg, inactiveFg, mutedBg) = GetThemeButtonPalette();

        if (!IsCameraEnabled)
        {
            CameraButtonBackground = inactiveBg;
            CameraButtonForeground = inactiveFg;
        }

        if (!IsScreenSharing)
        {
            ScreenShareBackground = inactiveBg;
            ScreenShareForeground = inactiveFg;
        }

        MicBackground = IsMuted ? mutedBg : inactiveBg;
        MicForeground = IsMuted ? "#ef4444" : inactiveFg;

        DeafenBackground = IsDeafened ? mutedBg : inactiveBg;
        DeafenForeground = IsDeafened ? "#ef4444" : inactiveFg;
    }

    partial void OnSelectedThemeModeChanged(string value)
    {
        OnPropertyChanged(nameof(DefaultThemeBorderBrush));
        OnPropertyChanged(nameof(GrayThemeBorderBrush));
        OnPropertyChanged(nameof(DarkThemeBorderBrush));
        OnPropertyChanged(nameof(LightThemeBorderBrush));
        RefreshMediaButtonsForTheme();
    }

    private void ApplyAndSaveTheme(string mode)
    {
        SelectedThemeMode = mode;
        RefreshMediaButtonsForTheme();
        var settings = CorvusSettingsService.Load();
        settings.ThemeMode = mode;
        CorvusSettingsService.Save(settings);
    }

    [RelayCommand]
    private void SelectDefaultTheme() => ApplyAndSaveTheme("Padrao");

    [RelayCommand]
    private void SelectGrayTheme() => ApplyAndSaveTheme("Cinza");

    [RelayCommand]
    private void SelectDarkTheme() => ApplyAndSaveTheme("Escuro");

    [RelayCommand]
    private void SelectLightTheme() => ApplyAndSaveTheme("Claro");

    [ObservableProperty]
    private bool _isAuthScreenVisible;

    [ObservableProperty]
    private bool _isRegisterMode = true;

    [ObservableProperty]
    private string _userEmail = "";

    [ObservableProperty]
    private string _authEmailInput = "";

    [ObservableProperty]
    private string _authUsernameInput = "";

    [ObservableProperty]
    private string _authPasswordInput = "";

    [ObservableProperty]
    private string _authStatusMessage = "";

    [ObservableProperty]
    private string _authStatusBrush = "#e65b6c";

    [ObservableProperty]
    private bool _isAuthBusy;

    public string UserEmailDisplayText =>
        string.IsNullOrWhiteSpace(UserEmail) ? "Sem e-mail vinculado" : UserEmail;

    public string LoginTabBackground => !IsRegisterMode ? "#9e293d" : "#271927";
    public string RegisterTabBackground => IsRegisterMode ? "#9e293d" : "#271927";
    public string AuthSubmitButtonText => IsAuthBusy
        ? "Conectando ao servidor..."
        : (IsRegisterMode ? "Criar Conta e Entrar" : "Entrar no Corvus");

    partial void OnUserEmailChanged(string value)
    {
        OnPropertyChanged(nameof(UserEmailDisplayText));
        OnPropertyChanged(nameof(UserHandleText));
    }

    partial void OnIsRegisterModeChanged(bool value)
    {
        OnPropertyChanged(nameof(LoginTabBackground));
        OnPropertyChanged(nameof(RegisterTabBackground));
        OnPropertyChanged(nameof(AuthSubmitButtonText));
        AuthStatusMessage = "";
    }

    partial void OnIsAuthBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(AuthSubmitButtonText));
    }

    [RelayCommand]
    private void SwitchToLoginTab()
    {
        IsRegisterMode = false;
    }

    [RelayCommand]
    private void SwitchToRegisterTab()
    {
        IsRegisterMode = true;
    }

    [RelayCommand]
    private async Task SubmitAuth()
    {
        if (IsAuthBusy)
        {
            return;
        }

        var email = AuthEmailInput.Trim();
        var username = AuthUsernameInput.Trim();
        var password = AuthPasswordInput;

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            AuthStatusBrush = "#ef4444";
            AuthStatusMessage = "Preencha seu e-mail e sua senha.";
            return;
        }

        if (IsRegisterMode && string.IsNullOrWhiteSpace(username))
        {
            AuthStatusBrush = "#ef4444";
            AuthStatusMessage = "Escolha um nome de usuário para sua conta.";
            return;
        }

        IsAuthBusy = true;
        AuthStatusBrush = "#a1a1aa";
        AuthStatusMessage = "Comunicando com o servidor Corvus...";

        try
        {
            AuthResult result;
            if (IsRegisterMode)
            {
                result = await _networkClient.RegisterAccountAsync(ServerAddress, email, username, password);
            }
            else
            {
                result = await _networkClient.LoginAccountAsync(ServerAddress, email, password);
            }

            if (!result.Ok)
            {
                if (ServerAddress.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
                    ServerAddress.StartsWith("127.0.0.1", StringComparison.OrdinalIgnoreCase))
                {
                    TryStartLocalServerInBackground();
                    await Task.Delay(1500);
                    result = IsRegisterMode
                        ? await _networkClient.RegisterAccountAsync(ServerAddress, email, username, password)
                        : await _networkClient.LoginAccountAsync(ServerAddress, email, password);
                }
            }

            if (!result.Ok)
            {
                AuthStatusBrush = "#ef4444";
                AuthStatusMessage = result.Message;
                return;
            }

            Username = string.IsNullOrWhiteSpace(result.Username) ? username : result.Username;
            UserEmail = string.IsNullOrWhiteSpace(result.Email) ? email : result.Email;
            if (!string.IsNullOrWhiteSpace(result.CustomStatus))
            {
                CustomStatusText = result.CustomStatus;
            }

            if (!string.IsNullOrWhiteSpace(result.AvatarBase64))
            {
                _userAvatarBase64 = result.AvatarBase64;
                try
                {
                    var bytes = Convert.FromBase64String(_userAvatarBase64);
                    using var ms = new System.IO.MemoryStream(bytes);
                    UserAvatarBitmap = new Bitmap(ms);
                }
                catch
                {
                }
            }

            var settings = CorvusSettingsService.Load();
            if (IsRegisterMode)
            {
                HasJoinedPrimaryServer = false;
                Servers.Clear();
                settings.HasJoinedServer = false;
                settings.JoinedServerName = "";
            }
            IsFriendsViewVisible = true;
            IsVoiceChannelStageVisible = false;
            ActiveDmTargetUser = null;
            ChatHeaderTitle = "Amigos";
            CurrentVoiceChannel = "Sem chamada";

            settings.Username = Username;
            settings.Email = UserEmail;
            settings.IsAuthenticated = true;
            settings.CustomStatus = CustomStatusText;
            settings.AvatarBase64 = _userAvatarBase64;
            settings.ServerAddress = ServerAddress;
            settings.ThemeMode = SelectedThemeMode;
            CorvusSettingsService.Save(settings);

            AuthPasswordInput = "";
            AuthStatusMessage = "";
            IsAuthScreenVisible = false;

            _ = AutoConnectOnStartupAsync();
        }
        catch (Exception ex)
        {
            AuthStatusBrush = "#ef4444";
            AuthStatusMessage = $"Erro ao autenticar: {ex.Message}";
        }
        finally
        {
            IsAuthBusy = false;
        }
    }

    [RelayCommand]
    private async Task LogoutAccount()
    {
        IsUserProfileCardOpen = false;
        IsAudioSettingsModalOpen = false;
        if (_networkClient.IsConnected)
        {
            await _networkClient.DisconnectAsync();
        }

        var settings = CorvusSettingsService.Load();
        settings.IsAuthenticated = false;
        CorvusSettingsService.Save(settings);
        _networkClient.ClearSessions();

        AuthEmailInput = UserEmail;
        AuthUsernameInput = Username;
        AuthPasswordInput = "";
        AuthStatusMessage = "";
        IsRegisterMode = false;
        IsAuthScreenVisible = true;
    }

    public void Dispose()
    {
        _sfx.StopDirectCallRinging();
        CancelDirectCallTimeout();
        _networkClient.Dispose();
        _voiceChatService.Dispose();
        _voiceNoteService.Dispose();
        _cameraService.Dispose();
        _streamAudioService.Dispose();
        _screenShareService.Dispose();
        _audioMonitorService.Dispose();
    }
}