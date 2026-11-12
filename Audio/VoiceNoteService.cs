using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using PortAudioSharp;
using RNNoise.NET;
using PaStream = PortAudioSharp.Stream;

namespace Corvus.Audio;

public sealed class VoiceNoteService : IDisposable
{
    private const int CaptureSampleRate = 48000;
    private const int StoredSampleRate = 16000; // 16kHz Mono 16-bit (~32KB/s para envio rápido no chat)
    private const uint FramesPerBuffer = 480;

    private PaStream? _recordStream;
    private Denoiser? _denoiser;
    private MemoryStream? _recordedPcm;
    private DateTime _recordStartTime;
    private bool _portAudioInitialized;
    private readonly object _recordLock = new();

    public bool IsRecording { get; private set; }

    public string ElapsedFormatted
    {
        get
        {
            if (!IsRecording)
            {
                return "0:00";
            }
            var elapsed = DateTime.UtcNow - _recordStartTime;
            return $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
        }
    }

    public void StartRecording(int? inputDeviceIndex = null)
    {
        StopRecordingInternal();

        try
        {
            PortAudio.Initialize();
            _portAudioInitialized = true;

            var deviceIndex = inputDeviceIndex ?? PortAudio.DefaultInputDevice;
            if (deviceIndex == PortAudio.NoDevice)
            {
                return;
            }

            var inputInfo = PortAudio.GetDeviceInfo(deviceIndex);
            if (inputInfo.maxInputChannels < 1)
            {
                return;
            }

            _denoiser = new Denoiser();
            _recordedPcm = new MemoryStream();
            _recordStartTime = DateTime.UtcNow;
            IsRecording = true;

            var inputParams = new StreamParameters
            {
                device = deviceIndex,
                channelCount = 1,
                sampleFormat = SampleFormat.Float32,
                suggestedLatency = inputInfo.defaultLowInputLatency,
                hostApiSpecificStreamInfo = IntPtr.Zero
            };

            var inputSamples = new float[FramesPerBuffer];

            PaStream.Callback callback = (
                IntPtr input,
                IntPtr _,
                uint frameCount,
                ref StreamCallbackTimeInfo _,
                StreamCallbackFlags _,
                IntPtr _) =>
            {
                if (!IsRecording || input == IntPtr.Zero || frameCount != FramesPerBuffer || _denoiser is null)
                {
                    return StreamCallbackResult.Continue;
                }

                Marshal.Copy(input, inputSamples, 0, (int)frameCount);
                _denoiser.Denoise(inputSamples.AsSpan(0, (int)frameCount), finish: false);

                lock (_recordLock)
                {
                    if (_recordedPcm is null)
                    {
                        return StreamCallbackResult.Continue;
                    }

                    // Downsample 48kHz -> 16kHz (1 a cada 3 amostras) com ganho 2x
                    for (var i = 0; i < (int)frameCount; i += 3)
                    {
                        var sample = Math.Clamp(inputSamples[i] * 2.0f, -1f, 1f);
                        var pcm16 = (short)(sample * 32767f);
                        _recordedPcm.WriteByte((byte)(pcm16 & 0xFF));
                        _recordedPcm.WriteByte((byte)((pcm16 >> 8) & 0xFF));
                    }
                }

                return StreamCallbackResult.Continue;
            };

            _recordStream = new PaStream(
                inParams: inputParams,
                outParams: null,
                sampleRate: CaptureSampleRate,
                framesPerBuffer: FramesPerBuffer,
                streamFlags: StreamFlags.ClipOff,
                callback: callback,
                userData: IntPtr.Zero);

            _recordStream.Start();
        }
        catch
        {
            StopRecordingInternal();
        }
    }

    public (byte[] PcmBytes, string Duration) StopRecording()
    {
        var duration = ElapsedFormatted;
        byte[] bytes;

        lock (_recordLock)
        {
            bytes = _recordedPcm?.ToArray() ?? Array.Empty<byte>();
        }

        StopRecordingInternal();
        return (bytes, duration == "0:00" ? "0:01" : duration);
    }

    private void StopRecordingInternal()
    {
        IsRecording = false;
        try
        {
            if (_recordStream is { IsActive: true })
            {
                _recordStream.Stop();
            }
        }
        catch
        {
        }
        finally
        {
            _recordStream?.Dispose();
            _recordStream = null;
            _denoiser?.Dispose();
            _denoiser = null;

            lock (_recordLock)
            {
                _recordedPcm?.Dispose();
                _recordedPcm = null;
            }

            if (_portAudioInitialized)
            {
                try { PortAudio.Terminate(); } catch { }
                _portAudioInitialized = false;
            }
        }
    }

    public static void PlayVoiceNote(byte[] pcmBytes)
    {
        if (pcmBytes.Length < 2)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            var initialized = false;
            PaStream? playStream = null;
            try
            {
                PortAudio.Initialize();
                initialized = true;

                var deviceIndex = PortAudio.DefaultOutputDevice;
                if (deviceIndex == PortAudio.NoDevice)
                {
                    return;
                }

                var outputInfo = PortAudio.GetDeviceInfo(deviceIndex);
                if (outputInfo.maxOutputChannels < 1)
                {
                    return;
                }

                var outputParams = new StreamParameters
                {
                    device = deviceIndex,
                    channelCount = 1,
                    sampleFormat = SampleFormat.Int16,
                    suggestedLatency = outputInfo.defaultLowOutputLatency,
                    hostApiSpecificStreamInfo = IntPtr.Zero
                };

                var offset = 0;
                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                PaStream.Callback callback = (
                    IntPtr _,
                    IntPtr output,
                    uint frameCount,
                    ref StreamCallbackTimeInfo _,
                    StreamCallbackFlags _,
                    IntPtr _) =>
                {
                    if (output == IntPtr.Zero)
                    {
                        completed.TrySetResult();
                        return StreamCallbackResult.Complete;
                    }

                    var requestedBytes = (int)frameCount * 2;
                    var remaining = pcmBytes.Length - offset;
                    if (remaining <= 0)
                    {
                        completed.TrySetResult();
                        return StreamCallbackResult.Complete;
                    }

                    var toCopy = Math.Min(requestedBytes, remaining);
                    Marshal.Copy(pcmBytes, offset, output, toCopy);
                    offset += toCopy;

                    if (toCopy < requestedBytes)
                    {
                        var silence = new byte[requestedBytes - toCopy];
                        Marshal.Copy(silence, 0, IntPtr.Add(output, toCopy), silence.Length);
                        completed.TrySetResult();
                        return StreamCallbackResult.Complete;
                    }

                    return StreamCallbackResult.Continue;
                };

                playStream = new PaStream(
                    inParams: null,
                    outParams: outputParams,
                    sampleRate: StoredSampleRate,
                    framesPerBuffer: 480,
                    streamFlags: StreamFlags.ClipOff,
                    callback: callback,
                    userData: IntPtr.Zero);

                playStream.Start();
                await Task.WhenAny(completed.Task, Task.Delay(TimeSpan.FromMinutes(2)));
                if (playStream.IsActive)
                {
                    playStream.Stop();
                }
            }
            catch
            {
            }
            finally
            {
                playStream?.Dispose();
                if (initialized)
                {
                    try { PortAudio.Terminate(); } catch { }
                }
            }
        });
    }

    public void Dispose()
    {
        StopRecordingInternal();
    }
}

