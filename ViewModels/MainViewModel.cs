using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Duskveil.Audio;
using Duskveil.Models;

namespace Duskveil.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private readonly AudioMonitorService _audioMonitorService = new();

    private ObservableCollection<AudioDeviceOption> _inputDevices = new();

    public ObservableCollection<AudioDeviceOption> InputDevices
    {
        get => _inputDevices;
        set => SetProperty(ref _inputDevices, value);
    }

    private ObservableCollection<AudioDeviceOption> _outputDevices = new();

    public ObservableCollection<AudioDeviceOption> OutputDevices
    {
        get => _outputDevices;
        set => SetProperty(ref _outputDevices, value);
    }

    private AudioDeviceOption? _selectedInputDevice;

    private bool _showDetectButton = true;

    public bool ShowDetectButton
    {
        get => _showDetectButton;
        set => SetProperty(ref _showDetectButton, value);
    }

    private bool _showDeviceSelectors;

    public bool ShowDeviceSelectors
    {
        get => _showDeviceSelectors;
        set => SetProperty(ref _showDeviceSelectors, value);
    }

    public AudioDeviceOption? SelectedInputDevice
    {
        get => _selectedInputDevice;
        set
        {
            if (SetProperty(ref _selectedInputDevice, value))
            {
                RestartMonitorForDeviceChange();
            }
        }
    }

    private AudioDeviceOption? _selectedOutputDevice;

    public AudioDeviceOption? SelectedOutputDevice
    {
        get => _selectedOutputDevice;
        set
        {
            if (SetProperty(ref _selectedOutputDevice, value))
            {
                RestartMonitorForDeviceChange();
            }
        }
    }

    private double _audioGain = 2.0;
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

    private string _audioMonitorButtonText = "Ativar";

    public string AudioMonitorButtonText
    {
        get => _audioMonitorButtonText;
        set => SetProperty(ref _audioMonitorButtonText, value);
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
            var options = AudioDeviceService.ListDeviceOptions();

            InputDevices = new ObservableCollection<AudioDeviceOption>(
                DeduplicateDevices(
                    options.Where(device => device.MaxInputChannels > 0),
                    device => device.IsDefaultInput));

            OutputDevices = new ObservableCollection<AudioDeviceOption>(
                DeduplicateDevices(
                    options.Where(device => device.MaxOutputChannels > 0),
                    device => device.IsDefaultOutput));

            SelectedInputDevice =
                InputDevices.FirstOrDefault(device => device.IsDefaultInput);

            SelectedOutputDevice =
                OutputDevices.FirstOrDefault(device => device.IsDefaultOutput);

            ShowDeviceSelectors =
                InputDevices.Count > 0 && OutputDevices.Count > 0;
            ShowDetectButton = !ShowDeviceSelectors;

            AudioDevicesText = ShowDeviceSelectors
                ? $"Entradas: {InputDevices.Count}; saídas: {OutputDevices.Count}."
                : "Nenhum dispositivo de entrada e saída foi encontrado.";
        }
        catch (Exception ex)
        {
            ShowDeviceSelectors = false;
            ShowDetectButton = true;
            AudioDevicesText = $"Falha ao listar dispositivos: {ex.Message}";
        }
    }

    private static IEnumerable<AudioDeviceOption> DeduplicateDevices(
        IEnumerable<AudioDeviceOption> devices,
        Func<AudioDeviceOption, bool> isDefault)
    {
        return devices
            .GroupBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var preferred = group
                    .OrderByDescending(device => device.DefaultSampleRate == 48000)
                    .ThenByDescending(isDefault)
                    .First();

                return preferred with
                {
                    IsDefaultInput = group.Any(device => device.IsDefaultInput),
                    IsDefaultOutput = group.Any(device => device.IsDefaultOutput)
                };
            });
    }

    [RelayCommand]
    private void ToggleAudioMonitor()
    {
        try
        {
            if (_audioMonitorService.IsRunning)
            {
                _audioMonitorService.Stop();
                AudioMonitorButtonText = "Ativar";
                AudioMonitorStatusText = "Monitoramento parado.";
            }
            else
            {
                if (SelectedInputDevice is null || SelectedOutputDevice is null)
                {
                    AudioMonitorStatusText =
                        "Detecte e selecione os dispositivos primeiro.";
                    return;
                }

                _audioMonitorService.Start(
                    SelectedInputDevice.Index,
                    SelectedOutputDevice.Index);
                AudioMonitorButtonText = "Desativar";
                AudioMonitorStatusText = "Retorno ativo. Fale para testar.";
            }
        }
        catch (Exception ex)
        {
            AudioMonitorStatusText = $"Falha no áudio: {ex.Message}";
        }
    }

    private void RestartMonitorForDeviceChange()
    {
        if (!_audioMonitorService.IsRunning)
        {
            return;
        }

        if (SelectedInputDevice is null || SelectedOutputDevice is null)
        {
            _audioMonitorService.Stop();
            AudioMonitorButtonText = "Ativar";
            AudioMonitorStatusText = "Selecione uma entrada e uma saída de áudio.";
            return;
        }

        try
        {
            _audioMonitorService.Stop();
            _audioMonitorService.Start(
                SelectedInputDevice.Index,
                SelectedOutputDevice.Index);
            AudioMonitorButtonText = "Desativar";
            AudioMonitorStatusText = "Retorno ativo. Fale para testar.";
        }
        catch (Exception ex)
        {
            AudioMonitorButtonText = "Ativar";
            AudioMonitorStatusText = $"Falha ao trocar o dispositivo: {ex.Message}";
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