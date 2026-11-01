using System.Collections.ObjectModel;

namespace Corvus.Models;

public sealed class VoiceChannelGroup
{
    public required string Name { get; init; }
    public required string Icon { get; init; }
    public ObservableCollection<RoomMember> Members { get; } = new();

    public string Title => $"{Icon} {Name} ({Members.Count}/4)";
}

