namespace Duskveil.Models;

public sealed record AudioDeviceOption(
    int Index,
    string Name,
    int MaxInputChannels,
    int MaxOutputChannels,
    double DefaultSampleRate,
    bool IsDefaultInput,
    bool IsDefaultOutput)
{
    public string DisplayName =>
        $"{Name} ({DefaultSampleRate:0} Hz)";
}