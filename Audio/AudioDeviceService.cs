using System.Collections.Generic;
using Corvus.Models;
using PortAudioSharp;

namespace Corvus.Audio;

public static class AudioDeviceService
{
    public static IReadOnlyList<AudioDeviceOption> ListDeviceOptions()
    {
        PortAudioLifecycle.Acquire();

        try
        {
            var defaultInput = PortAudio.DefaultInputDevice;
            var defaultOutput = PortAudio.DefaultOutputDevice;
            var defaultHostApis = new HashSet<int>();

            if (defaultInput != PortAudio.NoDevice)
            {
                defaultHostApis.Add(PortAudio.GetDeviceInfo(defaultInput).hostApi);
            }

            if (defaultOutput != PortAudio.NoDevice)
            {
                defaultHostApis.Add(PortAudio.GetDeviceInfo(defaultOutput).hostApi);
            }

            var devices = new List<AudioDeviceOption>();

            for (var index = 0; index < PortAudio.DeviceCount; index++)
            {
                var info = PortAudio.GetDeviceInfo(index);

                if (info.maxInputChannels == 0 &&
                    info.maxOutputChannels == 0)
                {
                    continue;
                }

                if (defaultHostApis.Count > 0 && !defaultHostApis.Contains(info.hostApi))
                {
                    continue;
                }

                devices.Add(new AudioDeviceOption(
                    index,
                    info.name,
                    info.maxInputChannels,
                    info.maxOutputChannels,
                    info.defaultSampleRate,
                    index == defaultInput,
                    index == defaultOutput));
            }

            return devices;
        }
        finally
        {
            PortAudioLifecycle.Release();
        }
    }

    public static IReadOnlyList<string> ListDevices()
    {
        var options = ListDeviceOptions();
        var devices = new List<string>();

        foreach (var device in options)
        {
            if (device.MaxInputChannels > 0)
            {
                devices.Add(
                    $"{(device.IsDefaultInput ? "[padrão] " : "")}Entrada {device.Index}: {device.Name} ({device.MaxInputChannels} canais, {device.DefaultSampleRate:0} Hz)");
            }

            if (device.MaxOutputChannels > 0)
            {
                devices.Add(
                    $"{(device.IsDefaultOutput ? "[padrão] " : "")}Saída {device.Index}: {device.Name} ({device.MaxOutputChannels} canais, {device.DefaultSampleRate:0} Hz)");
            }
        }

        return devices;
    }
}
