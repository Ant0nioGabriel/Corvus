using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Corvus.Audio;
using Corvus.Models;
using Corvus.Network;
using Corvus.Services;
using Corvus.Video;

namespace Corvus.ViewModels;

/// <summary>
/// Coordenador principal do Corvus. Os módulos de domínio estão separados em arquivos parciais:
/// Chat, Voice, ScreenShare, Stage, Friends e Settings.
/// </summary>
public partial class MainViewModel : ViewModelBase, IDisposable
{
    private readonly SoundEffectsService _sfx = new();

    private static readonly IBrush DefaultActiveChannelBrush = new LinearGradientBrush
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

    private static readonly IBrush LightActiveChannelBrush = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
        GradientStops = new GradientStops
        {
            new GradientStop(Color.Parse("#ffffff"), 0.0),
            new GradientStop(Color.Parse("#fad1d8"), 0.45),
            new GradientStop(Color.Parse("#e86579"), 1.0)
        }
    };

    private IBrush CurrentActiveChannelBrush =>
        SelectedThemeMode == "Claro" ? LightActiveChannelBrush : DefaultActiveChannelBrush;

    private static readonly IBrush InactiveChannelBrush = Brushes.Transparent;

    private readonly AudioMonitorService _audioMonitorService = new();
    private readonly StreamAudioService _streamAudioService = new();
    private readonly VoiceChatService _voiceChatService = new();
    private readonly VoiceNoteService _voiceNoteService = new();
    private readonly CameraCaptureService _cameraService = new();
    private readonly ScreenShareService _screenShareService = new();
    private readonly CorvusNetworkClient _networkClient = new();
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private bool _isRestartingScreenShare;
    private CancellationTokenSource? _directCallTimeout;
    private string? _directCallId;
    private string? _directCallPeer;
    private bool _cancelDirectCallRequested;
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
    private readonly List<ChatMessage> _allMessages = new();
    private readonly Dictionary<string, int> _unreadDmCounts = new(StringComparer.OrdinalIgnoreCase);
    private long _suppressUnreadUntilTicks;
    public ObservableCollection<FriendItem> FriendsList { get; } = new();

    [ObservableProperty]
    private string _currentServerId = "CORVUS";

    private string CurrentScopedChannelKey =>
        $"{(string.IsNullOrWhiteSpace(CurrentServerId) ? "CORVUS" : CurrentServerId.Trim())}:#{ActiveTextChannel.Trim().ToLowerInvariant()}";

    private bool IsMessageForCurrentView(ChatMessage msg)
    {
        if (IsDirectMessageActive)
        {
            var peer = ActiveDmTargetUser?.Trim();
            if (string.IsNullOrEmpty(peer))
            {
                return false;
            }

            var isDmMessage = !string.IsNullOrWhiteSpace(msg.TargetUser) ||
                              msg.Channel.StartsWith("dm:", StringComparison.OrdinalIgnoreCase);
            if (!isDmMessage)
            {
                return false;
            }

            var target = !string.IsNullOrWhiteSpace(msg.TargetUser)
                ? msg.TargetUser.Trim()
                : msg.Channel["dm:".Length..].Trim();

            var fromMeToPeer = msg.Sender.Equals(Username, StringComparison.OrdinalIgnoreCase) &&
                               target.Equals(peer, StringComparison.OrdinalIgnoreCase);
            var fromPeerToMe = msg.Sender.Equals(peer, StringComparison.OrdinalIgnoreCase) &&
                               target.Equals(Username, StringComparison.OrdinalIgnoreCase);

            return fromMeToPeer || fromPeerToMe;
        }

        if (IsFriendsViewVisible)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(msg.TargetUser) ||
            msg.Channel.StartsWith("dm:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var msgChannel = (msg.Channel ?? "").Trim();
        var scopedKey = CurrentScopedChannelKey;
        if (msgChannel.Contains(":#", StringComparison.Ordinal))
        {
            return msgChannel.Equals(scopedKey, StringComparison.OrdinalIgnoreCase);
        }

        var isPrimaryServer = string.IsNullOrWhiteSpace(CurrentServerId) ||
                              CurrentServerId.Equals("CORVUS", StringComparison.OrdinalIgnoreCase);

        return isPrimaryServer &&
               msgChannel.TrimStart('#').Equals(ActiveTextChannel, StringComparison.OrdinalIgnoreCase);
    }

    private void AddAndFilterMessage(ChatMessage msg)
    {
        if (_allMessages.Any(m => m.MessageId.Equals(msg.MessageId, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        _allMessages.Add(msg);
        if (IsMessageForCurrentView(msg))
        {
            ChatMessages.Add(msg);
            if (msg.IsPinned)
            {
                RefreshPinnedMessages();
            }
        }
    }

    private void RefreshVisibleChatMessages()
    {
        ChatMessages.Clear();
        foreach (var msg in _allMessages)
        {
            if (IsMessageForCurrentView(msg))
            {
                ChatMessages.Add(msg);
            }
        }
        RefreshPinnedMessages();
    }

    internal static void DisposeBitmapDeferred(Bitmap? bitmap)
    {
        if (bitmap is null)
        {
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            try { bitmap.Dispose(); } catch { }
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    internal void ResetAccountState()
    {
        _allMessages.Clear();
        ChatMessages.Clear();
        PinnedMessages.Clear();
        _unreadDmCounts.Clear();
        FriendsList.Clear();
        Servers.Clear();
        CustomChannels.Clear();
        ActiveDmTargetUser = null;
        EditingMessage = null;
        ReplyingToMessage = null;
        ForwardingMessage = null;
        HasJoinedPrimaryServer = false;
        CurrentServerId = "CORVUS";
        CurrentServerName = "CORVUS";
        var oldAvatar = UserAvatarBitmap;
        UserAvatarBitmap = null;
        DisposeBitmapDeferred(oldAvatar);
        _userAvatarBase64 = null;
        _networkClient.ResetMessageSyncState();
    }

    [ObservableProperty]
    private bool _hasJoinedPrimaryServer;

    [ObservableProperty]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    private string _updateTooltipText = "Atualização disponível — Clique para atualizar e reiniciar";

    [ObservableProperty]
    private int _pingMs;

    public string PingDisplayText => IsConnectedToServer && PingMs > 0 ? $" • {PingMs} ms" : "";

    partial void OnPingMsChanged(int value) => OnPropertyChanged(nameof(PingDisplayText));

    partial void OnIsConnectedToServerChanged(bool value) => OnPropertyChanged(nameof(PingDisplayText));

    private Velopack.UpdateManager? _pendingUpdateManager;
    private Velopack.UpdateInfo? _pendingUpdate;

    [ObservableProperty]
    private bool _isMembersSidebarOpen = true;

    [ObservableProperty]
    private string _currentServerName = "CORVUS";

    [ObservableProperty]
    private string _onlineMembersHeader = "MEMBROS ONLINE — 0";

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
    private bool _isConnectedToServer;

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
    private string _searchQuery = "";

    [ObservableProperty]
    private string _serverAddress = CorvusUserSettings.DefaultCloudServer;

    [ObservableProperty]
    private string _serverConnectionStatus = "Offline (Servidor desconectado)";

    [ObservableProperty]
    private string _connectButtonText = "🔗 Conectar";

    public bool IsDirectMessageActive => !string.IsNullOrWhiteSpace(ActiveDmTargetUser);
    public bool IsDirectMessageContext => IsFriendsViewVisible || IsDirectMessageActive;
    public bool IsServerChannelContext => !IsDirectMessageContext;
    public bool ShowServerMembersSidebar => IsServerChannelContext && IsMembersSidebarOpen && !IsVoiceChannelStageVisible;
    public bool ShowChatFeedAndComposer => !IsFriendsViewVisible && !IsVoiceChannelStageVisible;

    public string ChannelTopicText => IsVoiceChannelStageVisible
        ? $"Canal de voz ativo em {CurrentServerName}"
        : (_channelTopics.TryGetValue($"t:{ActiveTextChannel}", out var topic) && !string.IsNullOrWhiteSpace(topic)
            ? topic
            : $"Este é um bom lugar para conversar em #{ActiveTextChannel}");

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
        NotifyStageControlsChanged();
        OnPropertyChanged(nameof(VoiceStageColumn));
        OnPropertyChanged(nameof(VoiceStageColumnSpan));
        if (!value)
        {
            IsVoiceStageMenuOpen = false;
        }
    }

    partial void OnActiveDmTargetUserChanged(string? value) => NotifyHeaderAndSidebarStateChanged();
    partial void OnIsFriendsViewVisibleChanged(bool value) => NotifyHeaderAndSidebarStateChanged();
    partial void OnIsMembersSidebarOpenChanged(bool value) => NotifyHeaderAndSidebarStateChanged();
    partial void OnActiveTextChannelChanged(string value) => NotifyHeaderAndSidebarStateChanged();
    partial void OnCurrentServerNameChanged(string value)
    {
        NotifyHeaderAndSidebarStateChanged();
        RefreshVisibleChatMessages();
    }
    partial void OnChatHeaderTitleChanged(string value) => NotifyHeaderAndSidebarStateChanged();

    [RelayCommand]
    private void ToggleMembersSidebar() => IsMembersSidebarOpen = !IsMembersSidebarOpen;

    public MainViewModel()
    {
        _selectedResolution = ResolutionOptions[0];
        _screenShareService.ShouldEncodeNetworkFrame = () => _networkClient.CanSendVideoFrame();
        _screenShareService.FrameCaptured += OnFrameCaptured;
        _screenShareService.EncodedJpegPacketReady += _networkClient.TrySendEncodedVideoPacket;
        _screenShareService.CaptureFailed += OnScreenShareFailed;
        _screenShareService.CaptureEnded += OnScreenShareEnded;
        _screenShareService.SharedWindowHandleChanged += hwnd =>
        {
            if (_screenShareService.IsSharing)
            {
                _streamAudioService.RestartLoopbackCapture(hwnd);
            }
        };

        _streamAudioService.AudioPacketCaptured += _networkClient.TrySendAudioPacket;
        _voiceChatService.VoicePacketCaptured += _networkClient.TrySendVoicePacket;
        _cameraService.FrameCaptured += frame => CurrentCameraFrame = frame;
        _cameraService.EncodedCameraPacketReady += _networkClient.TrySendCameraPacket;
        _cameraService.CameraUnavailable += reason =>
        {
            IsCameraEnabled = false;
            CurrentCameraFrame = null;
            RefreshMediaButtonsForTheme();
            ServerConnectionStatus = reason;
            _ = _networkClient.SetCameraStatusAsync(false);
        };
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
        _networkClient.ChatMessageReceived += HandleIncomingChatMessage;
        _networkClient.MessageEdited += HandleMessageEdited;
        _networkClient.MessageDeleted += HandleMessageDeleted;
        _networkClient.MessagePinned += HandleMessagePinned;
        _networkClient.MessageReactionsUpdated += HandleMessageReactionsUpdated;
        _networkClient.RoomStateUpdated += OnRoomStateUpdated;
        _networkClient.RemoteScreenFrameReceived += OnRemoteFrameReceived;
        _networkClient.RemoteCameraFrameReceived += frame =>
        {
            if (!IsInVoiceCall && !IsInDirectCall)
            {
                DisposeBitmapDeferred(frame);
                return;
            }

            var old = RemoteCameraFrame;
            RemoteCameraFrame = frame;
            IsRemoteCameraActive = true;
            DisposeBitmapDeferred(old);
        };
        _networkClient.FriendsStateUpdated += friends =>
        {
            FriendsList.Clear();
            foreach (var f in friends)
            {
                var unread = _unreadDmCounts.TryGetValue(f.Username, out var cnt) ? cnt : 0;
                FriendsList.Add(unread > 0 ? f with { UnreadCount = unread } : f);
            }
            OnPropertyChanged(nameof(DirectCallPeerAvatarBitmap));
            OnPropertyChanged(nameof(HasDirectCallPeerAvatar));
        };
        _networkClient.FriendRequestResultReceived += HandleFriendRequestResult;
        _networkClient.RemoteStreamAudioReceived += OnRemoteAudioReceived;
        _networkClient.RemoteTaggedVoiceReceived += OnRemoteTaggedVoiceReceived;
        _networkClient.RemoteTaggedOpusVoiceReceived += OnRemoteTaggedOpusVoiceReceived;
        _networkClient.JoinedServersUpdated += OnJoinedServersUpdated;
        _networkClient.PingUpdated += ms => PingMs = ms;
        _networkClient.DirectCallSignalReceived += HandleDirectCallSignal;
        _networkClient.ConnectionStatusChanged += status =>
        {
            ServerConnectionStatus = status;
            if (!_networkClient.IsConnected)
            {
                if (!_manualDisconnectRequested && !IsAuthScreenVisible && IsInVoiceCall && !IsInDirectCall && !string.IsNullOrWhiteSpace(_activeChannelName))
                {
                    _voiceChannelToRejoin = _activeChannelName;
                }

                _sfx.StopDirectCallRinging();
                CancelDirectCallTimeout();
                if (IsInVoiceCall && _manualDisconnectRequested)
                {
                    _sfx.PlayLeaveCall();
                }

                if (_screenShareService.IsSharing)
                {
                    _ = _screenShareService.StopAsync();
                }
                if (_cameraService.IsRunning || IsCameraEnabled)
                {
                    _ = _cameraService.StopAsync();
                    IsCameraEnabled = false;
                    CurrentCameraFrame = null;
                    RefreshMediaButtonsForTheme();
                }

                var oldCam = RemoteCameraFrame;
                RemoteCameraFrame = null;
                DisposeBitmapDeferred(oldCam);
                var oldRemoteScreen = RemoteScreenFrame;
                RemoteScreenFrame = null;
                DisposeBitmapDeferred(oldRemoteScreen);

                _streamAudioService.StopLoopbackCapture();
                _streamAudioService.StopViewerPlayback();
                _directCallId = null;
                _directCallPeer = null;
                IsDirectCallOverlayVisible = false;
                IsIncomingDirectCall = false;
                IsConnectedToServer = false;
                IsInDirectCall = false;
                IsInVoiceCall = false;
                IsScreenSharing = false;
                IsWatchingRemoteStream = false;
                IsRemoteCameraActive = false;
                _activeChannelName = "Catacumba Geral";
                UserStatusText = "Online";
                ConnectButtonText = "🔗 Conectar";
                CurrentVoiceChannel = "Sem chamada";
                _voiceChatService.StopCapture();
                _voiceChatService.StopPlayback();

                if (!_manualDisconnectRequested && !IsAuthScreenVisible)
                {
                    _ = EnsureAutoReconnectAsync();
                }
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

        _ = Task.Run(CheckForUpdatesAsync);
    }

    private bool _manualDisconnectRequested;
    private int _autoReconnectRunning;
    private string? _voiceChannelToRejoin;

    private Task? _updateDownloadTask;

    private async Task CheckForUpdatesAsync()
    {
        try
        {
            var probeMgr = new Velopack.UpdateManager(
                new Velopack.Sources.SimpleWebSource("https://github.com/Ant0nioGabriel/Corvus/raw/main/releases"));
            if (!probeMgr.IsInstalled)
            {
                return;
            }

            while (!IsUpdateAvailable)
            {
                var candidateUrls = new List<string>
                {
                    "https://github.com/Ant0nioGabriel/Corvus/raw/main/releases"
                };

                var addr = (ServerAddress ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(addr))
                {
                    var scheme = addr.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                 addr.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                        ? ""
                        : (addr.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
                           addr.StartsWith("127.0.0.1", StringComparison.OrdinalIgnoreCase)
                            ? "http://"
                            : "https://");
                    candidateUrls.Add($"{scheme}{addr.TrimEnd('/')}/updates");
                }

                foreach (var url in candidateUrls)
                {
                    try
                    {
                        var mgr = new Velopack.UpdateManager(new Velopack.Sources.SimpleWebSource(url));
                        var newVersion = await mgr.CheckForUpdatesAsync().ConfigureAwait(false);
                        if (newVersion is not null)
                        {
                            _pendingUpdateManager = mgr;
                            _pendingUpdate = newVersion;
                            _updateDownloadTask = mgr.DownloadUpdatesAsync(newVersion);

                            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            {
                                UpdateTooltipText = $"Atualização v{newVersion.TargetFullRelease.Version} disponível — Baixando...";
                                IsUpdateAvailable = true;
                                if (!_networkClient.IsConnected && !_manualDisconnectRequested && !IsAuthScreenVisible)
                                {
                                    _ = EnsureAutoReconnectAsync();
                                }
                            });

                            await _updateDownloadTask.ConfigureAwait(false);

                            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            {
                                UpdateTooltipText = $"Atualização v{newVersion.TargetFullRelease.Version} pronta — Clique para atualizar e reiniciar";
                            });
                            return;
                        }

                        // Respondeu sem atualização disponível: não precisa continuar no fallback neste ciclo
                        break;
                    }
                    catch
                    {
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    [RelayCommand]
    private async Task ApplyUpdateAndRestart()
    {
        if (_pendingUpdateManager is null || _pendingUpdate is null)
        {
            return;
        }

        if (_updateDownloadTask is not null && !_updateDownloadTask.IsCompleted)
        {
            UpdateTooltipText = $"Baixando atualização v{_pendingUpdate.TargetFullRelease.Version}...";
            try
            {
                await _updateDownloadTask;
            }
            catch
            {
                return;
            }
        }

        _pendingUpdateManager.ApplyUpdatesAndRestart(_pendingUpdate);
    }

    private async Task EnsureAutoReconnectAsync()
    {
        if (Interlocked.CompareExchange(ref _autoReconnectRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            while (!_networkClient.IsConnected && !_manualDisconnectRequested && !IsAuthScreenVisible)
            {
                await Task.Delay(2000);
                if (_networkClient.IsConnected || _manualDisconnectRequested || IsAuthScreenVisible)
                {
                    break;
                }

                try
                {
                    await ConnectToServerInternalAsync(isAutoReconnect: true);
                    break;
                }
                catch (SessionExpiredException)
                {
                    ServerConnectionStatus = "Sessão expirada. Faça login novamente.";
                    IsAuthScreenVisible = true;
                    break;
                }
                catch
                {
                    if (ServerAddress.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
                        ServerAddress.StartsWith("127.0.0.1", StringComparison.OrdinalIgnoreCase))
                    {
                        TryStartLocalServerInBackground();
                    }
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _autoReconnectRunning, 0);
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
            catch (SessionExpiredException)
            {
                ServerConnectionStatus = "Sessão expirada. Faça login novamente.";
                IsAuthScreenVisible = true;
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

        if (!_networkClient.IsConnected && !_manualDisconnectRequested && !IsAuthScreenVisible)
        {
            _ = EnsureAutoReconnectAsync();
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

    private async Task ConnectToServerInternalAsync(bool isAutoReconnect = false)
    {
        await _connectLock.WaitAsync();
        try
        {
            if (_networkClient.IsConnected)
            {
                return;
            }

            _manualDisconnectRequested = false;
            ServerConnectionStatus = isAutoReconnect ? "Reconectando..." : "Conectando...";
            if (!isAutoReconnect)
            {
                _allMessages.Clear();
                ChatMessages.Clear();
            }

            var candidates = await CorvusSettingsService.GetCandidateServersAsync(ServerAddress);
            Exception? lastConnectException = null;
            SessionExpiredException? expiredException = null;
            string? connectedCandidate = null;
            string? expiredCandidate = null;

            foreach (var candidate in candidates)
            {
                try
                {
                    await _networkClient.ConnectAsync(candidate, Username);
                    connectedCandidate = candidate;
                    break;
                }
                catch (SessionExpiredException ex)
                {
                    expiredException ??= ex;
                    expiredCandidate ??= candidate;
                }
                catch (Exception ex)
                {
                    lastConnectException = ex;
                }
            }

            if (connectedCandidate is null)
            {
                if (expiredException is not null && lastConnectException is null)
                {
                    if (!string.IsNullOrWhiteSpace(expiredCandidate) &&
                        !expiredCandidate.Contains("trycloudflare.com", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(ServerAddress, expiredCandidate, StringComparison.OrdinalIgnoreCase))
                    {
                        ServerAddress = expiredCandidate;
                    }
                    throw expiredException;
                }

                if (expiredException is not null &&
                    !string.IsNullOrWhiteSpace(expiredCandidate) &&
                    expiredCandidate.Equals(ServerAddress, StringComparison.OrdinalIgnoreCase))
                {
                    throw expiredException;
                }

                throw lastConnectException ?? (Exception?)expiredException ?? new InvalidOperationException("Nenhum servidor disponível no momento.");
            }

            _suppressUnreadUntilTicks = Environment.TickCount64 + 2500;

            if (!string.Equals(ServerAddress, connectedCandidate, StringComparison.OrdinalIgnoreCase))
            {
                ServerAddress = connectedCandidate;
                if (!connectedCandidate.Contains("trycloudflare.com", StringComparison.OrdinalIgnoreCase))
                {
                    var saved = CorvusSettingsService.Load();
                    saved.ServerAddress = connectedCandidate;
                    CorvusSettingsService.Save(saved);
                }
            }

            await _networkClient.UpdateProfileAsync(CustomStatusText, _userAvatarBase64);
            foreach (var srv in Servers)
            {
                if (!string.IsNullOrWhiteSpace(srv.ServerId) &&
                    !srv.ServerId.Equals("CORVUS", StringComparison.OrdinalIgnoreCase))
                {
                    await _networkClient.JoinServerScopeAsync(srv.ServerId, srv.Name);
                }
            }
            if (!string.IsNullOrWhiteSpace(CurrentServerId) &&
                !CurrentServerId.Equals("CORVUS", StringComparison.OrdinalIgnoreCase))
            {
                await _networkClient.JoinServerScopeAsync(CurrentServerId, CurrentServerName);
            }
            IsConnectedToServer = true;
            ConnectButtonText = "❌ Desconectar";

            var channelToRestore = _voiceChannelToRejoin;
            _voiceChannelToRejoin = null;
            if (!string.IsNullOrWhiteSpace(channelToRestore))
            {
                _activeChannelName = channelToRestore;
                await _networkClient.JoinChannelAsync(channelToRestore);
                StartVoiceCapture();
                IsInVoiceCall = true;
                UserStatusText = "Voz conectada";
                CurrentVoiceChannel = $"{channelToRestore} / {CurrentServerName}";
            }
            else
            {
                await _networkClient.LeaveVoiceCallAsync();
                IsInVoiceCall = false;
                UserStatusText = "Online";
                CurrentVoiceChannel = "Sem chamada";
            }
        }
        finally
        {
            _connectLock.Release();
        }
    }

    [RelayCommand]
    private async Task ToggleServerConnection()
    {
        try
        {
            if (_networkClient.IsConnected)
            {
                _manualDisconnectRequested = true;
                _voiceChannelToRejoin = null;
                await StopWatchingRemoteStream();
                if (IsScreenSharing)
                {
                    await ToggleScreenShare();
                }
                if (IsCameraEnabled)
                {
                    await _cameraService.StopAsync();
                    IsCameraEnabled = false;
                    CurrentCameraFrame = null;
                    RefreshMediaButtonsForTheme();
                    _ = _networkClient.SetCameraStatusAsync(false);
                }
                var oldCam = RemoteCameraFrame;
                RemoteCameraFrame = null;
                DisposeBitmapDeferred(oldCam);

                _streamAudioService.StopLoopbackCapture();
                _voiceChatService.StopCapture();
                _voiceChatService.StopPlayback();
                if (IsInDirectCall || IsDirectCallOverlayVisible)
                {
                    FinishDirectCallLocally();
                }
                else if (IsInVoiceCall)
                {
                    _sfx.PlayLeaveCall();
                    IsInVoiceCall = false;
                }

                await _networkClient.DisconnectAsync();
                IsConnectedToServer = false;
                IsVoiceChannelStageVisible = false;
                _activeChannelName = "Catacumba Geral";
                UserStatusText = "Online";
                ConnectButtonText = "🔗 Conectar";
                CurrentVoiceChannel = "Sem chamada";
                ServerConnectionStatus = "Desconectado.";
                IsSomeoneStreamingInChannel = false;
                ShowWatchStreamInvite = false;
            }
            else
            {
                _manualDisconnectRequested = false;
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
    private void CloseServerModal() => SetServerModalStep(0);

    [RelayCommand]
    private void GoToServerStep2() => SetServerModalStep(2);

    [RelayCommand]
    private void GoToServerStep3() => SetServerModalStep(3);

    [RelayCommand]
    private void GoToJoinServerStep()
    {
        NewServerName = "";
        NewServerAddress = "";
        SetServerModalStep(4);
    }

    [RelayCommand]
    private void BackServerModalStep() => SetServerModalStep(IsServerStep3 ? 2 : 1);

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
        string? parsedServerId = null;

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
                var rawParts = invite["corvus://convite/".Length..].Trim('/').Split('/');
                if (rawParts.Length >= 2)
                {
                    parsedServerId = Uri.UnescapeDataString(rawParts[0]);
                    parsedServerName = Uri.UnescapeDataString(rawParts[1]);
                }
                else if (rawParts.Length == 1 && !string.IsNullOrWhiteSpace(rawParts[0]))
                {
                    parsedServerName = Uri.UnescapeDataString(rawParts[0]);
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

        var newServerId = !string.IsNullOrWhiteSpace(parsedServerId)
            ? parsedServerId
            : $"SRV-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";

        var node = Servers.FirstOrDefault(s => s.ServerId.Equals(newServerId, StringComparison.OrdinalIgnoreCase));
        if (node is null)
        {
            node = new ServerNode(newServerId, name, addr, initials, NewServerIconPreview);
            Servers.Add(node);
        }

        CurrentServerId = newServerId;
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
        CurrentServerId = "CORVUS";
        CurrentServerName = "CORVUS";
        SelectTextChannel(string.IsNullOrWhiteSpace(ActiveTextChannel) ? "geral" : ActiveTextChannel);
        ServerAddress = CorvusUserSettings.DefaultCloudServer;
        if (!_networkClient.IsConnected)
        {
            try
            {
                await ConnectToServerInternalAsync();
            }
            catch (Exception ex)
            {
                IsConnectedToServer = false;
                ServerConnectionStatus = $"Falha ao conectar: {ex.Message}";
            }
        }
    }

    [RelayCommand]
    private async Task SelectServer(ServerNode? server)
    {
        if (server is null)
        {
            return;
        }

        CurrentServerId = string.IsNullOrWhiteSpace(server.ServerId) ? "CORVUS" : server.ServerId;
        CurrentServerName = server.Name.ToUpperInvariant();
        SelectTextChannel(string.IsNullOrWhiteSpace(ActiveTextChannel) ? "geral" : ActiveTextChannel);
        var targetAddr = string.IsNullOrWhiteSpace(server.Address) ? CorvusUserSettings.DefaultCloudServer : server.Address;
        if (!string.Equals(ServerAddress, targetAddr, StringComparison.OrdinalIgnoreCase) || !_networkClient.IsConnected)
        {
            try
            {
                ServerAddress = targetAddr;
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
        else
        {
            await _networkClient.JoinServerScopeAsync(CurrentServerId, CurrentServerName);
        }
    }

    private void OnJoinedServersUpdated(IReadOnlyList<(string ServerId, string Name)> servers)
    {
        foreach (var (serverId, name) in servers)
        {
            if (string.IsNullOrWhiteSpace(serverId) ||
                serverId.Equals("CORVUS", StringComparison.OrdinalIgnoreCase) ||
                Servers.Any(s => s.ServerId.Equals(serverId, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var displayName = string.IsNullOrWhiteSpace(name) ? serverId : name;
            var initials = string.Concat(
                displayName.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Take(2)
                    .Select(w => char.ToUpperInvariant(w[0])));
            if (string.IsNullOrEmpty(initials))
            {
                initials = "CV";
            }

            Servers.Add(new ServerNode(serverId, displayName, CorvusUserSettings.DefaultCloudServer, initials));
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

        if (textChannels.Count > 0)
        {
            SyncTextChannels(textChannels);
        }

        if (serverChannels.Count > 0)
        {
            SyncVoiceChannels(serverChannels);
        }
    }

    public void Dispose()
    {
        StopCallControlsHideTimer();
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
