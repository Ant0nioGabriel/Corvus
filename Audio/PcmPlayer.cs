using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using PortAudioSharp;

namespace Corvus.Audio;

/// <summary>
/// Reprodutor PCM16 com jitter buffer (ring buffer) e suavização anti-click (fade-in/fade-out) sobre PortAudio.
/// </summary>
public sealed class PcmPlayer : IDisposable
{
    private const long RetryCooldownMs = 2000;

    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly float[] _ring;
    private readonly int _prebufferSamples;
    private readonly object _ringLock = new();
    private readonly object _lifecycleLock = new();

    private int _readPos;
    private int _writePos;
    private int _count;
    private long _totalReadSamples;
    private readonly Dictionary<string, long> _speakerCursors = new(StringComparer.OrdinalIgnoreCase);
    private bool _primed;
    private float _lastSampleL;
    private float _lastSampleR;
    private int _emptyCallbacksCount;
    private bool _wasSilence = true;

    private Stream? _stream;
    private Stream.Callback? _callback;
    private float[] _scratch = new float[4096];
    private bool _portAudioInitialized;
    private long _nextRetryTicks;
    private int? _preferredDeviceIndex;
    private int _activeDeviceIndex = PortAudio.NoDevice;
    private long _lastWriteTicks;

    public PcmPlayer(int sampleRate, int channels, int prebufferMs, int maxBufferMs)
    {
        _sampleRate = sampleRate;
        _channels = channels;
        _prebufferSamples = sampleRate * channels * prebufferMs / 1000;
        _ring = new float[sampleRate * channels * maxBufferMs / 1000];
    }

    public void SetOutputDevice(int? deviceIndex)
    {
        bool shouldRestart;
        lock (_lifecycleLock)
        {
            _preferredDeviceIndex = deviceIndex;
            shouldRestart = _stream is not null && deviceIndex != _activeDeviceIndex;
        }

        if (shouldRestart)
        {
            Stop();
        }
    }

    public void ClearBuffer()
    {
        lock (_ringLock)
        {
            _readPos = 0;
            _writePos = 0;
            _count = 0;
            _totalReadSamples = 0;
            _speakerCursors.Clear();
            _primed = false;
            _lastSampleL = 0f;
            _lastSampleR = 0f;
            _emptyCallbacksCount = 0;
            _wasSilence = true;
        }
    }

    public void Write(byte[] data, int offset, int count, float volume = 1f)
    {
        var samples = count / 2;
        samples -= samples % _channels;
        if (samples <= 0 || samples > _ring.Length)
        {
            return;
        }

        if (!EnsureStarted())
        {
            return;
        }

        lock (_ringLock)
        {
            var overflow = _count + samples - _ring.Length;
            if (overflow > 0)
            {
                // Descarta apenas o excesso mantendo alinhamento de canais
                overflow = Math.Min(_count, (overflow + _channels - 1) / _channels * _channels);
                _readPos = (_readPos + overflow) % _ring.Length;
                _count -= overflow;
                _totalReadSamples += overflow;
            }

            for (var i = 0; i < samples; i++)
            {
                var pcm = (short)(data[offset + i * 2] | (data[offset + i * 2 + 1] << 8));
                _ring[_writePos] = Math.Clamp(pcm / 32768f * volume, -1f, 1f);
                _writePos = (_writePos + 1) % _ring.Length;
            }

            _count += samples;
            Volatile.Write(ref _lastWriteTicks, Environment.TickCount64);
        }
    }

    /// <summary>
    /// Soma (mixa) o pacote de áudio do participante sobre o que já está no buffer
    /// usando cursor próprio por remetente, evitando picotes quando vários amigos falam juntos.
    /// </summary>
    public void WriteOrMix(string? senderUsername, byte[] data, int offset, int count, float volume = 1f)
    {
        if (volume <= 0.001f)
        {
            return;
        }

        var samples = count / 2;
        samples -= samples % _channels;
        if (samples <= 0 || samples > _ring.Length)
        {
            return;
        }

        if (!EnsureStarted())
        {
            return;
        }

        var key = string.IsNullOrWhiteSpace(senderUsername) ? "__default__" : senderUsername;

        lock (_ringLock)
        {
            if (!_speakerCursors.TryGetValue(key, out var cursor) || cursor < _totalReadSamples)
            {
                cursor = _totalReadSamples;
            }

            var maxEnd = _totalReadSamples + _ring.Length;
            if (cursor + samples > maxEnd)
            {
                cursor = Math.Max(_totalReadSamples, maxEnd - samples);
                cursor -= (int)((cursor - _totalReadSamples) % _channels);
            }

            var startOffset = (int)(cursor - _totalReadSamples);
            var endOffset = startOffset + samples;
            if (endOffset > _count)
            {
                for (var k = _count; k < endOffset; k++)
                {
                    _ring[(_readPos + k) % _ring.Length] = 0f;
                }

                _count = endOffset;
                _writePos = (_readPos + _count) % _ring.Length;
            }

            for (var i = 0; i < samples; i++)
            {
                var idx = (_readPos + startOffset + i) % _ring.Length;
                var pcm = (short)(data[offset + i * 2] | (data[offset + i * 2 + 1] << 8));
                var sample = (pcm / 32768f) * volume;
                _ring[idx] = SoftLimit(_ring[idx] + sample);
            }

            _speakerCursors[key] = cursor + samples;
            Volatile.Write(ref _lastWriteTicks, Environment.TickCount64);

            if (_speakerCursors.Count > 32)
            {
                List<string>? stale = null;
                foreach (var kvp in _speakerCursors)
                {
                    if (kvp.Value < _totalReadSamples)
                    {
                        stale ??= new List<string>();
                        stale.Add(kvp.Key);
                    }
                }

                if (stale is not null)
                {
                    foreach (var s in stale)
                    {
                        _speakerCursors.Remove(s);
                    }
                }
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
            _activeDeviceIndex = PortAudio.NoDevice;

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

                    if (_portAudioInitialized)
                    {
                        PortAudioLifecycle.Release();
                        _portAudioInitialized = false;
                    }
                }
            }

            lock (_ringLock)
            {
                _readPos = 0;
                _writePos = 0;
                _count = 0;
                _totalReadSamples = 0;
                _speakerCursors.Clear();
                _primed = false;
                _lastSampleL = 0f;
                _lastSampleR = 0f;
                _emptyCallbacksCount = 0;
                _wasSilence = true;
            }
        }
    }

    public void Dispose() => Stop();

    private bool EnsureStarted()
    {
        var existing = Volatile.Read(ref _stream);
        if (existing is not null && existing.IsActive)
        {
            return true;
        }

        lock (_lifecycleLock)
        {
            if (_stream is not null)
            {
                if (_stream.IsActive)
                {
                    return true;
                }

                var deadStream = _stream;
                _stream = null;
                _activeDeviceIndex = PortAudio.NoDevice;
                try { deadStream.Stop(); } catch { }
                try { deadStream.Dispose(); } catch { }
                _callback = null;
                if (_portAudioInitialized)
                {
                    PortAudioLifecycle.Release();
                    _portAudioInitialized = false;
                }
            }

            if (Environment.TickCount64 < _nextRetryTicks)
            {
                return false;
            }

            Stream? stream = null;
            try
            {
                PortAudioLifecycle.Acquire();
                _portAudioInitialized = true;

                var device = PortAudio.NoDevice;
                DeviceInfo info = default;

                if (_preferredDeviceIndex is int preferred && preferred >= 0 && preferred < PortAudio.DeviceCount)
                {
                    try
                    {
                        var prefInfo = PortAudio.GetDeviceInfo(preferred);
                        if (prefInfo.maxOutputChannels >= _channels)
                        {
                            device = preferred;
                            info = prefInfo;
                        }
                    }
                    catch
                    {
                    }
                }

                if (device == PortAudio.NoDevice)
                {
                    device = PortAudio.DefaultOutputDevice;
                    if (device == PortAudio.NoDevice)
                    {
                        throw new InvalidOperationException("Sem dispositivo de saída.");
                    }

                    info = PortAudio.GetDeviceInfo(device);
                }

                var outParams = new StreamParameters
                {
                    device = device,
                    channelCount = _channels,
                    sampleFormat = SampleFormat.Float32,
                    // Usa latência ligeiramente mais folgada para evitar underruns do driver do Windows
                    suggestedLatency = Math.Max(0.035, info.defaultLowOutputLatency),
                    hostApiSpecificStreamInfo = IntPtr.Zero
                };

                _callback = OnOutput;
                stream = new Stream(
                    inParams: null,
                    outParams: outParams,
                    sampleRate: _sampleRate,
                    framesPerBuffer: 480, // Callback fixo de 10ms (muito mais estável que 0 variável)
                    streamFlags: StreamFlags.ClipOff,
                    callback: _callback,
                    userData: IntPtr.Zero);

                stream.Start();
                _activeDeviceIndex = device;
                _stream = stream;
                return true;
            }
            catch
            {
                _nextRetryTicks = Environment.TickCount64 + RetryCooldownMs;
                try { stream?.Dispose(); } catch { }
                _callback = null;
                _activeDeviceIndex = PortAudio.NoDevice;
                if (_portAudioInitialized)
                {
                    PortAudioLifecycle.Release();
                    _portAudioInitialized = false;
                }

                return false;
            }
        }
    }

    private StreamCallbackResult OnOutput(
        IntPtr input,
        IntPtr output,
        uint frameCount,
        ref StreamCallbackTimeInfo timeInfo,
        StreamCallbackFlags statusFlags,
        IntPtr userData)
    {
        if (output == IntPtr.Zero)
        {
            return StreamCallbackResult.Abort;
        }

        var wanted = (int)frameCount * _channels;
        if (wanted <= 0)
        {
            return StreamCallbackResult.Continue;
        }

        if (_scratch.Length < wanted)
        {
            _scratch = new float[wanted];
        }

        var scratch = _scratch;
        var copied = 0;

        lock (_ringLock)
        {
            if (!_primed && _count > 0 &&
                (_count >= _prebufferSamples || Environment.TickCount64 - Volatile.Read(ref _lastWriteTicks) > 120))
            {
                _primed = true;
                _emptyCallbacksCount = 0;
            }

            if (_primed && _count > 0)
            {
                copied = Math.Min(wanted, _count);
                for (var i = 0; i < copied; i++)
                {
                    scratch[i] = _ring[_readPos];
                    _readPos = (_readPos + 1) % _ring.Length;
                }

                _count -= copied;
                _totalReadSamples += copied;
                _emptyCallbacksCount = 0;
            }
            else if (_primed)
            {
                _emptyCallbacksCount++;
                // Só volta para _primed = false se ficar mais de ~60ms seguidos sem absolutamente nenhum pacote.
                // Isso evita que uma única oscilação de 10ms corte o áudio por 100ms!
                if (_emptyCallbacksCount > 6)
                {
                    _primed = false;
                }
            }
        }

        if (copied > 0)
        {
            if (_wasSilence)
            {
                var fadeFrames = Math.Min(copied / _channels, 240);
                for (var f = 0; f < fadeFrames; f++)
                {
                    var t = (f + 1f) / fadeFrames;
                    var idx = f * _channels;
                    scratch[idx] = _lastSampleL + (scratch[idx] - _lastSampleL) * t;
                    if (_channels > 1 && idx + 1 < copied)
                    {
                        scratch[idx + 1] = _lastSampleR + (scratch[idx + 1] - _lastSampleR) * t;
                    }
                }
                _wasSilence = false;
            }

            if (copied >= _channels)
            {
                _lastSampleL = scratch[copied - _channels];
                _lastSampleR = _channels > 1 ? scratch[copied - 1] : _lastSampleL;
            }
        }

        // Se faltarem amostras neste ciclo, aplica um decaimento exponencial suave (anti-pop/anti-pipoco)
        // em vez de cortar seco para 0.0f com Array.Clear!
        if (copied < wanted)
        {
            _wasSilence = true;
            for (var i = copied; i < wanted; i += _channels)
            {
                _lastSampleL *= 0.88f;
                if (MathF.Abs(_lastSampleL) < 0.0001f) _lastSampleL = 0f;
                scratch[i] = _lastSampleL;

                if (_channels > 1 && i + 1 < wanted)
                {
                    _lastSampleR *= 0.88f;
                    if (MathF.Abs(_lastSampleR) < 0.0001f) _lastSampleR = 0f;
                    scratch[i + 1] = _lastSampleR;
                }
            }
        }

        Marshal.Copy(scratch, 0, output, wanted);
        return StreamCallbackResult.Continue;
    }
}
