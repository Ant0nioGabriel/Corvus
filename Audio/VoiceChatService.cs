using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using Concentus;
using Concentus.Enums;
using PortAudioSharp;
using RNNoise.NET;

namespace Corvus.Audio;

public sealed class VoiceChatService : IDisposable
{
    private const int SampleRate = 48000;
    private const uint FramesPerBuffer = 480; // 10ms exigidos pelo RNNoise
    private const int FramesPerNetworkPacket = 2; // Agrupa 2x 10ms = 20ms (tamanho padrão do Opus)
    private const int SamplesPerNetworkPacket = (int)FramesPerBuffer * FramesPerNetworkPacket; // 960 amostras
    private const float VoiceActivityThreshold = 0.012f;
    private const long SpeakingHoldMs = 500;

    private Stream? _inputStream;
    private Denoiser? _denoiser;
    private IOpusEncoder? _opusEncoder;
    private readonly byte[] _opusEncodeScratch = new byte[1275];
    private readonly ConcurrentDictionary<string, IOpusDecoder> _opusDecoders = new(StringComparer.OrdinalIgnoreCase);
    private readonly short[] _opusDecodeShorts = new short[2880];
    private readonly byte[] _opusDecodeBytes = new byte[2880 * 2];
    private readonly object _opusDecodeLock = new();
    private bool _portAudioInitialized;

    // Prebuffer de 140ms absorve variações de ping da nuvem sem cortar a fala
    private readonly PcmPlayer _player = new(SampleRate, 1, prebufferMs: 140, maxBufferMs: 600);
    private readonly ConcurrentDictionary<string, float> _participantVolumes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _participantMuted = new(StringComparer.OrdinalIgnoreCase);

    public void SetParticipantVolume(string username, float volume)
    {
        if (!string.IsNullOrWhiteSpace(username))
        {
            _participantVolumes[username] = Math.Clamp(volume, 0f, 2f);
        }
    }

    public float GetParticipantVolume(string username) =>
        !string.IsNullOrWhiteSpace(username) && _participantVolumes.TryGetValue(username, out var v) ? v : 1.0f;

    public void SetParticipantMuted(string username, bool muted)
    {
        if (!string.IsNullOrWhiteSpace(username))
        {
            _participantMuted[username] = muted;
        }
    }

    public bool IsParticipantMuted(string username) =>
        !string.IsNullOrWhiteSpace(username) && _participantMuted.TryGetValue(username, out var m) && m;

    private bool _isMuted;
    private bool _isDeafened;
    private bool _noiseSuppressionEnabled = true;
    private float _gain = 1.0f;
    private bool _isCurrentlySpeaking;
    private bool _applyFadeInOnNextPacket;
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
            PortAudioLifecycle.Acquire();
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
            _opusEncoder = OpusCodecFactory.CreateEncoder(SampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
            _opusEncoder.Bitrate = 48000;
            _accumulatedFramesCount = 0;

            var inputParams = new StreamParameters
            {
                device = deviceIndex,
                channelCount = 1,
                sampleFormat = SampleFormat.Float32,
                suggestedLatency = Math.Max(0.040, inputInfo.defaultLowInputLatency),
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
                        _applyFadeInOnNextPacket = true;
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

                    var fadeIn = _applyFadeInOnNextPacket;
                    _applyFadeInOnNextPacket = false;

                    for (var i = 0; i < totalSamples; i++)
                    {
                        var sample = _accumulatedSamples[i];
                        if (fadeIn && i < 240)
                        {
                            sample *= (i + 1f) / 240f;
                        }
                        // Se for o último pacote antes do silêncio, aplica fade-out suave nos últimos 5ms
                        if (justStoppedSpeaking && i > totalSamples - 240)
                        {
                            var fade = (float)(totalSamples - i) / 240f;
                            sample *= Math.Clamp(fade, 0f, 1f);
                        }
                        _accumulatedSamples[i] = sample;
                    }

                    byte[] packet;
                    if (_opusEncoder is not null)
                    {
                        var encodedLen = _opusEncoder.Encode(
                            _accumulatedSamples.AsSpan(0, totalSamples),
                            totalSamples,
                            _opusEncodeScratch.AsSpan(),
                            _opusEncodeScratch.Length);
                        packet = new byte[1 + encodedLen];
                        packet[0] = 6; // Byte 0 = 6 (Voz Opus comprimida)
                        Buffer.BlockCopy(_opusEncodeScratch, 0, packet, 1, encodedLen);
                    }
                    else
                    {
                        packet = new byte[1 + totalSamples * 2];
                        packet[0] = 3; // Byte 0 = 3 (Fallback PCM16)
                        for (var i = 0; i < totalSamples; i++)
                        {
                            var pcm16 = (short)(_accumulatedSamples[i] * 32767f);
                            packet[1 + i * 2] = (byte)(pcm16 & 0xFF);
                            packet[2 + i * 2] = (byte)((pcm16 >> 8) & 0xFF);
                        }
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

        if (senderUsername is not null && IsParticipantMuted(senderUsername))
        {
            return;
        }

        var volume = senderUsername is not null ? GetParticipantVolume(senderUsername) : 1.0f;
        if (volume <= 0.001f)
        {
            return;
        }

        _player.WriteOrMix(senderUsername, packet, offset, count, volume);
    }

    public void PlayIncomingOpusPacket(byte[] packet, int offset, int count, string? senderUsername = null)
    {
        if (IsDeafened || count <= 0)
        {
            return;
        }

        if (senderUsername is not null && IsParticipantMuted(senderUsername))
        {
            return;
        }

        var volume = senderUsername is not null ? GetParticipantVolume(senderUsername) : 1.0f;
        if (volume <= 0.001f)
        {
            return;
        }

        var key = string.IsNullOrWhiteSpace(senderUsername) ? "__default__" : senderUsername;
        var decoder = _opusDecoders.GetOrAdd(key, _ => OpusCodecFactory.CreateDecoder(SampleRate, 1));

        int decodedBytes;
        lock (_opusDecodeLock)
        {
            var decodedSamples = decoder.Decode(
                packet.AsSpan(offset, count),
                _opusDecodeShorts.AsSpan(),
                _opusDecodeShorts.Length,
                false);

            if (decodedSamples <= 0)
            {
                return;
            }

            decodedBytes = decodedSamples * 2;
            for (var i = 0; i < decodedSamples; i++)
            {
                var s = _opusDecodeShorts[i];
                _opusDecodeBytes[i * 2] = (byte)(s & 0xFF);
                _opusDecodeBytes[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
            }

            _player.WriteOrMix(senderUsername, _opusDecodeBytes, 0, decodedBytes, volume);
        }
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
            _opusEncoder = null;

            if (_portAudioInitialized)
            {
                PortAudioLifecycle.Release();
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
