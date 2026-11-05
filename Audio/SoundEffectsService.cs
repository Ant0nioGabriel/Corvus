using System;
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
    private const uint SoundMemory = 0x0004;
    private const uint SoundFilename = 0x00020000;

    private readonly byte[] _joinWav;
    private readonly byte[] _leaveWav;
    private readonly byte[] _muteWav;
    private readonly byte[] _unmuteWav;

    public SoundEffectsService()
    {
        _joinWav = GenerateDualToneWav(220f, 75, 329.63f, 130, 18, 0.28f);
        _leaveWav = GenerateDualToneWav(392f, 75, 261.63f, 130, 18, 0.28f);
        _muteWav = GenerateDualToneWav(523.25f, 75, 349.23f, 130, 18, 0.28f);
        _unmuteWav = GenerateDualToneWav(392f, 75, 587.33f, 130, 18, 0.28f);
    }

    public void PlayJoinCall() => Play(UiSoundType.JoinCall);

    public void PlayLeaveCall() => Play(UiSoundType.LeaveCall);

    public void PlayMute() => Play(UiSoundType.Mute);

    public void PlayUnmute() => Play(UiSoundType.Unmute);

    private void Play(UiSoundType soundType)
    {
        _ = Task.Run(() =>
        {
            try
            {
                var fileName = soundType switch
                {
                    UiSoundType.JoinCall => "join.wav",
                    UiSoundType.LeaveCall => "leave.wav",
                    UiSoundType.Mute => "mute.wav",
                    UiSoundType.Unmute => "unmute.wav",
                    _ => throw new ArgumentOutOfRangeException(nameof(soundType), soundType, null)
                };
                var filePath = Path.Combine(AppContext.BaseDirectory, "Assets", "Sounds", fileName);

                if (File.Exists(filePath))
                {
                    PlayWavFile(filePath);
                    return;
                }

                var wavData = soundType switch
                {
                    UiSoundType.JoinCall => _joinWav,
                    UiSoundType.LeaveCall => _leaveWav,
                    UiSoundType.Mute => _muteWav,
                    UiSoundType.Unmute => _unmuteWav,
                    _ => throw new ArgumentOutOfRangeException(nameof(soundType), soundType, null)
                };

                PlayWavBytes(wavData);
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
            if (!PlaySoundFile(filePath, IntPtr.Zero, SoundSync | SoundFilename))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
    }

    private static void PlayWavBytes(byte[] wavBytes)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            if (!PlaySoundData(wavBytes, IntPtr.Zero, SoundSync | SoundMemory))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "PlaySoundW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySoundFile(string sound, IntPtr module, uint flags);

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySoundData([In] byte[] sound, IntPtr module, uint flags);

    private static byte[] GenerateDualToneWav(
        float firstFrequency,
        int firstDurationMs,
        float secondFrequency,
        int secondDurationMs,
        int gapMs,
        float volume)
    {
        const int sampleRate = 44100;
        var firstSamples = sampleRate * firstDurationMs / 1000;
        var gapSamples = sampleRate * gapMs / 1000;
        var secondSamples = sampleRate * secondDurationMs / 1000;
        var totalSamples = firstSamples + gapSamples + secondSamples;
        var dataChunkSize = totalSamples * sizeof(short);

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

        WriteNoteSamples(writer, firstFrequency, firstSamples, sampleRate, volume);
        for (var i = 0; i < gapSamples; i++)
        {
            writer.Write((short)0);
        }

        WriteNoteSamples(writer, secondFrequency, secondSamples, sampleRate, volume);
        return stream.ToArray();
    }

    private static void WriteNoteSamples(
        BinaryWriter writer,
        float frequency,
        int sampleCount,
        int sampleRate,
        float volume)
    {
        var attackSamples = Math.Max(1, (int)(sampleCount * 0.08));

        for (var i = 0; i < sampleCount; i++)
        {
            var time = (double)i / sampleRate;
            var envelope = i < attackSamples
                ? (double)i / attackSamples
                : Math.Exp(-3.8 * (i - attackSamples) / (sampleCount - attackSamples));
            var wave = Math.Sin(2.0 * Math.PI * frequency * time) * 0.82
                + Math.Sin(2.0 * Math.PI * frequency * 2.0 * time) * 0.18;
            var sample = (short)Math.Clamp(
                wave * envelope * volume * short.MaxValue,
                short.MinValue,
                short.MaxValue);
            writer.Write(sample);
        }
    }
}
