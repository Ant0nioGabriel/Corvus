using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Corvus.Models;

public partial class TextChannelItem : ObservableObject
{
    public required string Name { get; init; }

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private IBrush _background = Brushes.Transparent;

    [ObservableProperty]
    private string _foreground = "#9e94a8";

    [ObservableProperty]
    private int _unreadCount;

    public bool HasUnread => UnreadCount > 0;

    public string UnreadBadgeText => UnreadCount > 99 ? "99+" : UnreadCount.ToString();

    partial void OnUnreadCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(UnreadBadgeText));
    }
}
