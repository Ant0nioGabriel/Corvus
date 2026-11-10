using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using PortAudioSharp;
using RNNoise.NET;

namespace Corvus.Audio;

public sealed class VoiceChatService : IDisposable
{
    private const int SampleRate = 48000;
    private const uint FramesPerBuffer = 480; // 10ms para o RNNoise
    private const float VoiceActivityThreshold = 0.025f;
    private const long SpeakingHoldMs = 280;

    private Stream? _inputStream;
    private Denoiser? _denoiser;
    private bool _portAudioInitialized;

    private readonly PcmPlayer _player = new(SampleRate, 1, prebufferMs: 40, maxBufferMs: 200);

    private bool _isMuted = true;
    private bool _isDeafened;
    private bool _noiseSuppressionEnabled = true;
    private float _gain = 1.0f;
    private bool _isCurrentlySpeaking;
    private long _lastVoiceActivityTicks;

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

            var inputParams = new StreamParameters
            {
                device = deviceIndex,
                channelCount = 1,
                sampleFormat = SampleFormat.Float32,
                suggestedLatency = inputInfo.defaultLowInputLatency,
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
                    var abs = Math.Abs(inputSamples[i] * currentGain);
                    if (abs > peak)
                    {
                        peak = abs;
                    }
                }

                var now = Environment.TickCount64;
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
                    SpeakingStateChanged?.Invoke(false);
                }

                if (!_isCurrentlySpeaking)
                {
                    return StreamCallbackResult.Continue;
                }

                var packet = new byte[1 + (int)frameCount * 2];
                packet[0] = 3; // Byte 0 = 3 (Voz do Microfone com RNNoise)

                for (var i = 0; i < (int)frameCount; i++)
                {
                    var sample = SoftLimit(inputSamples[i] * currentGain);
                    var pcm16 = (short)(sample * 32767f);
                    packet[1 + i * 2] = (byte)(pcm16 & 0xFF);
                    packet[2 + i * 2] = (byte)((pcm16 >> 8) & 0xFF);
                }

                VoicePacketCaptured?.Invoke(packet);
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

    public void PlayIncomingVoicePacket(byte[] packet, int offset, int count)
    {
        if (IsDeafened || count <= 0)
        {
            return;
        }

        _player.Write(packet, offset, count);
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
