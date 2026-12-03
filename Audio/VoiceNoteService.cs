using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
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

    private static readonly object PlayLock = new();
    private static CancellationTokenSource? _playCts;
    private static Task? _activePlayTask;

    private readonly object _lifecycleLock = new();
    private readonly object _recordLock = new();
    private PaStream? _recordStream;
    private PaStream.Callback? _recordCallback;
    private Denoiser? _denoiser;
    private MemoryStream? _recordedPcm;
    private DateTime _recordStartTime;
    private bool _portAudioInitialized;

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
        lock (_lifecycleLock)
        {
            StopRecordingInternal();

            try
            {
                PortAudioLifecycle.Acquire();
                _portAudioInitialized = true;

                var deviceIndex = inputDeviceIndex ?? PortAudio.DefaultInputDevice;
                if (deviceIndex == PortAudio.NoDevice || deviceIndex < 0 || deviceIndex >= PortAudio.DeviceCount)
                {
                    StopRecordingInternal();
                    return;
                }

                var inputInfo = PortAudio.GetDeviceInfo(deviceIndex);
                if (inputInfo.maxInputChannels < 1)
                {
                    StopRecordingInternal();
                    return;
                }

                _denoiser = new Denoiser();
                lock (_recordLock)
                {
                    _recordedPcm = new MemoryStream();
                }
                _recordStartTime = DateTime.UtcNow;
                IsRecording = true;

                var inputParams = new StreamParameters
                {
                    device = deviceIndex,
                    channelCount = 1,
                    sampleFormat = SampleFormat.Float32,
                    suggestedLatency = Math.Max(0.030, inputInfo.defaultLowInputLatency),
                    hostApiSpecificStreamInfo = IntPtr.Zero
                };

                var rawScratch = new float[8192];
                var chunk480 = new float[FramesPerBuffer];
                var chunkFill = 0;
                var pcmScratch = new byte[(FramesPerBuffer / 3) * 2];

                _recordCallback = (
                    IntPtr input,
                    IntPtr _,
                    uint frameCount,
                    ref StreamCallbackTimeInfo _,
                    StreamCallbackFlags _,
                    IntPtr _) =>
                {
                    var denoiser = _denoiser;
                    if (!IsRecording || input == IntPtr.Zero || frameCount == 0 || denoiser is null)
                    {
                        return StreamCallbackResult.Continue;
                    }

                    var totalInput = (int)frameCount;
                    if (totalInput > rawScratch.Length)
                    {
                        rawScratch = new float[totalInput];
                    }

                    Marshal.Copy(input, rawScratch, 0, totalInput);

                    var offset = 0;
                    while (offset < totalInput)
                    {
                        var take = Math.Min((int)FramesPerBuffer - chunkFill, totalInput - offset);
                        Array.Copy(rawScratch, offset, chunk480, chunkFill, take);
                        chunkFill += take;
                        offset += take;

                        if (chunkFill < FramesPerBuffer)
                        {
                            break;
                        }

                        chunkFill = 0;
                        denoiser.Denoise(chunk480.AsSpan(0, (int)FramesPerBuffer), finish: false);

                        // Downsample 48kHz -> 16kHz com filtro passa-baixa de média (3 amostras) + SoftLimit suave
                        var outIdx = 0;
                        for (var i = 0; i + 2 < (int)FramesPerBuffer; i += 3)
                        {
                            var avg = (chunk480[i] + chunk480[i + 1] + chunk480[i + 2]) / 3f;
                            var sample = SoftLimit(avg * 1.25f);
                            var pcm16 = (short)Math.Clamp(sample * 32767f, short.MinValue, short.MaxValue);
                            pcmScratch[outIdx++] = (byte)(pcm16 & 0xFF);
                            pcmScratch[outIdx++] = (byte)((pcm16 >> 8) & 0xFF);
                        }

                        lock (_recordLock)
                        {
                            if (_recordedPcm is null)
                            {
                                return StreamCallbackResult.Continue;
                            }

                            _recordedPcm.Write(pcmScratch, 0, outIdx);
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
                    callback: _recordCallback,
                    userData: IntPtr.Zero);

                _recordStream.Start();
            }
            catch
            {
                StopRecordingInternal();
            }
        }
    }

    private static float SoftLimit(float x)
    {
        var abs = MathF.Abs(x);
        if (abs <= 0.75f)
        {
            return x;
        }

        return MathF.CopySign(0.75f + 0.25f * MathF.Tanh((abs - 0.75f) / 0.25f), x);
    }

    public (byte[] PcmBytes, string Duration) StopRecording()
    {
        lock (_lifecycleLock)
        {
            var duration = ElapsedFormatted;
            byte[] bytes;

            lock (_recordLock)
            {
                bytes = _recordedPcm?.ToArray() ?? Array.Empty<byte>();
            }

            StopRecordingInternal();
            if (bytes.Length == 0)
            {
                return (bytes, "0:00");
            }

            return (bytes, duration == "0:00" ? "0:01" : duration);
        }
    }

    private void StopRecordingInternal()
    {
        IsRecording = false;
        var stream = _recordStream;
        _recordStream = null;
        _recordCallback = null;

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
            try { stream?.Dispose(); } catch { }
            try { _denoiser?.Dispose(); } catch { }
            _denoiser = null;

            lock (_recordLock)
            {
                _recordedPcm?.Dispose();
                _recordedPcm = null;
            }

            if (_portAudioInitialized)
            {
                PortAudioLifecycle.Release();
                _portAudioInitialized = false;
            }
        }
    }

    public static void StopPlayback()
    {
        lock (PlayLock)
        {
            if (_playCts is not null)
            {
                try { _playCts.Cancel(); } catch { }
                _playCts.Dispose();
                _playCts = null;
            }
        }
    }

    public static void PlayVoiceNote(byte[] pcmBytes, int? outputDeviceIndex = null)
    {
        if (pcmBytes.Length < 2)
        {
            return;
        }

        CancellationToken token;
        Task? previousTask;
        lock (PlayLock)
        {
            if (_playCts is not null)
            {
                try { _playCts.Cancel(); } catch { }
                _playCts.Dispose();
                _playCts = null;
            }

            previousTask = _activePlayTask;
            _playCts = new CancellationTokenSource();
            token = _playCts.Token;
        }

        var playTask = Task.Run(async () =>
        {
            if (previousTask is not null)
            {
                try { await previousTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            var initialized = false;
            PaStream? playStream = null;
            try
            {
                PortAudioLifecycle.Acquire();
                initialized = true;

                var deviceIndex = PortAudio.NoDevice;
                if (outputDeviceIndex is int pref && pref >= 0 && pref < PortAudio.DeviceCount)
                {
                    try
                    {
                        if (PortAudio.GetDeviceInfo(pref).maxOutputChannels >= 1)
                        {
                            deviceIndex = pref;
                        }
                    }
                    catch
                    {
                    }
                }

                if (deviceIndex == PortAudio.NoDevice)
                {
                    deviceIndex = PortAudio.DefaultOutputDevice;
                }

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
                    suggestedLatency = Math.Max(0.030, outputInfo.defaultLowOutputLatency),
                    hostApiSpecificStreamInfo = IntPtr.Zero
                };

                var playbackData = pcmBytes;
                var playbackRate = StoredSampleRate;
                var offset = 0;
                var silenceScratch = new byte[4096];
                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var reg = token.Register(() => completed.TrySetResult());

                PaStream.Callback callback = (
                    IntPtr _,
                    IntPtr output,
                    uint frameCount,
                    ref StreamCallbackTimeInfo _,
                    StreamCallbackFlags _,
                    IntPtr _) =>
                {
                    if (token.IsCancellationRequested || output == IntPtr.Zero)
                    {
                        completed.TrySetResult();
                        return StreamCallbackResult.Complete;
                    }

                    var requestedBytes = (int)frameCount * 2;
                    var remaining = playbackData.Length - offset;
                    if (remaining <= 0)
                    {
                        completed.TrySetResult();
                        return StreamCallbackResult.Complete;
                    }

                    var toCopy = Math.Min(requestedBytes, remaining);
                    Marshal.Copy(playbackData, offset, output, toCopy);
                    offset += toCopy;

                    if (toCopy < requestedBytes)
                    {
                        var padLen = requestedBytes - toCopy;
                        if (padLen > silenceScratch.Length)
                        {
                            silenceScratch = new byte[padLen];
                        }

                        Marshal.Copy(silenceScratch, 0, IntPtr.Add(output, toCopy), padLen);
                        completed.TrySetResult();
                        return StreamCallbackResult.Complete;
                    }

                    return StreamCallbackResult.Continue;
                };

                try
                {
                    playStream = new PaStream(
                        inParams: null,
                        outParams: outputParams,
                        sampleRate: playbackRate,
                        framesPerBuffer: 480,
                        streamFlags: StreamFlags.ClipOff,
                        callback: callback,
                        userData: IntPtr.Zero);
                }
                catch
                {
                    // Fallback para drivers WASAPI/USB que não aceitam 16kHz nativo: reamostra 3x para 48kHz
                    playbackData = Upsample16kTo48k(pcmBytes);
                    playbackRate = CaptureSampleRate;
                    offset = 0;
                    playStream = new PaStream(
                        inParams: null,
                        outParams: outputParams,
                        sampleRate: playbackRate,
                        framesPerBuffer: 480,
                        streamFlags: StreamFlags.ClipOff,
                        callback: callback,
                        userData: IntPtr.Zero);
                }

                var expectedSeconds = Math.Max(2.0, pcmBytes.Length / (double)(StoredSampleRate * 2)) + 5.0;
                playStream.Start();
                await Task.WhenAny(completed.Task, Task.Delay(TimeSpan.FromSeconds(expectedSeconds), token));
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
                try { playStream?.Dispose(); } catch { }
                if (initialized)
                {
                    PortAudioLifecycle.Release();
                }
            }
        });

        lock (PlayLock)
        {
            _activePlayTask = playTask;
        }
    }

    private static byte[] Upsample16kTo48k(byte[] srcBytes)
    {
        var srcSamples = srcBytes.Length / 2;
        if (srcSamples <= 0)
        {
            return Array.Empty<byte>();
        }

        var dst = new byte[srcSamples * 3 * 2];
        for (var i = 0; i < srcSamples; i++)
        {
            var s0 = (short)(srcBytes[i * 2] | (srcBytes[i * 2 + 1] << 8));
            var s1 = i + 1 < srcSamples
                ? (short)(srcBytes[(i + 1) * 2] | (srcBytes[(i + 1) * 2 + 1] << 8))
                : s0;

            var y0 = s0;
            var y1 = (short)((2 * s0 + s1) / 3);
            var y2 = (short)((s0 + 2 * s1) / 3);

            var o = i * 6;
            dst[o] = (byte)(y0 & 0xFF);
            dst[o + 1] = (byte)((y0 >> 8) & 0xFF);
            dst[o + 2] = (byte)(y1 & 0xFF);
            dst[o + 3] = (byte)((y1 >> 8) & 0xFF);
            dst[o + 4] = (byte)(y2 & 0xFF);
            dst[o + 5] = (byte)((y2 >> 8) & 0xFF);
        }

        return dst;
    }

    public void Dispose()
    {
        StopPlayback();
        lock (_lifecycleLock)
        {
            StopRecordingInternal();
        }
    }
}

