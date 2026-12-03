using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Corvus.Models;
using Corvus.Network;

namespace Corvus.ViewModels;

public partial class MainViewModel
{
    public ObservableCollection<VoiceChannelGroup> VoiceChannels { get; } = new()
    {
        new VoiceChannelGroup { Name = "Catacumba Geral", Icon = "🕯️" },
        new VoiceChannelGroup { Name = "Cripta dos Jogos", Icon = "🥀" }
    };

    private readonly Dictionary<string, string> _userPersonalNotes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _userFriendNicknames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _mutedSfxUsers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _disabledVideoUsers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _ignoredUsers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pinnedDmUsers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _favoriteUsers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _mutedNotificationUsers = new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty]
    private RoomMember? _selectedVolumeMember;

    [ObservableProperty]
    private bool _isMemberVolumePopupOpen;

    [ObservableProperty]
    private string _contextUserName = "";

    [ObservableProperty]
    private RoomMember? _contextUserMember;

    [ObservableProperty]
    private bool _isContextUserNoteBoxOpen;

    [ObservableProperty]
    private string _contextUserNoteText = "";

    [ObservableProperty]
    private bool _isContextUserNicknameBoxOpen;

    [ObservableProperty]
    private string _contextUserNicknameText = "";

    [ObservableProperty]
    private bool _isContextUserProfileOpen;

    public bool IsContextUserNotSelf =>
        !string.IsNullOrWhiteSpace(ContextUserName) &&
        !ContextUserName.Equals(Username, StringComparison.OrdinalIgnoreCase);

    public bool IsContextUserFriendOrPending =>
        !string.IsNullOrWhiteSpace(ContextUserName) &&
        FriendsList.Any(f => f.Username.Equals(ContextUserName, StringComparison.OrdinalIgnoreCase));

    public string ContextUserFriendActionText =>
        IsContextUserFriendOrPending ? "Desfazer amizade" : "Adicionar amigo";

    public string ContextUserPinDmText =>
        !string.IsNullOrWhiteSpace(ContextUserName) && _pinnedDmUsers.Contains(ContextUserName)
            ? "Desafixar"
            : "Fixar";

    public string ContextUserFavoriteText =>
        !string.IsNullOrWhiteSpace(ContextUserName) && _favoriteUsers.Contains(ContextUserName)
            ? "Remover dos favoritos"
            : "Adicionar aos favoritos";

    public string ContextUserMuteNotificationsText =>
        string.IsNullOrWhiteSpace(ContextUserName)
            ? "Silenciar notificações"
            : (_mutedNotificationUsers.Contains(ContextUserName)
                ? $"Reativar notificações de @{ContextUserName}"
                : $"Silenciar @{ContextUserName}");

    public double SelectedMemberVolumePercent
    {
        get
        {
            var target = !string.IsNullOrWhiteSpace(ContextUserName)
                ? ContextUserName
                : SelectedVolumeMember?.Username;
            return string.IsNullOrWhiteSpace(target)
                ? 100.0
                : Math.Round(_voiceChatService.GetParticipantVolume(target) * 100.0);
        }
        set
        {
            var target = !string.IsNullOrWhiteSpace(ContextUserName)
                ? ContextUserName
                : SelectedVolumeMember?.Username;
            if (!string.IsNullOrWhiteSpace(target))
            {
                var clamped = Math.Clamp(value, 0.0, 200.0);
                _voiceChatService.SetParticipantVolume(target, (float)(clamped / 100.0));
                OnPropertyChanged();
                OnPropertyChanged(nameof(ContextUserVolumeLabel));
            }
        }
    }

    public string ContextUserVolumeLabel => $"Volume do usuário ({SelectedMemberVolumePercent:0}%)";

    public bool ContextUserIsMuted
    {
        get => !string.IsNullOrWhiteSpace(ContextUserName) && _voiceChatService.IsParticipantMuted(ContextUserName);
        set
        {
            if (!string.IsNullOrWhiteSpace(ContextUserName))
            {
                _voiceChatService.SetParticipantMuted(ContextUserName, value);
                OnPropertyChanged();
            }
        }
    }

    public bool ContextUserMuteSoundEffects
    {
        get => !string.IsNullOrWhiteSpace(ContextUserName) && _mutedSfxUsers.Contains(ContextUserName);
        set
        {
            if (!string.IsNullOrWhiteSpace(ContextUserName))
            {
                if (value) _mutedSfxUsers.Add(ContextUserName);
                else _mutedSfxUsers.Remove(ContextUserName);
                OnPropertyChanged();
            }
        }
    }

    public bool ContextUserDisableVideo
    {
        get => !string.IsNullOrWhiteSpace(ContextUserName) && _disabledVideoUsers.Contains(ContextUserName);
        set
        {
            if (!string.IsNullOrWhiteSpace(ContextUserName))
            {
                if (value) _disabledVideoUsers.Add(ContextUserName);
                else _disabledVideoUsers.Remove(ContextUserName);
                OnPropertyChanged();
                RebuildStageTiles();
            }
        }
    }

    partial void OnContextUserNoteTextChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(ContextUserName))
        {
            _userPersonalNotes[ContextUserName] = value ?? "";
        }
    }

    partial void OnContextUserNicknameTextChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(ContextUserName))
        {
            _userFriendNicknames[ContextUserName] = value ?? "";
        }
    }

    public void PrepareUserContextMenu(string username, RoomMember? member = null)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return;
        }

        var resolvedMember = member ?? AllServerMembers.FirstOrDefault(m =>
            m.Username.Equals(username, StringComparison.OrdinalIgnoreCase));

        ContextUserName = username.Trim();
        ContextUserMember = resolvedMember;
        SelectedVolumeMember = resolvedMember;
        IsContextUserNoteBoxOpen = false;
        IsContextUserNicknameBoxOpen = false;
        ContextUserNoteText = _userPersonalNotes.TryGetValue(ContextUserName, out var note) ? note : "";
        ContextUserNicknameText = _userFriendNicknames.TryGetValue(ContextUserName, out var nick) ? nick : "";

        OnPropertyChanged(nameof(IsContextUserNotSelf));
        OnPropertyChanged(nameof(IsContextUserFriendOrPending));
        OnPropertyChanged(nameof(ContextUserFriendActionText));
        OnPropertyChanged(nameof(ContextUserPinDmText));
        OnPropertyChanged(nameof(ContextUserFavoriteText));
        OnPropertyChanged(nameof(ContextUserMuteNotificationsText));
        OnPropertyChanged(nameof(SelectedMemberVolumePercent));
        OnPropertyChanged(nameof(ContextUserVolumeLabel));
        OnPropertyChanged(nameof(ContextUserIsMuted));
        OnPropertyChanged(nameof(ContextUserMuteSoundEffects));
        OnPropertyChanged(nameof(ContextUserDisableVideo));
    }

    [RelayCommand]
    private void ContextUserMarkRead()
    {
        if (string.IsNullOrWhiteSpace(ContextUserName)) return;
        _unreadDmCounts.Remove(ContextUserName);
        for (var i = 0; i < FriendsList.Count; i++)
        {
            if (FriendsList[i].Username.Equals(ContextUserName, StringComparison.OrdinalIgnoreCase) &&
                FriendsList[i].UnreadCount > 0)
            {
                FriendsList[i] = FriendsList[i] with { UnreadCount = 0 };
                break;
            }
        }
        ServerConnectionStatus = $"Mensagens de {ContextUserName} marcadas como lidas.";
    }

    [RelayCommand]
    private void ContextUserTogglePinDm()
    {
        if (string.IsNullOrWhiteSpace(ContextUserName)) return;
        if (!_pinnedDmUsers.Add(ContextUserName))
        {
            _pinnedDmUsers.Remove(ContextUserName);
            ServerConnectionStatus = $"Conversa com {ContextUserName} desafixada.";
        }
        else
        {
            var idx = -1;
            for (var i = 0; i < FriendsList.Count; i++)
            {
                if (FriendsList[i].Username.Equals(ContextUserName, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
            if (idx > 0)
            {
                var item = FriendsList[idx];
                FriendsList.RemoveAt(idx);
                FriendsList.Insert(0, item);
            }
            ServerConnectionStatus = $"📌 Conversa com {ContextUserName} fixada no topo.";
        }
        OnPropertyChanged(nameof(ContextUserPinDmText));
    }

    [RelayCommand]
    private void ContextUserToggleFavorite()
    {
        if (string.IsNullOrWhiteSpace(ContextUserName)) return;
        if (!_favoriteUsers.Add(ContextUserName))
        {
            _favoriteUsers.Remove(ContextUserName);
            ServerConnectionStatus = $"{ContextUserName} removido dos favoritos.";
        }
        else
        {
            ServerConnectionStatus = $"⭐ {ContextUserName} adicionado aos favoritos.";
        }
        OnPropertyChanged(nameof(ContextUserFavoriteText));
    }

    [RelayCommand]
    private void ContextUserToggleNickname()
    {
        IsContextUserNicknameBoxOpen = !IsContextUserNicknameBoxOpen;
    }

    [RelayCommand]
    private void ContextUserCloseDm()
    {
        if (!string.IsNullOrWhiteSpace(ActiveDmTargetUser) &&
            (string.IsNullOrWhiteSpace(ContextUserName) ||
             ActiveDmTargetUser.Equals(ContextUserName, StringComparison.OrdinalIgnoreCase)))
        {
            OpenFriendsView();
        }
    }

    [RelayCommand]
    private void ContextUserShowVerificationCode()
    {
        var target = string.IsNullOrWhiteSpace(ContextUserName) ? Username : ContextUserName;
        var code = $"{ComputeUniqueUserTag(target, Username)}-{ComputeUniqueUserTag(Username, target)}";
        ServerConnectionStatus = $"🔒 Código de Verificação E2E com {target}: {code}";
    }

    [RelayCommand]
    private void ContextUserMuteNotifications()
    {
        if (string.IsNullOrWhiteSpace(ContextUserName)) return;
        if (!_mutedNotificationUsers.Add(ContextUserName))
        {
            _mutedNotificationUsers.Remove(ContextUserName);
            ServerConnectionStatus = $"🔔 Notificações de @{ContextUserName} reativadas.";
        }
        else
        {
            ServerConnectionStatus = $"🔕 Notificações de @{ContextUserName} silenciadas.";
        }
        OnPropertyChanged(nameof(ContextUserMuteNotificationsText));
    }

    [RelayCommand]
    private void ContextUserOpenPopout()
    {
        ContextUserViewProfile();
    }

    [RelayCommand]
    private void ContextUserViewProfile()
    {
        if (string.IsNullOrWhiteSpace(ContextUserName)) return;
        IsContextUserProfileOpen = true;
    }

    [RelayCommand]
    private void CloseContextUserProfile() => IsContextUserProfileOpen = false;

    [RelayCommand]
    private void ContextUserMention()
    {
        if (string.IsNullOrWhiteSpace(ContextUserName)) return;
        ChatInputText = string.IsNullOrWhiteSpace(ChatInputText)
            ? $"@{ContextUserName} "
            : $"{ChatInputText.TrimEnd()} @{ContextUserName} ";
    }

    [RelayCommand]
    private void ContextUserMessage()
    {
        if (string.IsNullOrWhiteSpace(ContextUserName)) return;
        var friend = FriendsList.FirstOrDefault(f => f.Username.Equals(ContextUserName, StringComparison.OrdinalIgnoreCase))
                     ?? new FriendItem(ContextUserName, "Online", true, "Amigo", "accepted");
        StartDirectMessage(friend);
    }

    [RelayCommand]
    private async Task ContextUserStartCall()
    {
        if (string.IsNullOrWhiteSpace(ContextUserName) || !IsContextUserNotSelf) return;
        ContextUserMessage();
        await StartDirectCall();
    }

    [RelayCommand]
    private void ContextUserToggleNote()
    {
        IsContextUserNoteBoxOpen = !IsContextUserNoteBoxOpen;
    }

    [RelayCommand]
    private async Task ContextUserInviteToServer()
    {
        if (string.IsNullOrWhiteSpace(ContextUserName)) return;
        await SendServerInviteToUserAsync(ContextUserName);
    }

    [RelayCommand]
    private async Task ContextUserAddFriend()
    {
        if (string.IsNullOrWhiteSpace(ContextUserName) || !IsContextUserNotSelf) return;
        if (IsContextUserFriendOrPending)
        {
            await RemoveFriendByUsernameAsync(ContextUserName);
            ServerConnectionStatus = $"Amizade com {ContextUserName} desfeita.";
        }
        else
        {
            NewFriendUsername = ContextUserName;
            await AddFriend();
        }
        OnPropertyChanged(nameof(IsContextUserFriendOrPending));
        OnPropertyChanged(nameof(ContextUserFriendActionText));
    }

    [RelayCommand]
    private void ContextUserIgnore()
    {
        if (string.IsNullOrWhiteSpace(ContextUserName) || !IsContextUserNotSelf) return;
        if (_ignoredUsers.Contains(ContextUserName))
        {
            _ignoredUsers.Remove(ContextUserName);
            _voiceChatService.SetParticipantMuted(ContextUserName, false);
            ServerConnectionStatus = $"{ContextUserName} deixou de ser ignorado.";
        }
        else
        {
            _ignoredUsers.Add(ContextUserName);
            _voiceChatService.SetParticipantMuted(ContextUserName, true);
            ServerConnectionStatus = $"{ContextUserName} foi silenciado/ignorado.";
        }
        OnPropertyChanged(nameof(ContextUserIsMuted));
    }

    [RelayCommand]
    private async Task ContextUserBlock()
    {
        if (string.IsNullOrWhiteSpace(ContextUserName) || !IsContextUserNotSelf) return;
        _ignoredUsers.Add(ContextUserName);
        _voiceChatService.SetParticipantMuted(ContextUserName, true);
        await RemoveFriendByUsernameAsync(ContextUserName);
        ServerConnectionStatus = $"🚫 {ContextUserName} foi bloqueado.";
        OnPropertyChanged(nameof(ContextUserIsMuted));
    }

    [RelayCommand]
    private async Task ContextUserToggleRole()
    {
        if (ContextUserMember is not null && IsCurrentUserAdmin)
        {
            await PromoteOrDemoteMember(ContextUserMember);
        }
    }

    [RelayCommand]
    private async Task ContextUserKick()
    {
        if (ContextUserMember is not null && IsCurrentUserAdmin)
        {
            await KickMember(ContextUserMember);
        }
    }

    public string GetContextUserUniqueId()
    {
        var target = string.IsNullOrWhiteSpace(ContextUserName) ? Username : ContextUserName;
        return $"{target.ToLowerInvariant().Replace(" ", "")}#{ComputeUniqueUserTag(target, target)}";
    }

    public string GetContextChannelUniqueId()
    {
        if (IsDirectMessageActive && !string.IsNullOrWhiteSpace(ActiveDmTargetUser))
        {
            return $"dm:{ActiveDmTargetUser.ToLowerInvariant()}#{ComputeUniqueUserTag(ActiveDmTargetUser, Username)}";
        }
        return $"{CurrentServerName.ToLowerInvariant()}:#{ActiveTextChannel.ToLowerInvariant()}";
    }

    public string SelectedVolumeMemberTitle =>
        SelectedVolumeMember is null ? "" : $"Volume de {SelectedVolumeMember.Username}";

    partial void OnSelectedVolumeMemberChanged(RoomMember? value)
    {
        OnPropertyChanged(nameof(SelectedMemberVolumePercent));
        OnPropertyChanged(nameof(SelectedVolumeMemberTitle));
    }

    [RelayCommand]
    private void OpenMemberVolume(RoomMember? member)
    {
        if (member is null || member.Username.Equals(Username, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        PrepareUserContextMenu(member.Username, member);
        IsMemberVolumePopupOpen = true;
    }

    [RelayCommand]
    private void CloseMemberVolumePopup() => IsMemberVolumePopupOpen = false;

    [ObservableProperty]
    private bool _isVoiceChannelStageVisible;

    [ObservableProperty]
    private string _voiceInviteButtonText = "Convidar para voz";

    [ObservableProperty]
    private bool _isInVoiceCall;

    [ObservableProperty]
    private string _userStatusText = "Online";

    [ObservableProperty]
    private string _currentVoiceChannel = "Sem chamada";

    [ObservableProperty]
    private string _catacumbaChannelTitle = "🕯️ Catacumba Geral (0/4)";

    [ObservableProperty]
    private string _criptaChannelTitle = "🥀 Cripta dos Jogos (0/4)";

    [ObservableProperty]
    private bool _isCreateChannelBoxVisible;

    [ObservableProperty]
    private string _newChannelName = "";

    [ObservableProperty]
    private bool _isDirectCallOverlayVisible;

    [ObservableProperty]
    private bool _isIncomingDirectCall;

    [ObservableProperty]
    private bool _isInDirectCall;

    [ObservableProperty]
    private string _directCallStatusText = "";

    [ObservableProperty]
    private bool _isCameraEnabled;

    [ObservableProperty]
    private WriteableBitmap? _currentCameraFrame;

    [ObservableProperty]
    private Bitmap? _remoteCameraFrame;

    [ObservableProperty]
    private bool _isRemoteCameraActive;

    [ObservableProperty]
    private string _cameraButtonBackground = "#121214";

    [ObservableProperty]
    private string _cameraButtonForeground = "#a1a1aa";

    [ObservableProperty]
    private bool _isMuted;

    [ObservableProperty]
    private string _micBackground = "#271927";

    [ObservableProperty]
    private string _micForeground = "#d4c5d8";

    [ObservableProperty]
    private string _micStatusText = "Ativo";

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

    public bool IsDirectCallStageVisible => IsDirectCallOverlayVisible || IsInDirectCall;
    public string DirectCallPeerName => _directCallPeer ?? ActiveDmTargetUser ?? "Amigo";

    public Bitmap? DirectCallPeerAvatarBitmap
    {
        get
        {
            var peer = DirectCallPeerName;
            if (string.IsNullOrWhiteSpace(peer)) return null;
            var friend = FriendsList.FirstOrDefault(f => f.Username.Equals(peer, StringComparison.OrdinalIgnoreCase));
            if (friend?.AvatarBitmap is not null) return friend.AvatarBitmap;
            var member = AllServerMembers.FirstOrDefault(m => m.Username.Equals(peer, StringComparison.OrdinalIgnoreCase));
            return member?.AvatarBitmap;
        }
    }

    public bool HasDirectCallPeerAvatar => DirectCallPeerAvatarBitmap is not null;

    partial void OnIsDirectCallOverlayVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(IsDirectCallStageVisible));
        OnPropertyChanged(nameof(DirectCallPeerName));
        OnPropertyChanged(nameof(DirectCallPeerAvatarBitmap));
        OnPropertyChanged(nameof(HasDirectCallPeerAvatar));
    }

    partial void OnIsInDirectCallChanged(bool value)
    {
        OnPropertyChanged(nameof(IsDirectCallStageVisible));
        OnPropertyChanged(nameof(DirectCallPeerName));
        OnPropertyChanged(nameof(DirectCallPeerAvatarBitmap));
        OnPropertyChanged(nameof(HasDirectCallPeerAvatar));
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
            IsInVoiceCall = false;
            IsVoiceChannelStageVisible = false;
            ActiveVoiceChannelMembers.Clear();
            _activeChannelName = "Catacumba Geral";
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
    private async Task StartDirectCall()
    {
        var targetUser = ActiveDmTargetUser?.Trim();
        if (string.IsNullOrEmpty(targetUser) || IsDirectCallOverlayVisible || IsInDirectCall)
        {
            return;
        }

        if (!_networkClient.IsConnected)
        {
            ServerConnectionStatus = "Conecte-se ao servidor antes de iniciar uma ligação.";
            return;
        }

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

        AddAndFilterMessage(new ChatMessage(
            Username,
            CurrentUserRoleText,
            $"dm:{targetUser}",
            $"📞 {Username} iniciou uma chamada.",
            DateTime.Now.ToString("HH:mm"),
            TargetUser: targetUser));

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

        ClearPendingDirectCallOnly();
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

        ClearPendingDirectCallOnly();
    }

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
                    ClearPendingDirectCallOnly();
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

                ServerConnectionStatus = signal.Message;
                if (IsInDirectCall)
                {
                    FinishDirectCallLocally();
                }
                else
                {
                    ClearPendingDirectCallOnly();
                }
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
                if (IsInDirectCall)
                {
                    FinishDirectCallLocally();
                }
                else
                {
                    ClearPendingDirectCallOnly();
                }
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
            if (_directCallId != callId || !IsDirectCallOverlayVisible || IsInDirectCall)
            {
                return;
            }

            if (!callId.StartsWith("local-", StringComparison.Ordinal) && _networkClient.IsConnected)
            {
                RememberCancelledDirectCall(callId);
                await _networkClient.CancelDirectCallAsync(callId);
            }
            ServerConnectionStatus = "Ninguém atendeu à ligação.";
            ClearPendingDirectCallOnly();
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

    private void ClearPendingDirectCallOnly()
    {
        _sfx.StopDirectCallRinging();
        CancelDirectCallTimeout();
        _directCallId = null;
        _directCallPeer = null;
        _cancelDirectCallRequested = false;
        IsDirectCallOverlayVisible = false;
        IsIncomingDirectCall = false;
        if (!IsInVoiceCall)
        {
            UserStatusText = "Online";
            CurrentVoiceChannel = "Sem chamada";
        }
        OnPropertyChanged(nameof(DirectCallPeerName));
    }

    private void FinishDirectCallLocally()
    {
        if (IsScreenSharing)
        {
            _ = ToggleScreenShare();
        }
        if (IsWatchingRemoteStream)
        {
            _ = StopWatchingRemoteStream();
        }
        if (IsCameraEnabled)
        {
            _ = _cameraService.StopAsync();
            IsCameraEnabled = false;
            CurrentCameraFrame = null;
            RefreshMediaButtonsForTheme();
            _ = _networkClient.SetCameraStatusAsync(false);
        }

        var oldCam = RemoteCameraFrame;
        RemoteCameraFrame = null;
        DisposeBitmapDeferred(oldCam);

        _streamAudioService.StopLoopbackCapture();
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
        _activeChannelName = "Catacumba Geral";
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
        if (string.IsNullOrWhiteSpace(channelName))
        {
            return;
        }

        if (!_networkClient.IsConnected)
        {
            try
            {
                ServerConnectionStatus = "Conectando ao servidor para entrar na voz...";
                await ConnectToServerInternalAsync();
            }
            catch (SessionExpiredException)
            {
                ServerConnectionStatus = "Sua sessão expirou. Faça login novamente.";
                IsAuthScreenVisible = true;
                return;
            }
            catch (Exception ex)
            {
                ServerConnectionStatus = $"Falha ao conectar: {ex.Message}";
                return;
            }
        }

        if (IsInDirectCall || IsDirectCallOverlayVisible)
        {
            await CancelDirectCall();
        }

        var alreadyInThisChannel = IsInVoiceCall &&
                                   string.Equals(_activeChannelName, channelName, StringComparison.OrdinalIgnoreCase);

        if (!alreadyInThisChannel)
        {
            var rejoiningCall = !IsInVoiceCall;
            await StopWatchingRemoteStream();
            try
            {
                await _networkClient.JoinChannelAsync(channelName);
            }
            catch
            {
            }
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

        ActiveDmTargetUser = null;
        EditingMessage = null;
        IsFriendsViewVisible = false;
        IsVoiceChannelStageVisible = true;
        ChatHeaderTitle = channelName;
        RefreshTextChannelBrushes();
        RefreshVisibleChatMessages();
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
        $"corvus://convite/{Uri.EscapeDataString(string.IsNullOrWhiteSpace(CurrentServerId) ? "CORVUS" : CurrentServerId)}/{Uri.EscapeDataString(string.IsNullOrWhiteSpace(CurrentServerName) ? "CORVUS" : CurrentServerName)}";

    [RelayCommand]
    private async Task CopyVoiceInvite()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime { MainWindow.Clipboard: { } clipboard })
        {
            try
            {
                await clipboard.SetTextAsync(CurrentServerInviteLink);
            }
            catch
            {
            }
        }

        VoiceInviteButtonText = "✓ Convite copiado!";
        await Task.Delay(2200);
        VoiceInviteButtonText = "Convidar para voz";
    }

    private void RefreshActiveVoiceChannelMembers()
    {
        if (!IsInVoiceCall)
        {
            ActiveVoiceChannelMembers.Clear();
            return;
        }

        IEnumerable<RoomMember> source = _activeChannelName switch
        {
            "Catacumba Geral" => CatacumbaMembers,
            "Cripta dos Jogos" => CriptaMembers,
            _ => CustomChannels.FirstOrDefault(c => c.Name.Equals(_activeChannelName, StringComparison.OrdinalIgnoreCase))?.Members
                 ?? Enumerable.Empty<RoomMember>()
        };

        var desired = source.ToList();
        if (desired.Count == 0)
        {
            desired.Add(new RoomMember(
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

        SyncRoomMembers(ActiveVoiceChannelMembers, desired);
        RebuildStageTiles();
    }

    private void StartVoiceCapture()
    {
        _voiceChatService.IsMuted = IsMuted;
        _voiceChatService.IsDeafened = IsDeafened;
        _voiceChatService.NoiseSuppressionEnabled = IsNoiseSuppressionEnabled;
        _voiceChatService.Gain = (float)AudioGain;
        _voiceChatService.StartCapture(SelectedInputDevice?.Index);
    }

    [RelayCommand]
    private void ToggleCreateChannelBox()
    {
        IsCreateChannelBoxVisible = !IsCreateChannelBoxVisible;
    }

    [RelayCommand]
    private async Task DeleteVoiceChannel(VoiceChannelGroup? channel)
    {
        if (channel is null || VoiceChannels.Count <= 1 || !IsCurrentUserAdmin)
        {
            return;
        }

        if (_networkClient.IsConnected)
        {
            await _networkClient.DeleteChannelAsync(channel.Name, isVoice: true);
        }
        else
        {
            VoiceChannels.Remove(channel);
        }
    }

    private void SyncVoiceChannels(IReadOnlyList<string> serverVoiceChannels)
    {
        var existingNames = VoiceChannels.Select(c => c.Name).ToList();
        if (existingNames.SequenceEqual(serverVoiceChannels, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var oldMembersByChannel = VoiceChannels.ToDictionary(
            c => c.Name,
            c => c.Members.ToList(),
            StringComparer.OrdinalIgnoreCase);

        VoiceChannels.Clear();
        foreach (var ch in serverVoiceChannels)
        {
            var icon = ch.Equals("Catacumba Geral", StringComparison.OrdinalIgnoreCase)
                ? "🕯️"
                : ch.Equals("Cripta dos Jogos", StringComparison.OrdinalIgnoreCase)
                    ? "🥀"
                    : "🔊";
            var group = new VoiceChannelGroup { Name = ch, Icon = icon };
            if (oldMembersByChannel.TryGetValue(ch, out var oldMembers))
            {
                foreach (var m in oldMembers)
                {
                    group.Members.Add(m);
                }
            }
            VoiceChannels.Add(group);
        }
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
        else if (!VoiceChannels.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            VoiceChannels.Add(new VoiceChannelGroup { Name = name, Icon = "🌙" });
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

    private static void SyncRoomMembers(ObservableCollection<RoomMember> target, IReadOnlyList<RoomMember> desired)
    {
        if (target.Count == desired.Count && target.SequenceEqual(desired))
        {
            return;
        }

        if (target.Count == desired.Count)
        {
            for (var i = 0; i < desired.Count; i++)
            {
                if (!Equals(target[i], desired[i]))
                {
                    target[i] = desired[i];
                }
            }
            return;
        }

        target.Clear();
        foreach (var item in desired)
        {
            target.Add(item);
        }
    }

    private void OnRoomStateUpdated(IReadOnlyList<RoomMember> members)
    {
        SyncRoomMembers(AllServerMembers, members);

        var catacumbaDesired = new List<RoomMember>();
        var criptaDesired = new List<RoomMember>();
        var desiredByChannel = new Dictionary<string, List<RoomMember>>(StringComparer.OrdinalIgnoreCase);

        foreach (var member in members)
        {
            if (string.IsNullOrEmpty(member.Channel) ||
                member.Channel.StartsWith("direct-call:", StringComparison.Ordinal))
            {
                continue;
            }

            if (!desiredByChannel.TryGetValue(member.Channel, out var list))
            {
                list = new List<RoomMember>();
                desiredByChannel[member.Channel] = list;
            }
            list.Add(member);

            if (member.Channel == "Cripta dos Jogos")
            {
                criptaDesired.Add(member);
            }
            else if (member.Channel == "Catacumba Geral")
            {
                catacumbaDesired.Add(member);
            }
        }

        foreach (var kvp in desiredByChannel)
        {
            var dynamicGroup = VoiceChannels.FirstOrDefault(c =>
                c.Name.Equals(kvp.Key, StringComparison.OrdinalIgnoreCase));
            if (dynamicGroup is null)
            {
                dynamicGroup = new VoiceChannelGroup { Name = kvp.Key, Icon = "🔊" };
                VoiceChannels.Add(dynamicGroup);
            }
            SyncRoomMembers(dynamicGroup.Members, kvp.Value);

            if (!kvp.Key.Equals("Cripta dos Jogos", StringComparison.OrdinalIgnoreCase) &&
                !kvp.Key.Equals("Catacumba Geral", StringComparison.OrdinalIgnoreCase))
            {
                var customGroup = CustomChannels.FirstOrDefault(c =>
                    c.Name.Equals(kvp.Key, StringComparison.OrdinalIgnoreCase));
                if (customGroup is null)
                {
                    customGroup = new VoiceChannelGroup { Name = kvp.Key, Icon = "🔊" };
                    CustomChannels.Add(customGroup);
                }
                SyncRoomMembers(customGroup.Members, kvp.Value);
            }
        }

        foreach (var ch in VoiceChannels)
        {
            if (!desiredByChannel.ContainsKey(ch.Name))
            {
                SyncRoomMembers(ch.Members, Array.Empty<RoomMember>());
            }
        }

        foreach (var custom in CustomChannels)
        {
            if (!desiredByChannel.ContainsKey(custom.Name))
            {
                SyncRoomMembers(custom.Members, Array.Empty<RoomMember>());
            }
        }

        SyncRoomMembers(CatacumbaMembers, catacumbaDesired);
        SyncRoomMembers(CriptaMembers, criptaDesired);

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
            DisposeBitmapDeferred(oldCam);
        }

        var selectedStreamer = !string.IsNullOrWhiteSpace(_remoteStreamerName)
            ? members.FirstOrDefault(m =>
                m.Username.Equals(_remoteStreamerName, StringComparison.OrdinalIgnoreCase) &&
                m.IsStreaming &&
                (m.Channel == _activeChannelName ||
                 (IsInDirectCall && m.Channel.StartsWith("direct-call:", StringComparison.Ordinal))))
            : activeStreamer;

        if (IsWatchingRemoteStream && selectedStreamer is null)
        {
            IsWatchingRemoteStream = false;
            _remoteStreamerName = null;
            var oldFrame = RemoteScreenFrame;
            RemoteScreenFrame = null;
            DisposeBitmapDeferred(oldFrame);
            _streamAudioService.StopViewerPlayback();
        }

        if (activeStreamer is not null)
        {
            IsSomeoneStreamingInChannel = true;
            RemoteStreamerLabel = $"{(selectedStreamer ?? activeStreamer).Username} está transmitindo";
            ShowWatchStreamInvite = !IsWatchingRemoteStream && !IsScreenSharing;
        }
        else
        {
            IsSomeoneStreamingInChannel = false;
            ShowWatchStreamInvite = false;
            _remoteStreamerName = null;
            if (IsWatchingRemoteStream)
            {
                IsWatchingRemoteStream = false;
                var oldFrame = RemoteScreenFrame;
                RemoteScreenFrame = null;
                DisposeBitmapDeferred(oldFrame);
                _streamAudioService.StopViewerPlayback();
            }
        }
    }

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

    private void OnRemoteTaggedVoiceReceived(string? senderUsername, byte[] data, int offset, int count)
    {
        if (IsInVoiceCall)
        {
            _voiceChatService.PlayIncomingVoicePacket(data, offset, count, senderUsername);
        }
    }

    private void OnRemoteTaggedOpusVoiceReceived(string? senderUsername, byte[] data, int offset, int count)
    {
        if (IsInVoiceCall)
        {
            _voiceChatService.PlayIncomingOpusPacket(data, offset, count, senderUsername);
        }
    }

    [RelayCommand]
    private void ToggleNoiseSuppressionPopup()
    {
        IsNoiseSuppressionPopupOpen = !IsNoiseSuppressionPopupOpen;
        NoiseSuppressionButtonBackground = IsNoiseSuppressionPopupOpen ? "#2b090c" : "Transparent";
    }

    [RelayCommand]
    private void ToggleMicTest() => ToggleAudioMonitor();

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
}
