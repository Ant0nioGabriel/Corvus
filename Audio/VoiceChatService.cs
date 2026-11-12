using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using PortAudioSharp;
using RNNoise.NET;

namespace Corvus.Audio;

public sealed class VoiceChatService : IDisposable
{
    private const int SampleRate = 48000;
    private const uint FramesPerBuffer = 480; // 10ms exigidos pelo RNNoise
    private const int FramesPerNetworkPacket = 3; // Agrupa 3x 10ms = 30ms por pacote (~33 pacotes/s em vez de 100/s)
    private const int SamplesPerNetworkPacket = (int)FramesPerBuffer * FramesPerNetworkPacket; // 1440 amostras
    private const float VoiceActivityThreshold = 0.018f;
    private const long SpeakingHoldMs = 380;

    private Stream? _inputStream;
    private Denoiser? _denoiser;
    private bool _portAudioInitialized;

    // Prebuffer de 90ms absorve variações de ping da nuvem sem cortar a fala
    private readonly PcmPlayer _player = new(SampleRate, 1, prebufferMs: 90, maxBufferMs: 500);
    private readonly ConcurrentDictionary<string, float> _participantVolumes = new(StringComparer.OrdinalIgnoreCase);

    public void SetParticipantVolume(string username, float volume)
    {
        if (!string.IsNullOrWhiteSpace(username))
        {
            _participantVolumes[username] = Math.Clamp(volume, 0f, 2f);
        }
    }

    public float GetParticipantVolume(string username) =>
        !string.IsNullOrWhiteSpace(username) && _participantVolumes.TryGetValue(username, out var v) ? v : 1.0f;

    private bool _isMuted = true;
    private bool _isDeafened;
    private bool _noiseSuppressionEnabled = true;
    private float _gain = 1.0f;
    private bool _isCurrentlySpeaking;
    private long _lastVoiceActivityTicks;

    // Buffer de acumulação de 30ms para envio estável na rede
    private readonly float[] _accumulatedSamples = new float[SamplesPerNetworkPacket];
    private int _accumulatedFramesCount;

    public event Action<byte[]>? VoicePacketCaptured;
    public event Action<bool>? SpeakingStateChanged;

    public bool IsMuted
    {
        get => Volatile.Read(ref _isMuted);
        set
        {
            Volatile.Write(ref _isMuted, value);
            if (value)
            {
                ClearSpeakingState();
            }
        }
    }

    public bool IsDeafened
    {
        get => Volatile.Read(ref _isDeafened);
        set
        {
            Volatile.Write(ref _isDeafened, value);
            if (value)
            {
                ClearSpeakingState();
            }
        }
    }

    public bool NoiseSuppressionEnabled
    {
        get => Volatile.Read(ref _noiseSuppressionEnabled);
        set => Volatile.Write(ref _noiseSuppressionEnabled, value);
    }

    public float Gain
    {
        get => Volatile.Read(ref _gain);
        set => Volatile.Write(ref _gain, Math.Clamp(value, 1f, 4f));
    }

    private static float SoftLimit(float x)
    {
        const float knee = 0.6f;
        var abs = MathF.Abs(x);
        if (abs <= knee)
        {
            return x;
        }

        var limited = knee + (1f - knee) * MathF.Tanh((abs - knee) / (1f - knee));
        return MathF.CopySign(limited, x);
    }

    private void ClearSpeakingState()
    {
        _accumulatedFramesCount = 0;
        if (_isCurrentlySpeaking)
        {
            _isCurrentlySpeaking = false;
            SpeakingStateChanged?.Invoke(false);
        }
    }

    public void StartCapture(int? inputDeviceIndex = null)
    {
        StopCapture();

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
            _accumulatedFramesCount = 0;

            var inputParams = new StreamParameters
            {
                device = deviceIndex,
                channelCount = 1,
                sampleFormat = SampleFormat.Float32,
                suggestedLatency = Math.Max(0.020, inputInfo.defaultLowInputLatency),
                hostApiSpecificStreamInfo = IntPtr.Zero
            };

            var inputSamples = new float[FramesPerBuffer];

            Stream.Callback callback = (
                IntPtr input,
                IntPtr _,
                uint frameCount,
                ref StreamCallbackTimeInfo _,
                StreamCallbackFlags _,
                IntPtr _) =>
            {
                if (input == IntPtr.Zero || frameCount != FramesPerBuffer || _denoiser is null)
                {
                    return StreamCallbackResult.Continue;
                }

                if (IsMuted || IsDeafened)
                {
                    ClearSpeakingState();
                    return StreamCallbackResult.Continue;
                }

                Marshal.Copy(input, inputSamples, 0, (int)frameCount);
                if (NoiseSuppressionEnabled)
                {
                    _denoiser.Denoise(inputSamples.AsSpan(0, (int)frameCount), finish: false);
                }

                var currentGain = Gain;
                var peak = 0f;

                for (var i = 0; i < (int)frameCount; i++)
                {
                    var s = SoftLimit(inputSamples[i] * currentGain);
                    inputSamples[i] = s;
                    var abs = MathF.Abs(s);
                    if (abs > peak)
                    {
                        peak = abs;
                    }
                }

                var now = Environment.TickCount64;
                var justStoppedSpeaking = false;

                if (peak >= VoiceActivityThreshold)
                {
                    _lastVoiceActivityTicks = now;
                    if (!_isCurrentlySpeaking)
                    {
                        _isCurrentlySpeaking = true;
                        SpeakingStateChanged?.Invoke(true);
                    }
                }
                else if (_isCurrentlySpeaking && now - _lastVoiceActivityTicks > SpeakingHoldMs)
                {
                    _isCurrentlySpeaking = false;
                    justStoppedSpeaking = true;
                    SpeakingStateChanged?.Invoke(false);
                }

                if (!_isCurrentlySpeaking && !justStoppedSpeaking)
                {
                    _accumulatedFramesCount = 0;
                    return StreamCallbackResult.Continue;
                }

                // Copia os 10ms processados para o acumulador de 30ms
                var dstOffset = _accumulatedFramesCount * (int)FramesPerBuffer;
                Array.Copy(inputSamples, 0, _accumulatedSamples, dstOffset, (int)frameCount);
                _accumulatedFramesCount++;

                if (_accumulatedFramesCount >= FramesPerNetworkPacket || justStoppedSpeaking)
                {
                    var totalSamples = _accumulatedFramesCount * (int)FramesPerBuffer;
                    _accumulatedFramesCount = 0;

                    var packet = new byte[1 + totalSamples * 2];
                    packet[0] = 3; // Byte 0 = 3 (Voz do Microfone)

                    for (var i = 0; i < totalSamples; i++)
                    {
                        var sample = _accumulatedSamples[i];
                        // Se for o último pacote antes do silêncio, aplica fade-out suave nos últimos 5ms
                        if (justStoppedSpeaking && i > totalSamples - 240)
                        {
                            var fade = (float)(totalSamples - i) / 240f;
                            sample *= Math.Clamp(fade, 0f, 1f);
                        }

                        var pcm16 = (short)(sample * 32767f);
                        packet[1 + i * 2] = (byte)(pcm16 & 0xFF);
                        packet[2 + i * 2] = (byte)((pcm16 >> 8) & 0xFF);
                    }

                    VoicePacketCaptured?.Invoke(packet);
                }

                return StreamCallbackResult.Continue;
            };

            _inputStream = new Stream(
                inParams: inputParams,
                outParams: null,
                sampleRate: SampleRate,
                framesPerBuffer: FramesPerBuffer,
                streamFlags: StreamFlags.ClipOff,
                callback: callback,
                userData: IntPtr.Zero);

            _inputStream.Start();
        }
        catch
        {
            StopCapture();
        }
    }

    public void PlayIncomingVoicePacket(byte[] packet, int offset, int count, string? senderUsername = null)
    {
        if (IsDeafened || count <= 0)
        {
            return;
        }

        var volume = senderUsername is not null ? GetParticipantVolume(senderUsername) : 1.0f;
        if (MathF.Abs(volume - 1.0f) < 0.01f)
        {
            _player.Write(packet, offset, count);
            return;
        }

        if (volume <= 0.001f)
        {
            return;
        }

        var scaled = new byte[count];
        for (var i = 0; i + 1 < count; i += 2)
        {
            var sample = (short)(packet[offset + i] | (packet[offset + i + 1] << 8));
            var normalized = SoftLimit((sample / 32768f) * volume);
            var outSample = (short)Math.Clamp(normalized * 32767f, short.MinValue, short.MaxValue);
            scaled[i] = (byte)(outSample & 0xFF);
            scaled[i + 1] = (byte)((outSample >> 8) & 0xFF);
        }

        _player.Write(scaled, 0, count);
    }

    public void StopCapture()
    {
        try
        {
            if (_inputStream is { IsActive: true })
            {
                _inputStream.Stop();
            }
        }
        catch
        {
        }
        finally
        {
            ClearSpeakingState();
            _inputStream?.Dispose();
            _inputStream = null;
            _denoiser?.Dispose();
            _denoiser = null;

            if (_portAudioInitialized)
            {
                try { PortAudio.Terminate(); } catch { }
                _portAudioInitialized = false;
            }
        }
    }

    public void StopPlayback() => _player.Stop();

    public void Dispose()
    {
        StopCapture();
        _player.Dispose();
    }
}
