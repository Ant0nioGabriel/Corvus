using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Corvus.Models;

/// <summary>
/// Representa um "quadro" (tile) no palco da chamada de voz estilo Discord:
/// pode ser um participante (avatar/câmera) ou uma transmissão de tela.
/// </summary>
public sealed partial class StageTile : ObservableObject
{
    public StageTile(string id, string username, bool isStream, bool isLocal)
    {
        Id = id;
        Username = username;
        IsStream = isStream;
        IsLocal = isLocal;
    }

    public string Id { get; }

    public string Username { get; }

    public bool IsStream { get; }

    public bool IsLocal { get; }

    public bool IsParticipant => !IsStream;

    public string DisplayTitle => IsStream ? $"Tela de {Username}" : Username;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomAvatar))]
    private Bitmap? _avatarBitmap;

    [ObservableProperty]
    private string _roleBadge = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeakingBorderBrush))]
    private bool _isSpeaking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFocusedBorderBrush))]
    private bool _isFocused;

    /// <summary>Mostrar o quadro da própria tela (transmissão local).</summary>
    [ObservableProperty]
    private bool _showLocalScreen;

    /// <summary>Mostrar o quadro da transmissão remota que estou assistindo.</summary>
    [ObservableProperty]
    private bool _showRemoteScreen;

    /// <summary>Mostrar a própria câmera.</summary>
    [ObservableProperty]
    private bool _showLocalCamera;

    /// <summary>Mostrar a câmera remota do participante.</summary>
    [ObservableProperty]
    private bool _showRemoteCamera;

    /// <summary>Mostrar avatar circular centralizado (sem vídeo).</summary>
    [ObservableProperty]
    private bool _showAvatar = true;

    /// <summary>Transmissão remota que ainda não estou assistindo (exibe botão "Assistir").</summary>
    [ObservableProperty]
    private bool _showWatchOverlay;

    public bool HasCustomAvatar => AvatarBitmap is not null;

    public bool HasVideo => IsStream || ShowLocalCamera || ShowRemoteCamera;

    public string SpeakingBorderBrush => IsSpeaking ? "#23a55a" : "Transparent";

    public string IsFocusedBorderBrush => IsFocused ? "#e65b6c" : "Transparent";
}
