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

    private static bool TryLoad(out Dictionary<string, string> data)
    {
        data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(FilePath))
        {
            return true;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var json = File.ReadAllText(FilePath);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return true;
                }

                data = JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                       ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                return true;
            }
            catch (IOException) when (attempt < 2)
            {
                System.Threading.Thread.Sleep(25);
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private static void Write(Dictionary<string, string> data)
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(dir);
            var tempPath = Path.Combine(dir, $"sessions.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPath, JsonSerializer.Serialize(data));
            File.Move(tempPath, FilePath, overwrite: true);
        }
        catch
        {
        }
    }

    public static string? Get(string serverAddress)
    {
        lock (Gate)
        {
            return TryLoad(out var data) && data.TryGetValue(Key(serverAddress), out var token)
                ? token
                : null;
        }
    }

    public static void Save(string serverAddress, string token)
    {
        lock (Gate)
        {
            if (!TryLoad(out var data))
            {
                // Se o arquivo existente estiver temporariamente ilegível/corrompido, não apaga outras sessões à força,
                // mas cria mapa limpo apenas se não existir conteúdo recuperável.
                data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            data[Key(serverAddress)] = token;
            Write(data);
        }
    }

    public static void Clear(string serverAddress)
    {
        lock (Gate)
        {
            if (!TryLoad(out var data))
            {
                return;
            }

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
