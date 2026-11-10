using System;
using System.Runtime.InteropServices;
using System.Threading;
using PortAudioSharp;

namespace Corvus.Audio;

/// <summary>
/// Reprodutor PCM16 com jitter buffer (ring buffer) sobre PortAudio.
/// Não há buffers nativos para liberar manualmente: o dispositivo puxa os dados do ring buffer.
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
    private bool _primed;

    private Stream? _stream;
    private Stream.Callback? _callback;
    private float[] _scratch = new float[4096];
    private bool _portAudioInitialized;
    private long _nextRetryTicks;

    public PcmPlayer(int sampleRate, int channels, int prebufferMs, int maxBufferMs)
    {
        _sampleRate = sampleRate;
        _channels = channels;
        _prebufferSamples = sampleRate * channels * prebufferMs / 1000;
        _ring = new float[sampleRate * channels * maxBufferMs / 1000];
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
                // Rede em rajada: descarta o áudio mais antigo para manter a latência limitada.
                overflow = Math.Min(_count, (overflow + _channels - 1) / _channels * _channels);
                _readPos = (_readPos + overflow) % _ring.Length;
                _count -= overflow;
            }

            for (var i = 0; i < samples; i++)
            {
                var pcm = (short)(data[offset + i * 2] | (data[offset + i * 2 + 1] << 8));
                _ring[_writePos] = Math.Clamp(pcm / 32768f * volume, -1f, 1f);
                _writePos = (_writePos + 1) % _ring.Length;
            }

            _count += samples;
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            var stream = _stream;
            _stream = null;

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
                stream?.Dispose();
                _callback = null;

                if (_portAudioInitialized)
                {
                    try { PortAudio.Terminate(); } catch { }
                    _portAudioInitialized = false;
                }
            }
        }

        lock (_ringLock)
        {
            _readPos = 0;
            _writePos = 0;
            _count = 0;
            _primed = false;
        }
    }

    public void Dispose() => Stop();

    private bool EnsureStarted()
    {
        if (Volatile.Read(ref _stream) is not null)
        {
            return true;
        }

        lock (_lifecycleLock)
        {
            if (_stream is not null)
            {
                return true;
            }

            if (Environment.TickCount64 < _nextRetryTicks)
            {
                return false;
            }

            try
            {
                PortAudio.Initialize();
                _portAudioInitialized = true;

                var device = PortAudio.DefaultOutputDevice;
                if (device == PortAudio.NoDevice)
                {
                    throw new InvalidOperationException("Sem dispositivo de saída.");
                }

                var info = PortAudio.GetDeviceInfo(device);
                var outParams = new StreamParameters
                {
                    device = device,
                    channelCount = _channels,
                    sampleFormat = SampleFormat.Float32,
                    suggestedLatency = info.defaultLowOutputLatency,
                    hostApiSpecificStreamInfo = IntPtr.Zero
                };

                _callback = OnOutput;
                var stream = new Stream(
                    inParams: null,
                    outParams: outParams,
                    sampleRate: _sampleRate,
                    framesPerBuffer: 0,
                    streamFlags: StreamFlags.ClipOff,
                    callback: _callback,
                    userData: IntPtr.Zero);

                stream.Start();
                _stream = stream;
                return true;
            }
            catch
            {
                _nextRetryTicks = Environment.TickCount64 + RetryCooldownMs;
                _callback = null;
                if (_portAudioInitialized)
                {
                    try { PortAudio.Terminate(); } catch { }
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
        var wanted = (int)frameCount * _channels;
        if (_scratch.Length < wanted)
        {
            _scratch = new float[wanted];
        }

        var scratch = _scratch;
        var copied = 0;

        lock (_ringLock)
        {
            if (!_primed && _count >= _prebufferSamples)
            {
                _primed = true;
            }

            if (_primed)
            {
                copied = Math.Min(wanted, _count);
                for (var i = 0; i < copied; i++)
                {
                    scratch[i] = _ring[_readPos];
                    _readPos = (_readPos + 1) % _ring.Length;
                }

                _count -= copied;
                if (copied < wanted)
                {
                    // Falta de dados: volta a acumular antes de tocar de novo.
                    _primed = false;
                }
            }
        }

        if (copied < wanted)
        {
            Array.Clear(scratch, copied, wanted - copied);
        }

        Marshal.Copy(scratch, 0, output, wanted);
        return StreamCallbackResult.Continue;
    }
}
