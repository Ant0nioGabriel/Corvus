using System;
using System.Runtime.InteropServices;
using PortAudioSharp;
using System.Threading;
using RNNoise.NET;

namespace Duskveil.Audio;

public sealed class AudioMonitorService : IDisposable
{
    private Stream? _stream;
    private bool _initialized;
    private Denoiser? _denoiser;
    private float _gain = 2f;
    public float Gain
    {
        get => Volatile.Read(ref _gain);
        set => Volatile.Write(ref _gain, Math.Clamp(value, 1f, 4f));
    }

    public bool IsRunning => _stream?.IsActive ?? false;

    public void Start(int inputDeviceIndex, int outputDeviceIndex)
    {
        PortAudio.Initialize();
        _initialized = true;

        try
        {
            if (inputDeviceIndex == PortAudio.NoDevice ||
                outputDeviceIndex == PortAudio.NoDevice)
            {
                throw new InvalidOperationException(
                    "Selecione uma entrada e uma saída de áudio.");
            }

            var inputInfo = PortAudio.GetDeviceInfo(inputDeviceIndex);
            var outputInfo = PortAudio.GetDeviceInfo(outputDeviceIndex);
            const int inputChannels = 1;

            var outputChannels = Math.Min(2, outputInfo.maxOutputChannels);

            if (inputInfo.maxInputChannels < inputChannels || outputChannels == 0)
            {
                throw new InvalidOperationException(
                    "Os dispositivos selecionados não têm canais compatíveis.");
            }

            const uint framesPerBuffer = 480;
            const double sampleRate = 48000;
            _denoiser = new Denoiser();

            var inputParameters = new StreamParameters
            {
                device = inputDeviceIndex,
                channelCount = inputChannels,
                sampleFormat = SampleFormat.Float32,
                suggestedLatency = inputInfo.defaultLowInputLatency,
                hostApiSpecificStreamInfo = IntPtr.Zero
            };

            var outputParameters = new StreamParameters
            {
                device = outputDeviceIndex,
                channelCount = outputChannels,
                sampleFormat = SampleFormat.Float32,
                suggestedLatency = outputInfo.defaultLowOutputLatency,
                hostApiSpecificStreamInfo = IntPtr.Zero
            };

            var inputSamples = new float[(int)framesPerBuffer * inputChannels];
            var outputSamples = new float[(int)framesPerBuffer * outputChannels];

            Stream.Callback callback = (
                IntPtr input,
                IntPtr output,
                uint frameCount,
                ref StreamCallbackTimeInfo timeInfo,
                StreamCallbackFlags statusFlags,
                IntPtr userData) =>
            {
                var frameSamples = (int)frameCount;

                if (output == IntPtr.Zero ||
                    frameSamples != inputSamples.Length ||
                    _denoiser is null)
                {
                    return StreamCallbackResult.Abort;
                }

                if (input == IntPtr.Zero)
                {
                    Array.Clear(inputSamples, 0, frameSamples);
                }
                else
                {
                    Marshal.Copy(input, inputSamples, 0, frameSamples);
                }

                var processedSamples = _denoiser.Denoise(
                    inputSamples.AsSpan(0, frameSamples),
                    finish: false);

                if (processedSamples != frameSamples)
                {
                    return StreamCallbackResult.Abort;
                }

                var gain = Gain;

                for (var frame = 0; frame < frameSamples; frame++)
                {
                    var sample = Math.Clamp(inputSamples[frame] * gain, -1f, 1f);

                    for (var channel = 0; channel < outputChannels; channel++)
                    {
                        outputSamples[frame * outputChannels + channel] = sample;
                    }
                }

                Marshal.Copy(
                    outputSamples,
                    0,
                    output,
                    frameSamples * outputChannels);
                return StreamCallbackResult.Continue;
            };

            _stream = new Stream(
                inputParameters,
                outputParameters,
                sampleRate,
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
            _denoiser?.Dispose();
            _denoiser = null;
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
            _denoiser?.Dispose();
            _denoiser = null;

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