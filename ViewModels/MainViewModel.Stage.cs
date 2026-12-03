using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Corvus.Models;

namespace Corvus.ViewModels;

public partial class MainViewModel
{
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
    private bool _isVoiceStageChatOpen;

    public string VoiceStageChatPlaceholder => $"Conversar em {StageChannelTitle}...";

    [RelayCommand]
    private void ToggleVoiceStageChat() => IsVoiceStageChatOpen = !IsVoiceStageChatOpen;

    [RelayCommand]
    private async Task OpenVoiceChannelChat(VoiceChannelGroup? channel)
    {
        if (channel is not null)
        {
            await JoinVoiceChannelAsync(channel.Name);
        }
        IsVoiceStageChatOpen = true;
    }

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

    [ObservableProperty]
    private bool _areCallControlsVisible = true;

    private long _lastCallUserActivityTicks = Environment.TickCount64;
    private Avalonia.Threading.DispatcherTimer? _callControlsHideTimer;

    public bool ShowDirectCallControlPills => AreCallControlsVisible || IsIncomingDirectCall;

    public string StageChannelTitle => _activeChannelName;

    public int VoiceStageColumn => IsVoiceStageFullscreen ? 0 : 3;

    public Avalonia.Thickness VoiceStageMargin => IsVoiceStageFullscreen
        ? new Avalonia.Thickness(0)
        : new Avalonia.Thickness(18, 12);

    public Avalonia.Thickness VoiceStageMediaMargin => new Avalonia.Thickness(0);

    public Avalonia.Thickness StageTileBorderThickness => IsVoiceStageFullscreen
        ? new Avalonia.Thickness(0)
        : new Avalonia.Thickness(2);

    public Avalonia.CornerRadius StageTileCornerRadius => IsVoiceStageFullscreen
        ? new Avalonia.CornerRadius(0)
        : new Avalonia.CornerRadius(10);

    public int VoiceStageColumnSpan => !IsVoiceChannelStageVisible
        ? 1
        : IsVoiceStageFullscreen ? 5 : 2;

    public bool IsScreenSharePickerVisible => IsScreenSharePanelVisible && !IsScreenSharing;

    public bool ShowInlineSharePreview => IsScreenSharing && !IsVoiceChannelStageVisible;

    public string StageShareButtonBackground => IsScreenSharing ? "#1d3b29" : "Transparent";

    public string StageShareIconFill => IsScreenSharing ? "#23a55a" : "#f4f4f5";

    public string StageMicButtonBackground => IsMuted ? "#3b1419" : "Transparent";

    public string StageMicIconFill => IsMuted ? "#ef4444" : "#f4f4f5";

    public string StageDeafenButtonBackground => IsDeafened ? "#3b1419" : "Transparent";

    public string StageDeafenIconFill => IsDeafened ? "#ef4444" : "#f4f4f5";

    public string StageCameraButtonBackground => IsCameraEnabled ? "#1d3b29" : "Transparent";

    public string StageCameraIconFill => IsCameraEnabled ? "#23a55a" : "#f4f4f5";

    public void NoteUserCallActivity()
    {
        _lastCallUserActivityTicks = Environment.TickCount64;
        if (!AreCallControlsVisible)
        {
            AreCallControlsVisible = true;
        }
        EnsureCallControlsHideTimer();
    }

    public void StopCallControlsHideTimer()
    {
        _callControlsHideTimer?.Stop();
        _callControlsHideTimer = null;
    }

    private void EnsureCallControlsHideTimer()
    {
        if (_callControlsHideTimer is not null)
        {
            if (!_callControlsHideTimer.IsEnabled)
            {
                _callControlsHideTimer.Start();
            }
            return;
        }

        _callControlsHideTimer = new Avalonia.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _callControlsHideTimer.Tick += (_, _) =>
        {
            var isAnyCallOrStreamActive =
                IsInVoiceCall ||
                IsVoiceChannelStageVisible ||
                IsDirectCallStageVisible ||
                IsWatchingRemoteStream ||
                IsScreenSharing ||
                IsStreamFullscreen ||
                IsStreamFloating;

            if (!isAnyCallOrStreamActive)
            {
                if (!AreCallControlsVisible)
                {
                    AreCallControlsVisible = true;
                }
                _callControlsHideTimer?.Stop();
                return;
            }

            if (IsIncomingDirectCall || IsVoiceStageMenuOpen || IsStreamSettingsPopupOpen)
            {
                if (!AreCallControlsVisible)
                {
                    AreCallControlsVisible = true;
                }
                _lastCallUserActivityTicks = Environment.TickCount64;
                return;
            }

            if (AreCallControlsVisible && Environment.TickCount64 - _lastCallUserActivityTicks >= 20_000)
            {
                AreCallControlsVisible = false;
            }
        };
        _callControlsHideTimer.Start();
    }

    partial void OnAreCallControlsVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowDirectCallControlPills));
        OnPropertyChanged(nameof(VoiceStageMediaMargin));
    }

    partial void OnIsIncomingDirectCallChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowDirectCallControlPills));
        if (value)
        {
            NoteUserCallActivity();
        }
    }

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
        OnPropertyChanged(nameof(StageMicButtonBackground));
        OnPropertyChanged(nameof(StageMicIconFill));
        OnPropertyChanged(nameof(StageDeafenButtonBackground));
        OnPropertyChanged(nameof(StageDeafenIconFill));
        OnPropertyChanged(nameof(StageCameraButtonBackground));
        OnPropertyChanged(nameof(StageCameraIconFill));
        OnPropertyChanged(nameof(ShowDirectCallControlPills));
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
        if (value)
        {
            NoteUserCallActivity();
        }
        else
        {
            _focusedStageTileId = null;
            IsVoiceStageFullscreen = false;
            IsVoiceChannelStageVisible = false;
            AreCallControlsVisible = true;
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
                var showCam = member.IsCameraOn && IsRemoteCameraActive && !remoteCameraAssigned &&
                              !_disabledVideoUsers.Contains(member.Username);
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

        if (tile.IsStream && !tile.IsLocal)
        {
            var switchingStreamer = !IsWatchingRemoteStream ||
                                    !string.Equals(_remoteStreamerName, tile.Username, StringComparison.OrdinalIgnoreCase);
            if (switchingStreamer)
            {
                var oldFrame = RemoteScreenFrame;
                RemoteScreenFrame = null;
                DisposeBitmapDeferred(oldFrame);
                _streamAudioService.StopViewerPlayback();

                _remoteStreamerName = tile.Username;
                _forceStageGridView = false;
                _focusedStageTileId = tile.Id;
                await WatchRemoteStream();
                RebuildStageTiles();
                return;
            }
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
        var visible = IsMessageForCurrentView(message);
        AddAndFilterMessage(message);

        if (!visible &&
            Environment.TickCount64 >= _suppressUnreadUntilTicks &&
            !message.Sender.Equals(Username, StringComparison.OrdinalIgnoreCase))
        {
            var isDm = !string.IsNullOrWhiteSpace(message.TargetUser) ||
                       message.Channel.StartsWith("dm:", StringComparison.OrdinalIgnoreCase);
            if (isDm)
            {
                var next = (_unreadDmCounts.TryGetValue(message.Sender, out var cur) ? cur : 0) + 1;
                _unreadDmCounts[message.Sender] = next;
                for (var i = 0; i < FriendsList.Count; i++)
                {
                    if (FriendsList[i].Username.Equals(message.Sender, StringComparison.OrdinalIgnoreCase))
                    {
                        FriendsList[i] = FriendsList[i] with { UnreadCount = next };
                        break;
                    }
                }
            }
            else
            {
                var chRaw = (message.Channel ?? "").Trim();
                var sepIdx = chRaw.IndexOf(":#", StringComparison.Ordinal);
                var srvId = sepIdx > 0 ? chRaw[..sepIdx] : "CORVUS";
                var chName = sepIdx > 0 ? chRaw[(sepIdx + 2)..] : chRaw.TrimStart('#');
                var activeSrvId = string.IsNullOrWhiteSpace(CurrentServerId) ? "CORVUS" : CurrentServerId.Trim();
                if (srvId.Equals(activeSrvId, StringComparison.OrdinalIgnoreCase))
                {
                    var chItem = TextChannels.FirstOrDefault(c => c.Name.Equals(chName, StringComparison.OrdinalIgnoreCase));
                    if (chItem is not null)
                    {
                        chItem.UnreadCount++;
                    }
                }
            }
        }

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
}
