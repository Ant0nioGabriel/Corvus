using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace Corvus.Audio;

/// <summary>
/// Captura o áudio do sistema via WASAPI Loopback (para quem transmite a tela)
/// e reproduz o áudio recebido da transmissão com controle de volume e mute (para quem assiste).
/// </summary>
public sealed class StreamAudioService : IDisposable
{
    private const int SampleRate = 48000;
    private const short Channels = 2;
    private const short BitsPerSample = 16;
    private const uint AudclntStreamFlagsLoopback = 0x00020000;
    private const uint AudclntStreamFlagsAutoConvertPcm = 0x80000000;
    private const uint AudclntStreamFlagsSrcDefaultQuality = 0x08000000;
    private const uint AudclntBufferFlagsSilent = 0x2;

    private CancellationTokenSource? _captureCts;
    private Task? _captureTask;
    private bool _muteOutgoingStreamAudio;

    // Player WaveOut para quem assiste à transmissão
    private IntPtr _hWaveOut = IntPtr.Zero;
    private readonly object _waveOutLock = new();
    private float _viewerVolume = 1.0f;
    private bool _viewerMuted;

    public event Action<byte[]>? AudioPacketCaptured;

    public bool MuteOutgoingStreamAudio
    {
        get => Volatile.Read(ref _muteOutgoingStreamAudio);
        set => Volatile.Write(ref _muteOutgoingStreamAudio, value);
    }

    public float ViewerVolume
    {
        get => Volatile.Read(ref _viewerVolume);
        set => Volatile.Write(ref _viewerVolume, Math.Clamp(value, 0f, 2f));
    }

    public bool ViewerMuted
    {
        get => Volatile.Read(ref _viewerMuted);
        set => Volatile.Write(ref _viewerMuted, value);
    }

    public void StartLoopbackCapture()
    {
        if (!OperatingSystem.IsWindows() || _captureCts is not null)
        {
            return;
        }

        _captureCts = new CancellationTokenSource();
        var token = _captureCts.Token;
        _captureTask = Task.Run(() =>
        {
            if (OperatingSystem.IsWindows())
            {
                CaptureLoopbackThread(token);
            }
        }, token);
    }

    public void StopLoopbackCapture()
    {
        var cts = _captureCts;
        _captureCts = null;
        _captureTask = null;

        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    [SupportedOSPlatform("windows")]
    private void CaptureLoopbackThread(CancellationToken token)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;

        try
        {
            var clsidEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
            var type = Type.GetTypeFromCLSID(clsidEnumerator);
            if (type is null)
            {
                return;
            }

            enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(type);
            if (enumerator is null)
            {
                return;
            }

            // eRender = 0 (Saída de áudio padrão do Windows), eConsole = 0
            if (enumerator.GetDefaultAudioEndpoint(0, 0, out device) != 0 || device is null)
            {
                return;
            }

            var iidAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
            if (device.Activate(ref iidAudioClient, 1, IntPtr.Zero, out var audioClientObj) != 0)
            {
                return;
            }
            audioClient = (IAudioClient)audioClientObj;

            var format = CreatePcmFormat();
            var flags = AudclntStreamFlagsLoopback |
                        AudclntStreamFlagsAutoConvertPcm |
                        AudclntStreamFlagsSrcDefaultQuality;

            // Buffer de 50ms (500_000 unidades de 100ns)
            if (audioClient.Initialize(0, flags, 500_000, 0, ref format, IntPtr.Zero) != 0)
            {
                return;
            }

            var iidCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
            if (audioClient.GetService(ref iidCaptureClient, out var captureObj) != 0)
            {
                return;
            }
            captureClient = (IAudioCaptureClient)captureObj;

            if (audioClient.Start() != 0)
            {
                return;
            }

            var bytesPerFrame = Channels * (BitsPerSample / 8); // 4 bytes por frame

            while (!token.IsCancellationRequested)
            {
                Thread.Sleep(15);

                while (!token.IsCancellationRequested &&
                       captureClient.GetNextPacketSize(out var packetFrames) == 0 &&
                       packetFrames > 0)
                {
                    if (captureClient.GetBuffer(
                            out var dataPtr,
                            out var framesToRead,
                            out var bufferFlags,
                            out _,
                            out _) != 0)
                    {
                        break;
                    }

                    try
                    {
                        var byteCount = (int)framesToRead * bytesPerFrame;
                        if (byteCount > 0 &&
                            !MuteOutgoingStreamAudio &&
                            (bufferFlags & AudclntBufferFlagsSilent) == 0)
                        {
                            var packet = new byte[byteCount + 1];
                            packet[0] = 2; // Byte 0 = 2 (Áudio da transmissão)
                            Marshal.Copy(dataPtr, packet, 1, byteCount);
                            AudioPacketCaptured?.Invoke(packet);
                        }
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(framesToRead);
                    }
                }
            }

            audioClient.Stop();
        }
        catch
        {
        }
        finally
        {
            if (captureClient is not null) Marshal.ReleaseComObject(captureClient);
            if (audioClient is not null) Marshal.ReleaseComObject(audioClient);
            if (device is not null) Marshal.ReleaseComObject(device);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
    }

    public void PlayReceivedAudioPacket(byte[] packet, int offset, int count)
    {
        if (!OperatingSystem.IsWindows() || ViewerMuted || count <= 0)
        {
            return;
        }

        var vol = ViewerVolume;
        if (vol <= 0.001f)
        {
            return;
        }

        lock (_waveOutLock)
        {
            if (_hWaveOut == IntPtr.Zero)
            {
                var fmt = CreatePcmFormat();
                if (waveOutOpen(out _hWaveOut, -1, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) != 0)
                {
                    _hWaveOut = IntPtr.Zero;
                    return;
                }
            }

            var pcmBytes = new byte[count];
            Buffer.BlockCopy(packet, offset, pcmBytes, 0, count);

            // Aplica o ganho de volume escolhido por quem assiste (0% a 200%)
            if (Math.Abs(vol - 1.0f) > 0.01f)
            {
                var sampleCount = count / 2;
                for (var i = 0; i < sampleCount; i++)
                {
                    var sample = BitConverter.ToInt16(pcmBytes, i * 2);
                    var scaled = (int)(sample * vol);
                    var clamped = (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
                    pcmBytes[i * 2] = (byte)(clamped & 0xFF);
                    pcmBytes[i * 2 + 1] = (byte)((clamped >> 8) & 0xFF);
                }
            }

            var dataPtr = Marshal.AllocHGlobal(count);
            Marshal.Copy(pcmBytes, 0, dataPtr, count);

            var hdr = new WaveHdr
            {
                lpData = dataPtr,
                dwBufferLength = (uint)count,
                dwFlags = 0
            };

            var hdrSize = Marshal.SizeOf<WaveHdr>();
            var hdrPtr = Marshal.AllocHGlobal(hdrSize);
            Marshal.StructureToPtr(hdr, hdrPtr, false);

            if (waveOutPrepareHeader(_hWaveOut, hdrPtr, (uint)hdrSize) == 0)
            {
                waveOutWrite(_hWaveOut, hdrPtr, (uint)hdrSize);
                // Libera o buffer após ser reproduzido (~120ms)
                _ = Task.Delay(250).ContinueWith(_ =>
                {
                    lock (_waveOutLock)
                    {
                        if (_hWaveOut != IntPtr.Zero)
                        {
                            waveOutUnprepareHeader(_hWaveOut, hdrPtr, (uint)hdrSize);
                        }
                    }
                    Marshal.FreeHGlobal(dataPtr);
                    Marshal.FreeHGlobal(hdrPtr);
                });
            }
            else
            {
                Marshal.FreeHGlobal(dataPtr);
                Marshal.FreeHGlobal(hdrPtr);
            }
        }
    }

    public void StopViewerPlayback()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (_waveOutLock)
        {
            if (_hWaveOut != IntPtr.Zero)
            {
                waveOutReset(_hWaveOut);
                waveOutClose(_hWaveOut);
                _hWaveOut = IntPtr.Zero;
            }
        }
    }

    private static WaveFormatEx CreatePcmFormat()
    {
        var blockAlign = (short)(Channels * (BitsPerSample / 8));
        return new WaveFormatEx
        {
            wFormatTag = 1, // WAVE_FORMAT_PCM
            nChannels = Channels,
            nSamplesPerSec = SampleRate,
            nAvgBytesPerSec = (uint)(SampleRate * blockAlign),
            nBlockAlign = blockAlign,
            wBitsPerSample = BitsPerSample,
            cbSize = 0
        };
    }

    public void Dispose()
    {
        StopLoopbackCapture();
        StopViewerPlayback();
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
    private static extern int waveOutOpen(
        out IntPtr phwo,
        int uDeviceID,
        ref WaveFormatEx pwfx,
        IntPtr dwCallback,
        IntPtr dwInstance,
        uint fdwOpen);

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

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IntPtr ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IntPtr ppDevice);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IntPtr ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out uint pdwState);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, ref WaveFormatEx pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, ref WaveFormatEx pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }
}
