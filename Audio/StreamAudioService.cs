using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Concentus;
using Concentus.Enums;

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

    private readonly object _loopbackLock = new();
    private CancellationTokenSource? _captureCts;
    private Task? _captureTask;
    private bool _muteOutgoingStreamAudio;

    // Player WaveOut para quem assiste à transmissão (Jitter buffer mais folgado para absorver frames de vídeo)
    private readonly PcmPlayer _viewerPlayer = new(SampleRate, Channels, prebufferMs: 180, maxBufferMs: 900);
    private readonly IOpusDecoder _opusDecoder = OpusCodecFactory.CreateDecoder(SampleRate, Channels);
    private readonly short[] _opusDecodeShorts = new short[5760 * Channels];
    private readonly byte[] _opusDecodeBytes = new byte[5760 * Channels * 2];
    private readonly object _opusDecodeLock = new();
    private float _viewerVolume = 1.0f;
    private bool _viewerMuted;

    public event Action<byte[]>? AudioPacketCaptured;

    public void SetOutputDevice(int? deviceIndex) => _viewerPlayer.SetOutputDevice(deviceIndex);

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
        set
        {
            Volatile.Write(ref _viewerMuted, value);
            if (value)
            {
                _viewerPlayer.ClearBuffer();
                lock (_opusDecodeLock)
                {
                    _opusDecoder.ResetState();
                }
            }
        }
    }

    public void StartLoopbackCapture(IntPtr targetWindowHandle = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (_loopbackLock)
        {
            if (_captureCts is not null)
            {
                return;
            }

            _captureCts = new CancellationTokenSource();
            var token = _captureCts.Token;
            _captureTask = Task.Run(() =>
            {
                if (OperatingSystem.IsWindows())
                {
                    CaptureLoopbackThread(targetWindowHandle, token);
                }
            }, token);
        }
    }

    public void RestartLoopbackCapture(IntPtr targetWindowHandle = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (_loopbackLock)
        {
            StopLoopbackCaptureLocked();
            _captureCts = new CancellationTokenSource();
            var token = _captureCts.Token;
            _captureTask = Task.Run(() =>
            {
                if (OperatingSystem.IsWindows())
                {
                    CaptureLoopbackThread(targetWindowHandle, token);
                }
            }, token);
        }
    }

    public void StopLoopbackCapture()
    {
        lock (_loopbackLock)
        {
            StopLoopbackCaptureLocked();
        }
    }

    private void StopLoopbackCaptureLocked()
    {
        var cts = _captureCts;
        var task = _captureTask;
        _captureCts = null;
        _captureTask = null;

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            if (task is not null)
            {
                try { task.Wait(2500); } catch { }
            }
            cts.Dispose();
        }
    }

    [SupportedOSPlatform("windows")]
    private void CaptureLoopbackThread(IntPtr targetWindowHandle, CancellationToken token)
    {
        const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
        var bytesPerFrame = Channels * (BitsPerSample / 8); // 4 bytes por frame
        const int opusFrameSamplesPerChannel = 960; // 20ms em 48kHz
        const int opusFrameShorts = opusFrameSamplesPerChannel * Channels; // 1920 shorts (estéreo)
        const int targetChunkBytes = opusFrameShorts * 2; // 3840 bytes PCM (20ms estéreo 16-bit)

        var opusEncoder = OpusCodecFactory.CreateEncoder(SampleRate, Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        opusEncoder.Bitrate = 96000;
        var pcmShorts = new short[opusFrameShorts];
        var opusScratch = new byte[1275];
        var rollingBuffer = new byte[targetChunkBytes * 8];
        var rollingCount = 0;

        while (!token.IsCancellationRequested)
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? audioClient = null;
            IAudioCaptureClient? captureClient = null;
            var deviceLost = false;

            try
            {
                var iidAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
                var format = CreatePcmFormat();
                var flags = AudclntStreamFlagsLoopback |
                            AudclntStreamFlagsAutoConvertPcm |
                            AudclntStreamFlagsSrcDefaultQuality;

                // Tenta primeiro Process Loopback (Windows 10 21H2+ / Windows 11):
                // Se Initialize falhar (ex: processo inválido ou sem sessão), cai no loopback padrão do sistema.
                audioClient = TryCreateProcessLoopbackAudioClient(targetWindowHandle, ref iidAudioClient);
                if (audioClient is not null)
                {
                    if (audioClient.Initialize(0, flags, 500_000, 0, ref format, IntPtr.Zero) != 0)
                    {
                        Marshal.ReleaseComObject(audioClient);
                        audioClient = null;
                    }
                }

                if (audioClient is null)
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

                    if (enumerator.GetDefaultAudioEndpoint(0, 0, out device) != 0 || device is null)
                    {
                        deviceLost = true;
                        continue;
                    }

                    if (device.Activate(ref iidAudioClient, 1, IntPtr.Zero, out var audioClientObj) != 0)
                    {
                        deviceLost = true;
                        continue;
                    }

                    audioClient = (IAudioClient)audioClientObj;
                    if (audioClient.Initialize(0, flags, 500_000, 0, ref format, IntPtr.Zero) != 0)
                    {
                        deviceLost = true;
                        continue;
                    }
                }

                var iidCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
                if (audioClient.GetService(ref iidCaptureClient, out var captureObj) != 0)
                {
                    deviceLost = true;
                    continue;
                }
                captureClient = (IAudioCaptureClient)captureObj;

                if (audioClient.Start() != 0)
                {
                    deviceLost = true;
                    continue;
                }

                rollingCount = 0;

                while (!token.IsCancellationRequested)
                {
                    if (token.WaitHandle.WaitOne(10))
                    {
                        break;
                    }

                    while (!token.IsCancellationRequested)
                    {
                        var nextHr = captureClient.GetNextPacketSize(out var packetFrames);
                        if (nextHr == AudclntEDeviceInvalidated || nextHr != 0)
                        {
                            deviceLost = true;
                            break;
                        }

                        if (packetFrames == 0)
                        {
                            break;
                        }

                        var bufHr = captureClient.GetBuffer(
                            out var dataPtr,
                            out var framesToRead,
                            out var bufferFlags,
                            out _,
                            out _);
                        if (bufHr != 0)
                        {
                            if (bufHr == AudclntEDeviceInvalidated)
                            {
                                deviceLost = true;
                            }
                            break;
                        }

                        try
                        {
                            if (MuteOutgoingStreamAudio)
                            {
                                rollingCount = 0;
                                continue;
                            }

                            var byteCount = (int)framesToRead * bytesPerFrame;
                            if (byteCount > 0)
                            {
                                if (rollingCount + byteCount > rollingBuffer.Length)
                                {
                                    var expanded = new byte[Math.Max(rollingBuffer.Length * 2, rollingCount + byteCount)];
                                    Buffer.BlockCopy(rollingBuffer, 0, expanded, 0, rollingCount);
                                    rollingBuffer = expanded;
                                }

                                if ((bufferFlags & AudclntBufferFlagsSilent) != 0)
                                {
                                    Array.Clear(rollingBuffer, rollingCount, byteCount);
                                }
                                else
                                {
                                    Marshal.Copy(dataPtr, rollingBuffer, rollingCount, byteCount);
                                }
                                rollingCount += byteCount;

                                while (rollingCount >= targetChunkBytes)
                                {
                                    for (var i = 0; i < opusFrameShorts; i++)
                                    {
                                        pcmShorts[i] = (short)(rollingBuffer[i * 2] | (rollingBuffer[i * 2 + 1] << 8));
                                    }

                                    var encodedLen = opusEncoder.Encode(
                                        pcmShorts.AsSpan(0, opusFrameShorts),
                                        opusFrameSamplesPerChannel,
                                        opusScratch.AsSpan(),
                                        opusScratch.Length);

                                    if (encodedLen > 0)
                                    {
                                        var packet = new byte[1 + encodedLen];
                                        packet[0] = 8; // Byte 0 = 8 (Áudio da transmissão comprimido em Opus estéreo)
                                        Buffer.BlockCopy(opusScratch, 0, packet, 1, encodedLen);
                                        AudioPacketCaptured?.Invoke(packet);
                                    }

                                    rollingCount -= targetChunkBytes;
                                    if (rollingCount > 0)
                                    {
                                        Buffer.BlockCopy(rollingBuffer, targetChunkBytes, rollingBuffer, 0, rollingCount);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            captureClient.ReleaseBuffer(framesToRead);
                        }
                    }

                    if (deviceLost)
                    {
                        break;
                    }
                }

                try { audioClient.Stop(); } catch { }
            }
            catch
            {
                deviceLost = true;
            }
            finally
            {
                if (captureClient is not null) Marshal.ReleaseComObject(captureClient);
                if (audioClient is not null) Marshal.ReleaseComObject(audioClient);
                if (device is not null) Marshal.ReleaseComObject(device);
                if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
            }

            if (!deviceLost || token.IsCancellationRequested)
            {
                break;
            }

            // Aguarda brevemente antes de reabrir o endpoint após desconexão/troca de fone
            if (token.WaitHandle.WaitOne(400))
            {
                break;
            }
        }
    }

    public void PlayReceivedAudioPacket(byte[] packet, int offset, int count)
    {
        if (!OperatingSystem.IsWindows() || ViewerMuted || packet is null || offset < 0 || count <= 0 || offset + count > packet.Length)
        {
            return;
        }

        if (offset >= 1 && packet[offset - 1] == 8)
        {
            PlayReceivedOpusAudioPacket(packet, offset, count);
            return;
        }

        var vol = ViewerVolume;
        if (vol <= 0.001f)
        {
            return;
        }

        _viewerPlayer.Write(packet, offset, count, vol);
    }

    public void PlayReceivedOpusAudioPacket(byte[] packet, int offset, int count)
    {
        if (!OperatingSystem.IsWindows() || ViewerMuted || packet is null || offset < 0 || count <= 0 || offset + count > packet.Length)
        {
            return;
        }

        var vol = ViewerVolume;
        if (vol <= 0.001f)
        {
            return;
        }

        lock (_opusDecodeLock)
        {
            int decodedFrames;
            try
            {
                decodedFrames = _opusDecoder.Decode(
                    packet.AsSpan(offset, count),
                    _opusDecodeShorts.AsSpan(),
                    5760,
                    false);
            }
            catch (Concentus.OpusException)
            {
                return;
            }

            if (decodedFrames <= 0)
            {
                return;
            }

            var totalShorts = decodedFrames * Channels;
            if (totalShorts > _opusDecodeShorts.Length)
            {
                return;
            }

            var decodedBytes = totalShorts * 2;
            for (var i = 0; i < totalShorts; i++)
            {
                var s = _opusDecodeShorts[i];
                _opusDecodeBytes[i * 2] = (byte)(s & 0xFF);
                _opusDecodeBytes[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
            }

            _viewerPlayer.Write(_opusDecodeBytes, 0, decodedBytes, vol);
        }
    }

    public void StopViewerPlayback()
    {
        _viewerPlayer.Stop();
        lock (_opusDecodeLock)
        {
            _opusDecoder.ResetState();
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
        _viewerPlayer.Dispose();
    }

    [SupportedOSPlatform("windows")]
    private static IAudioClient? TryCreateProcessLoopbackAudioClient(IntPtr targetWindowHandle, ref Guid iidAudioClient)
    {
        if (!Environment.Is64BitProcess)
        {
            return null;
        }

        uint targetPid = 0;
        if (targetWindowHandle != IntPtr.Zero)
        {
            _ = GetWindowThreadProcessId(targetWindowHandle, out targetPid);
        }

        var selfPid = (uint)Environment.ProcessId;
        var includeTargetTree = targetPid != 0 && targetPid != selfPid;

        var activationParams = new AudioClientActivationParams
        {
            ActivationType = 1, // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            ProcessLoopbackParams = new AudioClientProcessLoopbackParams
            {
                TargetProcessId = includeTargetTree ? targetPid : selfPid,
                ProcessLoopbackMode = includeTargetTree ? 0 : 1 // 0 = INCLUDE_TARGET_PROCESS_TREE, 1 = EXCLUDE_TARGET_PROCESS_TREE
            }
        };

        var blobSize = Marshal.SizeOf<AudioClientActivationParams>();
        var blobPtr = Marshal.AllocHGlobal(blobSize);
        var propPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
        IActivateAudioInterfaceAsyncOperation? op = null;
        try
        {
            Marshal.StructureToPtr(activationParams, blobPtr, false);
            var propVariant = new PropVariantBlob
            {
                vt = 65, // VT_BLOB
                cbSize = (uint)blobSize,
                pBlobData = blobPtr
            };
            Marshal.StructureToPtr(propVariant, propPtr, false);

            var handler = new ActivateCompletionHandler();
            var hr = ActivateAudioInterfaceAsync(
                "VAD\\Process_Loopback",
                ref iidAudioClient,
                propPtr,
                handler,
                out op);

            if (hr != 0 || op is null)
            {
                return null;
            }

            var completed = handler.Task.Wait(2000);
            if (!completed)
            {
                handler.MarkTimedOut();
                return null;
            }

            return handler.Task.Result;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (op is not null) Marshal.ReleaseComObject(op);
            Marshal.FreeHGlobal(propPtr);
            Marshal.FreeHGlobal(blobPtr);
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProcessLoopbackParams
    {
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        public int ActivationType;
        public AudioClientProcessLoopbackParams ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariantBlob
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public uint cbSize;
        [FieldOffset(16)] public IntPtr pBlobData;
    }

    [ComImport]
    [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig]
        int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport]
    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig]
        int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComVisible(true)]
    private sealed class ActivateCompletionHandler : IActivateAudioInterfaceCompletionHandler
    {
        private readonly TaskCompletionSource<IAudioClient?> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _timedOut;
        public Task<IAudioClient?> Task => _tcs.Task;

        public void MarkTimedOut()
        {
            Interlocked.Exchange(ref _timedOut, 1);
            _tcs.TrySetResult(null);
        }

        [SupportedOSPlatform("windows")]
        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            if (!OperatingSystem.IsWindows())
            {
                _tcs.TrySetResult(null);
                return 0;
            }

            IAudioClient? client = null;
            try
            {
                if (activateOperation.GetActivateResult(out var hr, out var activated) == 0 && hr == 0)
                {
                    client = activated as IAudioClient;
                    if (client is null && activated is not null && Marshal.IsComObject(activated))
                    {
                        Marshal.ReleaseComObject(activated);
                    }
                }
            }
            catch
            {
            }

            if (Volatile.Read(ref _timedOut) != 0)
            {
                if (client is not null && Marshal.IsComObject(client))
                {
                    try { Marshal.ReleaseComObject(client); } catch { }
                }
                _tcs.TrySetResult(null);
            }
            else
            {
                _tcs.TrySetResult(client);
            }

            return 0;
        }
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
