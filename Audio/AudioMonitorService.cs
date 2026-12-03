using System;
using System.Runtime.InteropServices;
using PortAudioSharp;
using System.Threading;
using RNNoise.NET;

namespace Corvus.Audio;

public sealed class AudioMonitorService : IDisposable
{
    private readonly object _lifecycleLock = new();
    private Stream? _stream;
    private Stream.Callback? _callback;
    private bool _initialized;
    private Denoiser? _denoiser;
    private float _gain = 1f;
    private bool _noiseSuppressionEnabled = true;

    public event Action<float>? LevelMeasured;

    public float Gain
    {
        get => Volatile.Read(ref _gain);
        set => Volatile.Write(ref _gain, Math.Clamp(value, 1f, 4f));
    }

    public bool NoiseSuppressionEnabled
    {
        get => Volatile.Read(ref _noiseSuppressionEnabled);
        set => Volatile.Write(ref _noiseSuppressionEnabled, value);
    }

    public bool IsRunning => _stream?.IsActive ?? false;

    public void Start(int? inputDeviceIndex = null, int? outputDeviceIndex = null)
    {
        Stop();

        lock (_lifecycleLock)
        {
            PortAudioLifecycle.Acquire();
            _initialized = true;

            Stream? stream = null;
            try
            {
                var actualInput = inputDeviceIndex ?? PortAudio.DefaultInputDevice;
                var actualOutput = outputDeviceIndex ?? PortAudio.DefaultOutputDevice;

                if (actualInput == PortAudio.NoDevice ||
                    actualOutput == PortAudio.NoDevice)
                {
                    throw new InvalidOperationException(
                        "Selecione uma entrada e uma saída de áudio.");
                }

                var inputInfo = PortAudio.GetDeviceInfo(actualInput);
                var outputInfo = PortAudio.GetDeviceInfo(actualOutput);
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
                    device = actualInput,
                    channelCount = inputChannels,
                    sampleFormat = SampleFormat.Float32,
                    suggestedLatency = Math.Max(0.02, inputInfo.defaultLowInputLatency),
                    hostApiSpecificStreamInfo = IntPtr.Zero
                };

                var outputParameters = new StreamParameters
                {
                    device = actualOutput,
                    channelCount = outputChannels,
                    sampleFormat = SampleFormat.Float32,
                    suggestedLatency = Math.Max(0.02, outputInfo.defaultLowOutputLatency),
                    hostApiSpecificStreamInfo = IntPtr.Zero
                };

                var inputSamples = new float[8192];
                var outputSamples = new float[8192 * Math.Max(1, outputChannels)];
                var accum = new float[480];
                var accumCount = 0;
                var outRing = new float[4096];
                var outRead = 0;
                var outWrite = 0;
                var outCount = 0;
                var wasDenoising = NoiseSuppressionEnabled;

                _callback = (
                    IntPtr input,
                    IntPtr output,
                    uint frameCount,
                    ref StreamCallbackTimeInfo timeInfo,
                    StreamCallbackFlags statusFlags,
                    IntPtr userData) =>
                {
                    var frameSamples = (int)frameCount;
                    if (output == IntPtr.Zero || frameSamples <= 0 || _denoiser is null)
                    {
                        return StreamCallbackResult.Abort;
                    }

                    if (frameSamples > inputSamples.Length)
                    {
                        inputSamples = new float[frameSamples];
                        outputSamples = new float[frameSamples * outputChannels];
                    }

                    if (input == IntPtr.Zero)
                    {
                        Array.Clear(inputSamples, 0, frameSamples);
                    }
                    else
                    {
                        Marshal.Copy(input, inputSamples, 0, frameSamples);
                    }

                    var denoiseEnabled = NoiseSuppressionEnabled;
                    if (denoiseEnabled && !wasDenoising)
                    {
                        // Limpa estado interno do RNNoise ao religar o filtro
                        _denoiser.Denoise(stackalloc float[480], finish: false);
                    }
                    wasDenoising = denoiseEnabled;

                    var gain = Gain;
                    var peak = 0f;

                    // Caminho rápido com latência zero quando o driver entrega exatamente 480 frames (10ms)
                    if (frameSamples == 480 && accumCount == 0 && outCount == 0)
                    {
                        if (denoiseEnabled)
                        {
                            _denoiser.Denoise(inputSamples.AsSpan(0, 480), finish: false);
                        }

                        for (var frame = 0; frame < 480; frame++)
                        {
                            var sample = SoftLimit(inputSamples[frame] * gain);
                            var abs = MathF.Abs(sample);
                            if (abs > peak) peak = abs;

                            for (var ch = 0; ch < outputChannels; ch++)
                            {
                                outputSamples[frame * outputChannels + ch] = sample;
                            }
                        }

                        LevelMeasured?.Invoke(peak);
                        Marshal.Copy(outputSamples, 0, output, 480 * outputChannels);
                        return StreamCallbackResult.Continue;
                    }

                    for (var i = 0; i < frameSamples; i++)
                    {
                        accum[accumCount++] = inputSamples[i];
                        if (accumCount == 480)
                        {
                            if (denoiseEnabled)
                            {
                                _denoiser.Denoise(accum.AsSpan(0, 480), finish: false);
                            }

                            for (var j = 0; j < 480; j++)
                            {
                                var processed = SoftLimit(accum[j] * gain);
                                var abs = MathF.Abs(processed);
                                if (abs > peak) peak = abs;

                                if (outCount >= outRing.Length)
                                {
                                    outRead = (outRead + 1) % outRing.Length;
                                    outCount--;
                                }

                                outRing[outWrite] = processed;
                                outWrite = (outWrite + 1) % outRing.Length;
                                outCount++;
                            }

                            accumCount = 0;
                        }
                    }

                    for (var frame = 0; frame < frameSamples; frame++)
                    {
                        var sample = 0f;
                        if (outCount > 0)
                        {
                            sample = outRing[outRead];
                            outRead = (outRead + 1) % outRing.Length;
                            outCount--;
                        }

                        for (var ch = 0; ch < outputChannels; ch++)
                        {
                            outputSamples[frame * outputChannels + ch] = sample;
                        }
                    }

                    LevelMeasured?.Invoke(peak);
                    Marshal.Copy(outputSamples, 0, output, frameSamples * outputChannels);
                    return StreamCallbackResult.Continue;
                };

                stream = new Stream(
                    inputParameters,
                    outputParameters,
                    sampleRate,
                    framesPerBuffer,
                    StreamFlags.ClipOff,
                    _callback,
                    IntPtr.Zero);

                stream.Start();
                _stream = stream;
            }
            catch
            {
                try { stream?.Dispose(); } catch { }
                _stream = null;
                _callback = null;
                try { _denoiser?.Dispose(); } catch { }
                _denoiser = null;
                if (_initialized)
                {
                    PortAudioLifecycle.Release();
                    _initialized = false;
                }
                throw;
            }
        }
    }

    private static float SoftLimit(float x)
    {
        var abs = MathF.Abs(x);
        if (abs <= 0.9f)
        {
            return x;
        }

        return MathF.Sign(x) * (0.9f + 0.1f * MathF.Tanh((abs - 0.9f) / 0.1f));
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            var stream = _stream;
            _stream = null;

            if (stream is null && _denoiser is null && !_initialized)
            {
                return;
            }

            try
            {
                if (stream is { IsActive: true })
                {
                    stream.Stop();
                }
            }
            catch
            {
            }
            finally
            {
                try
                {
                    stream?.Dispose();
                }
                catch
                {
                }
                finally
                {
                    _callback = null;
                    try { _denoiser?.Dispose(); } catch { }
                    _denoiser = null;

                    if (_initialized)
                    {
                        PortAudioLifecycle.Release();
                        _initialized = false;
                    }
                }
            }
        }

        LevelMeasured?.Invoke(0f);
    }

    public void Dispose() => Stop();
}
