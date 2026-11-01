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
        if (!OperatingSystem.IsWindows() || pcmBytes.Length == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            var fmt = new WaveFormatEx
            {
                wFormatTag = 1,
                nChannels = 1,
                nSamplesPerSec = StoredSampleRate,
                nAvgBytesPerSec = StoredSampleRate * 2,
                nBlockAlign = 2,
                wBitsPerSample = 16,
                cbSize = 0
            };

            if (waveOutOpen(out var hWaveOut, -1, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) != 0)
            {
                return;
            }

            var dataPtr = Marshal.AllocHGlobal(pcmBytes.Length);
            Marshal.Copy(pcmBytes, 0, dataPtr, pcmBytes.Length);

            var hdr = new WaveHdr
            {
                lpData = dataPtr,
                dwBufferLength = (uint)pcmBytes.Length,
                dwFlags = 0
            };

            var hdrSize = Marshal.SizeOf<WaveHdr>();
            var hdrPtr = Marshal.AllocHGlobal(hdrSize);
            Marshal.StructureToPtr(hdr, hdrPtr, false);

            try
            {
                if (waveOutPrepareHeader(hWaveOut, hdrPtr, (uint)hdrSize) == 0)
                {
                    waveOutWrite(hWaveOut, hdrPtr, (uint)hdrSize);
                    var durationMs = (int)((pcmBytes.Length / (double)(StoredSampleRate * 2)) * 1000) + 250;
                    await Task.Delay(Math.Clamp(durationMs, 300, 120000));
                    waveOutUnprepareHeader(hWaveOut, hdrPtr, (uint)hdrSize);
                }
            }
            finally
            {
                waveOutReset(hWaveOut);
                waveOutClose(hWaveOut);
                Marshal.FreeHGlobal(dataPtr);
                Marshal.FreeHGlobal(hdrPtr);
            }
        });
    }

    public void Dispose()
    {
        StopRecordingInternal();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public short wFormatTag;
        public short nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public short nBlockAlign;
        public short wBitsPerSample;
        public short cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(out IntPtr phwo, int uDeviceID, ref WaveFormatEx pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(IntPtr hwo);
}

