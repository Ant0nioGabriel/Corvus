using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Corvus.Network;

/// <summary>
/// Guarda o token de sessão de cada servidor em %AppData%\Corvus\sessions.json.
/// O token vale por 30 dias e só funciona no servidor que o emitiu.
/// </summary>
internal static class SessionStore
{
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Corvus", "sessions.json");

    private static string Key(string serverAddress)
    {
        var raw = serverAddress.Trim();
        foreach (var prefix in new[] { "wss://", "ws://", "https://", "http://" })
        {
            if (raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                raw = raw[prefix.Length..];
                break;
            }
        }

        return raw.TrimEnd('/').ToLowerInvariant();
    }

    private static Dictionary<string, string> Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath)) ?? new();
            }
        }
        catch
        {
        }

        return new();
    }

    private static void Write(Dictionary<string, string> data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(data));
        }
        catch
        {
        }
    }

    public static string? Get(string serverAddress)
    {
        lock (Gate)
        {
            return Load().TryGetValue(Key(serverAddress), out var token) ? token : null;
        }
    }

    public static void Save(string serverAddress, string token)
    {
        lock (Gate)
        {
            var data = Load();
            data[Key(serverAddress)] = token;
            Write(data);
        }
    }

    public static void Clear(string serverAddress)
    {
        lock (Gate)
        {
            var data = Load();
            if (data.Remove(Key(serverAddress)))
            {
                Write(data);
            }
        }
    }

    public static void ClearAll()
    {
        lock (Gate)
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    File.Delete(FilePath);
                }
            }
            catch
            {
            }
        }
    }
}
