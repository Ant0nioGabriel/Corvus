using System.Collections.Generic;
using PortAudioSharp;

namespace Duskveil.Audio;

public static class AudioDeviceService
{
    public static IReadOnlyList<string> ListDevices()
    {
        PortAudio.Initialize();

        try
        {
            var defaultInput = PortAudio.DefaultInputDevice;
            var defaultOutput = PortAudio.DefaultOutputDevice;
            var devices = new List<string>();

            for (var index = 0; index < PortAudio.DeviceCount; index++)
            {
                var info = PortAudio.GetDeviceInfo(index);

                if (info.maxInputChannels > 0)
                {
                    devices.Add(
                        $"{(index == defaultInput ? "[padrão] " : "")}Entrada {index}: {info.name} ({info.maxInputChannels} canais)");
                }

                if (info.maxOutputChannels > 0)
                {
                    devices.Add(
                         $"{(index == defaultOutput ? "[padrão] " : "")}Saída {index}: {info.name} ({info.maxOutputChannels} canais)");
                }
            }

            return devices;
        }
        finally
        {
            PortAudio.Terminate();
        }
    }
}