using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Corvus.Audio;

public enum UiSoundType
{
    JoinCall,
    LeaveCall,
    Mute,
    Unmute
}

public sealed class SoundEffectsService
{
    private const uint SoundSync = 0x0000;
    private const uint SoundAsync = 0x0001;
    private const uint SoundNoDefault = 0x0002;
    private const uint SoundMemory = 0x0004;
    private const uint SoundLoop = 0x0008;
    private const uint SoundPurge = 0x0040;
    private const uint SoundFilename = 0x00020000;

    private static readonly object ExtractLock = new();
    private readonly object _directCallRingLock = new();
    private volatile bool _isDirectCallRinging;
    private readonly byte[] _joinWav;
    private readonly byte[] _leaveWav;
    private readonly byte[] _muteWav;
    private readonly byte[] _unmuteWav;

    public SoundEffectsService()
    {
        _joinWav = GenerateGothicChimeWav(
            (196f, 0, 520, 0.24f),
            (293.66f, 105, 620, 0.19f));
        _leaveWav = GenerateGothicChimeWav(
            (293.66f, 0, 360, 0.22f),
            (196f, 95, 500, 0.2f));
        _muteWav = GenerateRavenCallWav(820f, 430f, 260, 0.2f);
        _unmuteWav = GenerateRavenCallWav(470f, 760f, 190, 0.17f);
    }

    public void PlayJoinCall() => Play(UiSoundType.JoinCall);

    public void PlayLeaveCall() => Play(UiSoundType.LeaveCall);

    public void PlayMute() => Play(UiSoundType.Mute);

    public void PlayUnmute() => Play(UiSoundType.Unmute);

    private static string? ResolveSoundFilePath(string fileName)
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Assets", "Sounds", fileName),
            Path.Combine(Directory.GetCurrentDirectory(), "Assets", "Sounds", fileName),
            Path.Combine(Directory.GetCurrentDirectory(), "Corvus", "Assets", "Sounds", fileName)
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        try
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "CorvusAudioAssets");
            var extractedPath = Path.Combine(tempDir, fileName);
            lock (ExtractLock)
            {
                Directory.CreateDirectory(tempDir);
                if (!File.Exists(extractedPath))
                {
                    var uri = new Uri($"avares://Corvus/Assets/Sounds/{fileName}");
                    if (Avalonia.Platform.AssetLoader.Exists(uri))
                    {
                        var tmpPath = Path.Combine(tempDir, $"{fileName}.{Guid.NewGuid():N}.tmp");
                        try
                        {
                            using (var assetStream = Avalonia.Platform.AssetLoader.Open(uri))
                            using (var fileStream = File.Create(tmpPath))
                            {
                                assetStream.CopyTo(fileStream);
                            }

                            File.Move(tmpPath, extractedPath, overwrite: true);
                        }
                        finally
                        {
                            if (File.Exists(tmpPath))
                            {
                                try { File.Delete(tmpPath); } catch { }
                            }
                        }
                    }
                }
            }

            if (File.Exists(extractedPath))
            {
                return extractedPath;
            }
        }
        catch
        {
        }

        return null;
    }

    public void StartDirectCallRinging()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        var filePath = ResolveSoundFilePath("direct-call.wav");
        if (filePath is null)
        {
            System.Diagnostics.Trace.TraceError("Direct call ringtone not found: direct-call.wav");
            return;
        }

        lock (_directCallRingLock)
        {
            _isDirectCallRinging = true;
            try
            {
                if (!PlaySoundFile(filePath, IntPtr.Zero,
                        SoundAsync | SoundLoop | SoundFilename | SoundNoDefault))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceError($"Failed to play direct call ringtone: {ex}");
            }
        }
    }

    public void StopDirectCallRinging()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        lock (_directCallRingLock)
        {
            _isDirectCallRinging = false;
            PlaySoundStop(IntPtr.Zero, IntPtr.Zero, SoundPurge);
        }
    }

    private void Play(UiSoundType soundType)
    {
        _ = Task.Run(() =>
        {
            try
            {
                lock (_directCallRingLock)
                {
                    if (_isDirectCallRinging && soundType == UiSoundType.LeaveCall)
                    {
                        return;
                    }
                }

                var fileName = soundType switch
                {
                    UiSoundType.JoinCall => "join.wav",
                    UiSoundType.LeaveCall => "leave.wav",
                    UiSoundType.Mute => "mute.wav",
                    UiSoundType.Unmute => "unmute.wav",
                    _ => throw new ArgumentOutOfRangeException(nameof(soundType), soundType, null)
                };
                var filePath = ResolveSoundFilePath(fileName);

                if (filePath is not null)
                {
                    if (soundType == UiSoundType.JoinCall)
                    {
                        PlayWavBytes(GenerateDoubleSpeedWav(File.ReadAllBytes(filePath)));
                    }
                    else
                    {
                        PlayWavFile(filePath);
                    }
                }
                else
                {
                    var wavData = soundType switch
                    {
                        UiSoundType.JoinCall => _joinWav,
                        UiSoundType.LeaveCall => _leaveWav,
                        UiSoundType.Mute => _muteWav,
                        UiSoundType.Unmute => _unmuteWav,
                        _ => throw new ArgumentOutOfRangeException(nameof(soundType), soundType, null)
                    };

                    if (soundType == UiSoundType.JoinCall)
                    {
                        wavData = GenerateDoubleSpeedWav(wavData);
                    }

                    PlayWavBytes(wavData);
                }

                lock (_directCallRingLock)
                {
                    if (_isDirectCallRinging)
                    {
                        var ringPath = ResolveSoundFilePath("direct-call.wav");
                        if (ringPath is not null && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                        {
                            PlaySoundFile(ringPath, IntPtr.Zero, SoundAsync | SoundLoop | SoundFilename | SoundNoDefault);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceError($"Failed to play {soundType} sound: {ex}");
            }
        });
    }

    private static void PlayWavFile(string filePath)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            if (!PlaySoundFile(filePath, IntPtr.Zero, SoundSync | SoundFilename | SoundNoDefault))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
    }

    private static void PlayWavBytes(byte[] wavBytes)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            if (!PlaySoundData(wavBytes, IntPtr.Zero, SoundSync | SoundMemory | SoundNoDefault))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
    }

    private static byte[] GenerateDoubleSpeedWav(byte[] wavBytes)
    {
        if (wavBytes.Length < 12
            || !wavBytes.AsSpan(0, 4).SequenceEqual("RIFF"u8)
            || !wavBytes.AsSpan(8, 4).SequenceEqual("WAVE"u8))
        {
            throw new InvalidDataException("The join sound is not a valid RIFF/WAVE file.");
        }

        var chunkOffset = 12;
        while (chunkOffset <= wavBytes.Length - 8)
        {
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(
                wavBytes.AsSpan(chunkOffset + 4, sizeof(uint)));
            if (chunkSize > int.MaxValue || chunkSize > wavBytes.Length - chunkOffset - 8)
            {
                throw new InvalidDataException("The join sound contains an invalid WAV chunk.");
            }

            if (wavBytes.AsSpan(chunkOffset, 4).SequenceEqual("fmt "u8))
            {
                if (chunkSize < 16)
                {
                    throw new InvalidDataException("The join sound has an incomplete WAV format chunk.");
                }

                var formatOffset = chunkOffset + 8;
                var audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(
                    wavBytes.AsSpan(formatOffset, sizeof(ushort)));
                if (audioFormat != 1)
                {
                    throw new InvalidDataException("The join sound must use uncompressed PCM to play at double speed.");
                }

                var sampleRateOffset = formatOffset + 4;
                var byteRateOffset = formatOffset + 8;
                var sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(
                    wavBytes.AsSpan(sampleRateOffset, sizeof(uint)));
                var byteRate = BinaryPrimitives.ReadUInt32LittleEndian(
                    wavBytes.AsSpan(byteRateOffset, sizeof(uint)));
                if (sampleRate == 0 || sampleRate > uint.MaxValue / 2 || byteRate > uint.MaxValue / 2)
                {
                    throw new InvalidDataException("The join sound's WAV sample rate cannot be doubled.");
                }

                var spedUpWav = (byte[])wavBytes.Clone();
                BinaryPrimitives.WriteUInt32LittleEndian(
                    spedUpWav.AsSpan(sampleRateOffset, sizeof(uint)), sampleRate * 2);
                BinaryPrimitives.WriteUInt32LittleEndian(
                    spedUpWav.AsSpan(byteRateOffset, sizeof(uint)), byteRate * 2);
                return spedUpWav;
            }

            chunkOffset += 8 + (int)chunkSize + (int)(chunkSize & 1);
        }

        throw new InvalidDataException("The join sound is missing its WAV format chunk.");
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "PlaySoundW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySoundFile(string sound, IntPtr module, uint flags);

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySoundStop(IntPtr sound, IntPtr module, uint flags);

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySoundData([In] byte[] sound, IntPtr module, uint flags);

    private static byte[] GenerateGothicChimeWav(
        params (float Frequency, int StartMs, int DurationMs, float Volume)[] notes)
    {
        const int sampleRate = 44100;
        var sampleCount = 0;
        foreach (var note in notes)
        {
            sampleCount = Math.Max(sampleCount,
                sampleRate * (note.StartMs + note.DurationMs) / 1000);
        }

        var samples = new short[sampleCount];

        for (var i = 0; i < sampleCount; i++)
        {
            var value = 0d;
            foreach (var note in notes)
            {
                var startSample = sampleRate * note.StartMs / 1000;
                var noteSample = i - startSample;
                var noteLength = sampleRate * note.DurationMs / 1000;
                if (noteSample < 0 || noteSample >= noteLength)
                {
                    continue;
                }

                var time = (double)noteSample / sampleRate;
                var progress = (double)noteSample / noteLength;
                var attack = Math.Min(1, progress * 35);
                var envelope = attack * Math.Exp(-4.2 * progress);
                var phase = 2 * Math.PI * note.Frequency * time;
                var bellTone = Math.Sin(phase) * 0.58
                    + Math.Sin(phase * 2.01) * 0.23
                    + Math.Sin(phase * 2.76) * 0.12
                    + Math.Sin(phase * 4.08) * 0.07;
                value += bellTone * envelope * note.Volume;
            }

            samples[i] = ToPcmSample(value);
        }

        return CreateMonoPcmWav(samples, sampleRate);
    }

    private static byte[] GenerateRavenCallWav(
        float startFrequency,
        float endFrequency,
        int durationMs,
        float volume)
    {
        const int sampleRate = 44100;
        var sampleCount = sampleRate * durationMs / 1000;
        var samples = new short[sampleCount];
        var durationSeconds = (double)durationMs / 1000;
        var sweepRatio = endFrequency / startFrequency;
        var logarithmicSweep = Math.Log(sweepRatio);

        for (var i = 0; i < sampleCount; i++)
        {
            var progress = (double)i / sampleCount;
            var time = (double)i / sampleRate;
            var vibrato = Math.Sin(2 * Math.PI * 17 * time) * 0.035;
            var phaseCycles = Math.Abs(logarithmicSweep) < 1e-6
                ? startFrequency * time
                : startFrequency * durationSeconds * (Math.Pow(sweepRatio, progress) - 1) / logarithmicSweep;
            var phase = 2 * Math.PI * (phaseCycles + vibrato);
            var rasp = Math.Sin(phase * 5.2 + Math.Sin(2 * Math.PI * 23 * time)) * 0.12;
            var call = Math.Sin(phase) * 0.48
                + Math.Sin(phase * 2.03) * 0.25
                + Math.Sin(phase * 3.07) * 0.15
                + rasp;
            var envelope = Math.Min(1, progress * 18) * Math.Pow(1 - progress, 1.5);
            samples[i] = ToPcmSample(call * envelope * volume);
        }

        return CreateMonoPcmWav(samples, sampleRate);
    }

    private static short ToPcmSample(double value)
    {
        return (short)Math.Clamp(value * short.MaxValue, short.MinValue, short.MaxValue);
    }

    private static byte[] CreateMonoPcmWav(short[] samples, int sampleRate)
    {
        var dataChunkSize = samples.Length * sizeof(short);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);

        writer.Write("RIFF"u8);
        writer.Write(36 + dataChunkSize);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * sizeof(short));
        writer.Write((short)sizeof(short));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataChunkSize);
        foreach (var sample in samples)
        {
            writer.Write(sample);
        }

        return stream.ToArray();
    }
}
