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
    private Stream.Callback? _captureCallback;
    private Denoiser? _denoiser;
    private IOpusEncoder? _opusEncoder;
    private readonly byte[] _opusEncodeScratch = new byte[1275];
    private readonly ConcurrentDictionary<string, IOpusDecoder> _opusDecoders = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _decodersPendingReset = new(StringComparer.OrdinalIgnoreCase);
    private readonly short[] _opusDecodeShorts = new short[5760];
    private readonly byte[] _opusDecodeBytes = new byte[5760 * 2];
    private readonly object _opusDecodeLock = new();
    private readonly object _lifecycleLock = new();
    private readonly object _captureStateLock = new();
    private bool _portAudioInitialized;

    // Prebuffer de 140ms absorve variações de ping da nuvem sem cortar a fala
    private readonly PcmPlayer _player = new(SampleRate, 1, prebufferMs: 140, maxBufferMs: 600);
    private readonly ConcurrentDictionary<string, float> _participantVolumes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _participantMuted = new(StringComparer.OrdinalIgnoreCase);

    public void SetOutputDevice(int? deviceIndex) => _player.SetOutputDevice(deviceIndex);

    public void SetParticipantVolume(string username, float volume)
    {
        if (!string.IsNullOrWhiteSpace(username))
        {
            var clamped = Math.Clamp(volume, 0f, 2f);
            _participantVolumes[username] = clamped;
            if (clamped <= 0.001f)
            {
                _decodersPendingReset[username] = true;
            }
        }
    }

    public float GetParticipantVolume(string username) =>
        !string.IsNullOrWhiteSpace(username) && _participantVolumes.TryGetValue(username, out var v) ? v : 1.0f;

    public void SetParticipantMuted(string username, bool muted)
    {
        if (!string.IsNullOrWhiteSpace(username))
        {
            _participantMuted[username] = muted;
            if (muted)
            {
                _decodersPendingReset[username] = true;
            }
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
                _player.ClearBuffer();
                foreach (var key in _opusDecoders.Keys)
                {
                    _decodersPendingReset[key] = true;
                }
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
        bool notifyStop;
        lock (_captureStateLock)
        {
            _accumulatedFramesCount = 0;
            _applyFadeInOnNextPacket = false;
            notifyStop = _isCurrentlySpeaking;
            _isCurrentlySpeaking = false;
        }

        if (notifyStop)
        {
            SpeakingStateChanged?.Invoke(false);
        }
    }

    public void StartCapture(int? inputDeviceIndex = null)
    {
        lock (_lifecycleLock)
        {
            StopCaptureInternal();

            try
            {
                PortAudioLifecycle.Acquire();
                _portAudioInitialized = true;

                var deviceIndex = inputDeviceIndex ?? PortAudio.DefaultInputDevice;
                if (deviceIndex == PortAudio.NoDevice || deviceIndex < 0 || deviceIndex >= PortAudio.DeviceCount)
                {
                    StopCaptureInternal();
                    return;
                }

                var inputInfo = PortAudio.GetDeviceInfo(deviceIndex);
                if (inputInfo.maxInputChannels < 1)
                {
                    StopCaptureInternal();
                    return;
                }

                _denoiser = new Denoiser();
                _opusEncoder = OpusCodecFactory.CreateEncoder(SampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
                _opusEncoder.Bitrate = 48000;
                lock (_captureStateLock)
                {
                    _accumulatedFramesCount = 0;
                    _isCurrentlySpeaking = false;
                    _applyFadeInOnNextPacket = false;
                }

                var inputParams = new StreamParameters
                {
                    device = deviceIndex,
                    channelCount = 1,
                    sampleFormat = SampleFormat.Float32,
                    suggestedLatency = Math.Max(0.040, inputInfo.defaultLowInputLatency),
                    hostApiSpecificStreamInfo = IntPtr.Zero
                };

                var rawScratch = new float[8192];
                var chunk480 = new float[FramesPerBuffer];
                var chunkFill = 0;

                _captureCallback = (
                    IntPtr input,
                    IntPtr _,
                    uint frameCount,
                    ref StreamCallbackTimeInfo _,
                    StreamCallbackFlags _,
                    IntPtr _) =>
                {
                    var denoiser = _denoiser;
                    var encoder = _opusEncoder;
                    if (input == IntPtr.Zero || frameCount == 0 || denoiser is null)
                    {
                        return StreamCallbackResult.Continue;
                    }

                    if (IsMuted || IsDeafened)
                    {
                        chunkFill = 0;
                        ClearSpeakingState();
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

                        if (NoiseSuppressionEnabled)
                        {
                            denoiser.Denoise(chunk480.AsSpan(0, (int)FramesPerBuffer), finish: false);
                        }

                        var currentGain = Gain;
                        var peak = 0f;
                        for (var i = 0; i < (int)FramesPerBuffer; i++)
                        {
                            var s = SoftLimit(chunk480[i] * currentGain);
                            chunk480[i] = s;
                            var abs = MathF.Abs(s);
                            if (abs > peak) peak = abs;
                        }

                        byte[]? packetToSend = null;
                        bool? speakingTransition = null;

                        lock (_captureStateLock)
                        {
                            var now = Environment.TickCount64;
                            var justStoppedSpeaking = false;

                            if (peak >= VoiceActivityThreshold)
                            {
                                _lastVoiceActivityTicks = now;
                                if (!_isCurrentlySpeaking)
                                {
                                    _isCurrentlySpeaking = true;
                                    _applyFadeInOnNextPacket = true;
                                    speakingTransition = true;
                                }
                            }
                            else if (_isCurrentlySpeaking && now - _lastVoiceActivityTicks > SpeakingHoldMs)
                            {
                                _isCurrentlySpeaking = false;
                                justStoppedSpeaking = true;
                                speakingTransition = false;
                            }

                            if (!_isCurrentlySpeaking && !justStoppedSpeaking)
                            {
                                _accumulatedFramesCount = 0;
                            }
                            else
                            {
                                var dstOffset = _accumulatedFramesCount * (int)FramesPerBuffer;
                                Array.Copy(chunk480, 0, _accumulatedSamples, dstOffset, (int)FramesPerBuffer);
                                _accumulatedFramesCount++;

                                if (_accumulatedFramesCount >= FramesPerNetworkPacket || justStoppedSpeaking)
                                {
                                    var totalSamples = _accumulatedFramesCount * (int)FramesPerBuffer;
                                    _accumulatedFramesCount = 0;

                                    if (totalSamples > 0)
                                    {
                                        var fadeIn = _applyFadeInOnNextPacket;
                                        _applyFadeInOnNextPacket = false;

                                        for (var i = 0; i < totalSamples; i++)
                                        {
                                            var sample = _accumulatedSamples[i];
                                            if (fadeIn && i < 240)
                                            {
                                                sample *= (i + 1f) / 240f;
                                            }

                                            if (justStoppedSpeaking && i > totalSamples - 240)
                                            {
                                                var fade = (float)(totalSamples - i) / 240f;
                                                sample *= Math.Clamp(fade, 0f, 1f);
                                            }

                                            _accumulatedSamples[i] = sample;
                                        }

                                        if (encoder is not null)
                                        {
                                            var encodedLen = encoder.Encode(
                                                _accumulatedSamples.AsSpan(0, totalSamples),
                                                totalSamples,
                                                _opusEncodeScratch.AsSpan(),
                                                _opusEncodeScratch.Length);
                                            if (encodedLen > 0)
                                            {
                                                packetToSend = new byte[1 + encodedLen];
                                                packetToSend[0] = 6; // Byte 0 = 6 (Voz Opus comprimida)
                                                Buffer.BlockCopy(_opusEncodeScratch, 0, packetToSend, 1, encodedLen);
                                            }
                                        }
                                        else
                                        {
                                            packetToSend = new byte[1 + totalSamples * 2];
                                            packetToSend[0] = 3; // Byte 0 = 3 (Fallback PCM16)
                                            for (var i = 0; i < totalSamples; i++)
                                            {
                                                var pcm16 = (short)(_accumulatedSamples[i] * 32767f);
                                                packetToSend[1 + i * 2] = (byte)(pcm16 & 0xFF);
                                                packetToSend[2 + i * 2] = (byte)((pcm16 >> 8) & 0xFF);
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        if (speakingTransition is bool startedSpeaking)
                        {
                            SpeakingStateChanged?.Invoke(startedSpeaking);
                        }

                        if (packetToSend is not null)
                        {
                            VoicePacketCaptured?.Invoke(packetToSend);
                        }
                    }

                    return StreamCallbackResult.Continue;
                };

                _inputStream = new Stream(
                    inParams: inputParams,
                    outParams: null,
                    sampleRate: SampleRate,
                    framesPerBuffer: FramesPerBuffer,
                    streamFlags: StreamFlags.ClipOff,
                    callback: _captureCallback,
                    userData: IntPtr.Zero);

                _inputStream.Start();
            }
            catch
            {
                StopCaptureInternal();
            }
        }
    }

    public void PlayIncomingVoicePacket(byte[] packet, int offset, int count, string? senderUsername = null)
    {
        if (IsDeafened || packet is null || offset < 0 || count <= 0 || offset + count > packet.Length)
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
        if (IsDeafened || packet is null || offset < 0 || count <= 0 || offset + count > packet.Length)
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

        lock (_opusDecodeLock)
        {
            if (_decodersPendingReset.TryRemove(key, out _))
            {
                decoder.ResetState();
            }

            int decodedSamples;
            try
            {
                decodedSamples = decoder.Decode(
                    packet.AsSpan(offset, count),
                    _opusDecodeShorts.AsSpan(),
                    5760,
                    false);
            }
            catch (Concentus.OpusException)
            {
                return;
            }

            if (decodedSamples <= 0 || decodedSamples > _opusDecodeShorts.Length)
            {
                return;
            }

            var decodedBytes = decodedSamples * 2;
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
        lock (_lifecycleLock)
        {
            StopCaptureInternal();
        }
    }

    private void StopCaptureInternal()
    {
        var stream = _inputStream;
        _inputStream = null;
        _captureCallback = null;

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
            ClearSpeakingState();
            try { stream?.Dispose(); } catch { }
            try { _denoiser?.Dispose(); } catch { }
            _denoiser = null;
            _opusEncoder = null;

            if (_portAudioInitialized)
            {
                PortAudioLifecycle.Release();
                _portAudioInitialized = false;
            }
        }
    }

    public void StopPlayback()
    {
        _player.Stop();
        lock (_opusDecodeLock)
        {
            _opusDecoders.Clear();
            _decodersPendingReset.Clear();
        }
    }

    public void Dispose()
    {
        StopCapture();
        _player.Dispose();
    }
}
