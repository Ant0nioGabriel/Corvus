using System;
using System.Runtime.InteropServices;
using PortAudioSharp;
using System.Threading;

namespace Duskveil.Audio;

public sealed class AudioMonitorService : IDisposable
{
    private Stream? _stream;
    private bool _initialized;

    private float _gain = 1f;

    public float Gain
    {
        get => Volatile.Read(ref _gain);
        set => Volatile.Write(ref _gain, Math.Clamp(value, 1f, 4f));
    }

    public bool IsRunning => _stream?.IsActive ?? false;

    public void Start()
    {
        if (_stream is not null)
        {
            return;
        }

        PortAudio.Initialize();
        _initialized = true;

        try
        {
            var inputDevice = PortAudio.DefaultInputDevice;
            var outputDevice = PortAudio.DefaultOutputDevice;

            if (inputDevice == PortAudio.NoDevice ||
                outputDevice == PortAudio.NoDevice)
            {
                throw new InvalidOperationException(
                    "Dispositivo padrão de entrada ou saída não encontrado.");
            }

            const int channels = 2;
            const uint framesPerBuffer = 512;

            var inputInfo = PortAudio.GetDeviceInfo(inputDevice);
            var outputInfo = PortAudio.GetDeviceInfo(outputDevice);

            var inputParameters = new StreamParameters
            {
                device = inputDevice,
                channelCount = channels,
                sampleFormat = SampleFormat.Float32,
                suggestedLatency = inputInfo.defaultLowInputLatency,
                hostApiSpecificStreamInfo = IntPtr.Zero
            };

            var outputParameters = new StreamParameters
            {
                device = outputDevice,
                channelCount = channels,
                sampleFormat = SampleFormat.Float32,
                suggestedLatency = outputInfo.defaultLowOutputLatency,
                hostApiSpecificStreamInfo = IntPtr.Zero
            };

            var samples = new float[(int)framesPerBuffer * channels];

            Stream.Callback callback = (
                IntPtr input,
                IntPtr output,
                uint frameCount,
                ref StreamCallbackTimeInfo timeInfo,
                StreamCallbackFlags statusFlags,
                IntPtr userData) =>
            {
                var sampleCount = (int)frameCount * channels;

                if (output == IntPtr.Zero || sampleCount > samples.Length)
                {
                    return StreamCallbackResult.Abort;
                }

                if (input == IntPtr.Zero)
                {
                    Array.Clear(samples, 0, sampleCount);
                }
                else
                {
                    Marshal.Copy(input, samples, 0, sampleCount);
                }

                var gain = Gain;

                for (var sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
                {
                    samples[sampleIndex] =
                        Math.Clamp(samples[sampleIndex] * gain, -1f, 1f);
                }

                Marshal.Copy(samples, 0, output, sampleCount);
                return StreamCallbackResult.Continue;
            };

            _stream = new Stream(
                inputParameters,
                outputParameters,
                inputInfo.defaultSampleRate,
                framesPerBuffer,
                StreamFlags.ClipOff,
                callback,
                IntPtr.Zero);

            _stream.Start();
        }
        catch
        {
            _stream?.Dispose();
            _stream = null;
            PortAudio.Terminate();
            _initialized = false;
            throw;
        }
    }

    public void Stop()
    {
        var stream = _stream;

        if (stream is null)
        {
            return;
        }

        try
        {
            if (stream.IsActive)
            {
                stream.Stop();
            }
        }
        finally
        {
            stream.Dispose();
            _stream = null;

            if (_initialized)
            {
                PortAudio.Terminate();
                _initialized = false;
            }
        }
    }

    public void Dispose() => Stop();
}