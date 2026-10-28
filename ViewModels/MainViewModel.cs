using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using Duskveil.Audio;

namespace Duskveil.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private string _audioDevicesText =
    "Clique para listar os dispositivos de áudio.";

public string AudioDevicesText
{
    get => _audioDevicesText;
    set => SetProperty(ref _audioDevicesText, value);
}
    [ObservableProperty]
    private bool _isMuted = true;

    [ObservableProperty]
    private string _micBackground = "#3b1419";

    [ObservableProperty]
    private string _micForeground = "#f23f43";

    [ObservableProperty]
    private string _micStatusText = "Mutado";

    [RelayCommand]
    private void ListAudioDevices()
    {
        try
        {
             var devices = AudioDeviceService.ListDevices();

        AudioDevicesText = devices.Count == 0
            ? "Nenhum dispositivo de áudio encontrado."
            : string.Join("\n", devices);
        }
        catch (Exception ex)
        {
            AudioDevicesText = $"Falha ao listar dispositivos: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ToggleMicrophone()
    {
        IsMuted = !IsMuted;

        if (IsMuted)
        {
            MicBackground = "#3b1419";
            MicForeground = "#f23f43";
            MicStatusText = "Mutado";
        }
        else
        {
            MicBackground = "#2b113a";
            MicForeground = "#d8b4fe";
            MicStatusText = "Ativo";
        }
    }
}