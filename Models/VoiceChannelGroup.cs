using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Corvus.Models;

public partial class VoiceChannelGroup : ObservableObject
{
    public required string Name { get; init; }
    public required string Icon { get; init; }
    public ObservableCollection<RoomMember> Members { get; } = new();

    public VoiceChannelGroup()
    {
        Members.CollectionChanged += (_, _) => OnPropertyChanged(nameof(Title));
    }

    public string Title => $"{Icon} {Name} ({Members.Count}/4)";
}
