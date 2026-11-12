using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Corvus.Models;

namespace Corvus.ViewModels;

public partial class MainViewModel
{
    private readonly Dictionary<string, string> _channelTopics = new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty]
    private bool _isChannelSettingsModalOpen;

    [ObservableProperty]
    private bool _isEditingVoiceChannel;

    [ObservableProperty]
    private string _editingChannelOriginalName = "";

    [ObservableProperty]
    private string _editingChannelName = "";

    [ObservableProperty]
    private string _editingChannelTopic = "";

    [ObservableProperty]
    private string _editingChannelSlowMode = "Desligado";

    [ObservableProperty]
    private int _editingChannelVisibilityIndex;

    [ObservableProperty]
    private int _editingVoiceBitrateKbps = 64;

    [ObservableProperty]
    private bool _isVoiceQualityAuto = true;

    [ObservableProperty]
    private int _editingVoiceUserLimit;

    public string EditingVoiceUserLimitLabel =>
        EditingVoiceUserLimit <= 0 ? "∞" : EditingVoiceUserLimit.ToString();

    partial void OnEditingVoiceUserLimitChanged(int value) =>
        OnPropertyChanged(nameof(EditingVoiceUserLimitLabel));

    public string[] SlowModeOptions { get; } =
    {
        "Desligado",
        "5 segundos",
        "10 segundos",
        "30 segundos",
        "1 minuto",
        "5 minutos"
    };

    public string EditingChannelHeader => IsEditingVoiceChannel
        ? $"🔊 {EditingChannelOriginalName}"
        : $"# {EditingChannelOriginalName}";

    public string EditingChannelSectionLabel => IsEditingVoiceChannel
        ? "Canais de Voz"
        : "Canais de Texto";

    partial void OnEditingChannelOriginalNameChanged(string value) =>
        OnPropertyChanged(nameof(EditingChannelHeader));

    partial void OnIsEditingVoiceChannelChanged(bool value)
    {
        OnPropertyChanged(nameof(EditingChannelHeader));
        OnPropertyChanged(nameof(EditingChannelSectionLabel));
    }

    [RelayCommand]
    private void OpenTextChannelSettings(TextChannelItem? channel)
    {
        if (channel is null)
        {
            return;
        }

        IsEditingVoiceChannel = false;
        EditingChannelOriginalName = channel.Name;
        EditingChannelName = channel.Name;
        EditingChannelTopic = _channelTopics.TryGetValue($"t:{channel.Name}", out var topic) ? topic : "";
        EditingChannelSlowMode = "Desligado";
        EditingChannelVisibilityIndex = 0;
        IsChannelSettingsModalOpen = true;
    }

    [RelayCommand]
    private void OpenVoiceChannelSettings(VoiceChannelGroup? channel)
    {
        if (channel is null)
        {
            return;
        }

        IsEditingVoiceChannel = true;
        EditingChannelOriginalName = channel.Name;
        EditingChannelName = channel.Name;
        EditingChannelTopic = _channelTopics.TryGetValue($"v:{channel.Name}", out var topic) ? topic : "";
        EditingChannelSlowMode = "Desligado";
        EditingChannelVisibilityIndex = 0;
        IsChannelSettingsModalOpen = true;
    }

    [RelayCommand]
    private void CloseChannelSettingsModal() => IsChannelSettingsModalOpen = false;

    [RelayCommand]
    private async Task SaveChannelSettings()
    {
        var oldName = EditingChannelOriginalName.Trim();
        var newName = EditingChannelName.Trim();
        if (string.IsNullOrEmpty(oldName) || string.IsNullOrEmpty(newName))
        {
            IsChannelSettingsModalOpen = false;
            return;
        }

        var prefix = IsEditingVoiceChannel ? "v:" : "t:";
        _channelTopics[$"{prefix}{newName}"] = EditingChannelTopic.Trim();

        if (!oldName.Equals(newName, StringComparison.OrdinalIgnoreCase))
        {
            if (_networkClient.IsConnected && IsCurrentUserAdmin)
            {
                await _networkClient.RenameChannelAsync(oldName, newName, IsEditingVoiceChannel);
            }
            else if (!IsEditingVoiceChannel)
            {
                var item = TextChannels.FirstOrDefault(c => c.Name.Equals(oldName, StringComparison.OrdinalIgnoreCase));
                if (item is not null)
                {
                    var idx = TextChannels.IndexOf(item);
                    TextChannels[idx] = new TextChannelItem
                    {
                        Name = newName,
                        IsSelected = item.IsSelected,
                        Background = item.Background,
                        Foreground = item.Foreground
                    };
                }
            }
            else
            {
                var group = VoiceChannels.FirstOrDefault(c => c.Name.Equals(oldName, StringComparison.OrdinalIgnoreCase));
                if (group is not null)
                {
                    var idx = VoiceChannels.IndexOf(group);
                    var replacement = new VoiceChannelGroup { Name = newName, Icon = group.Icon };
                    foreach (var m in group.Members) replacement.Members.Add(m);
                    VoiceChannels[idx] = replacement;
                }
            }

            if (!IsEditingVoiceChannel && ActiveTextChannel.Equals(oldName, StringComparison.OrdinalIgnoreCase))
            {
                ActiveTextChannel = newName;
                ChatHeaderTitle = newName;
            }
        }

        OnPropertyChanged(nameof(ChannelTopicText));
        IsChannelSettingsModalOpen = false;
    }

    [RelayCommand]
    private async Task DeleteEditingChannel()
    {
        if (!IsCurrentUserAdmin)
        {
            return;
        }

        if (IsEditingVoiceChannel)
        {
            var group = VoiceChannels.FirstOrDefault(c => c.Name.Equals(EditingChannelOriginalName, StringComparison.OrdinalIgnoreCase));
            await DeleteVoiceChannel(group);
        }
        else
        {
            var item = TextChannels.FirstOrDefault(c => c.Name.Equals(EditingChannelOriginalName, StringComparison.OrdinalIgnoreCase));
            await DeleteTextChannel(item);
        }

        IsChannelSettingsModalOpen = false;
    }
}
