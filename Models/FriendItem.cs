namespace Corvus.Models;

public sealed record FriendItem(
    string Username,
    string StatusText,
    bool IsOnline,
    string Role = "Amigo")
{
    public string StatusDotColor => IsOnline ? "#23a55a" : "#80848e";
}

