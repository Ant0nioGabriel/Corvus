namespace Corvus.Models;

public sealed record FriendItem(
    string Username,
    string StatusText,
    bool IsOnline,
    string Role = "Amigo")
{
    public string StatusDotColor => IsOnline ? "#dc2626" : "#52525b";
}

