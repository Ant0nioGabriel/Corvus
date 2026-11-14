using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Corvus.Models;

namespace Corvus.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty]
    private bool _isFriendsViewVisible = true;

    [ObservableProperty]
    private string _newFriendUsername = "";

    [ObservableProperty]
    private string? _activeDmTargetUser;

    [ObservableProperty]
    private string _friendActionFeedbackText = "";

    [ObservableProperty]
    private bool _hasFriendActionFeedback;

    [ObservableProperty]
    private bool _isServerInviteModalOpen;

    [ObservableProperty]
    private string _inviteSearchQuery = "";

    public System.Collections.Generic.IEnumerable<FriendItem> FilteredInviteFriends
    {
        get
        {
            var query = (InviteSearchQuery ?? "").Trim();
            var serverUsernames = AllServerMembers
                .Select(m => m.Username)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return FriendsList.Where(f =>
                f.IsAccepted &&
                !serverUsernames.Contains(f.Username) &&
                (string.IsNullOrEmpty(query) ||
                 f.Username.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }
    }

    partial void OnInviteSearchQueryChanged(string value) =>
        OnPropertyChanged(nameof(FilteredInviteFriends));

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
        InviteSearchQuery = "";
        OnPropertyChanged(nameof(FilteredInviteFriends));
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
            await _networkClient.SendChatMessageAsync(
                messageText,
                targetUser: targetUsername,
                channel: $"dm:{targetUsername}");
        }
        else
        {
            AddAndFilterMessage(new ChatMessage(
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
        var serverId = message?.InvitedServerId;
        if (string.IsNullOrWhiteSpace(serverId))
        {
            serverId = "CORVUS";
        }

        var serverName = message?.InvitedServerName;
        if (string.IsNullOrWhiteSpace(serverName))
        {
            serverName = "CORVUS";
        }

        if (serverId.Equals("CORVUS", StringComparison.OrdinalIgnoreCase))
        {
            HasJoinedPrimaryServer = true;
            CurrentServerId = "CORVUS";
            CurrentServerName = "CORVUS";
            SaveJoinedServerSetting(CurrentServerName);
            await SelectPrimaryServer();
            return;
        }

        var existing = Servers.FirstOrDefault(s =>
            s.ServerId.Equals(serverId, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            var initials = string.Concat(
                serverName.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Take(2)
                    .Select(w => char.ToUpperInvariant(w[0])));
            if (string.IsNullOrEmpty(initials))
            {
                initials = "CV";
            }

            existing = new ServerNode(serverId, serverName, Corvus.Services.CorvusUserSettings.DefaultCloudServer, initials);
            Servers.Add(existing);
        }

        SaveJoinedServerSetting(serverName.ToUpperInvariant());
        await SelectServer(existing);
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
        _unreadDmCounts.Remove(friend.Username);
        for (var i = 0; i < FriendsList.Count; i++)
        {
            if (FriendsList[i].Username.Equals(friend.Username, StringComparison.OrdinalIgnoreCase) &&
                FriendsList[i].UnreadCount > 0)
            {
                FriendsList[i] = FriendsList[i] with { UnreadCount = 0 };
                break;
            }
        }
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
        RefreshVisibleChatMessages();
    }
}
