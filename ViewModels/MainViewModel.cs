using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Duskveil.Audio;

namespace Duskveil.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private readonly AudioMonitorService _audioMonitorService = new();
    private double _audioGain = 1.0;
    public double AudioGain
    {
        get => _audioGain;
        set
        {
            var clampedValue = Math.Clamp(value, 1.0, 4.0);

            if (SetProperty(ref _audioGain, clampedValue))
            {
                _audioMonitorService.Gain = (float)clampedValue;
            }
        }
    }

    private string _audioDevicesText =
        "Clique para listar os dispositivos de áudio.";

    public string AudioDevicesText
    {
        get => _audioDevicesText;
        set => SetProperty(ref _audioDevicesText, value);
    }

    private string _audioMonitorStatus = "Monitoramento desligado.";

    public string AudioMonitorStatusText
    {
        get => _audioMonitorStatus;
        set => SetProperty(ref _audioMonitorStatus, value);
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
    private void ToggleAudioMonitor()
    {
        try
        {
            if (_audioMonitorService.IsRunning)
            {
                _audioMonitorService.Stop();
                AudioMonitorStatusText = "Monitoramento parado.";
            }
            else
            {
                _audioMonitorService.Start();
                AudioMonitorStatusText = "Retorno ativo. Fale para testar.";
            }
        }
        catch (Exception ex)
        {
            AudioMonitorStatusText = $"Falha no áudio: {ex.Message}";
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