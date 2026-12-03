using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Corvus.Services;

public sealed class CorvusServerDiscoveryConfig
{
    public string? Primary { get; set; }
    public List<string>? Fallbacks { get; set; }
}

public sealed class CorvusUserSettings
{
    public const string DefaultCloudServer = "corvus-v51b.onrender.com";

    public string Username { get; set; } = "Mestre";
    public string Email { get; set; } = "";
    public bool IsAuthenticated { get; set; }
    public string CustomStatus { get; set; } = "Disponível nas Sombras";
    public string? AvatarBase64 { get; set; }
    public string ServerAddress { get; set; } = DefaultCloudServer;
    public bool IsNoiseSuppressionEnabled { get; set; } = true;
    public double AudioGain { get; set; } = 1.0;
    public bool ShowChatAttachmentButton { get; set; } = true;
    public bool ShowVoiceNoteButton { get; set; }
    public bool ShowChatSendButton { get; set; }
    public bool ShowChatEmojiButton { get; set; } = true;
    public bool IsChatComposerCompact { get; set; } = true;
    public string ThemeMode { get; set; } = "Padrao";
    public bool HasJoinedServer { get; set; }
    public string JoinedServerName { get; set; } = "";
}

public static class CorvusSettingsService
{
    private static readonly object SettingsLock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly string LegacySettingsFilePath =
        Path.Combine(AppContext.BaseDirectory, "corvus.settings.json");

    public static string SettingsFilePath { get; } = ResolveSettingsFilePath();

    private static string ResolveSettingsFilePath()
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Corvus");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "corvus.settings.json");

            if (!File.Exists(path) && File.Exists(LegacySettingsFilePath))
            {
                File.Copy(LegacySettingsFilePath, path);
            }

            return path;
        }
        catch
        {
            return LegacySettingsFilePath;
        }
    }

    public static CorvusUserSettings Load()
    {
        lock (SettingsLock)
        {
            if (File.Exists(SettingsFilePath))
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        var json = File.ReadAllText(SettingsFilePath);
                        var settings = JsonSerializer.Deserialize<CorvusUserSettings>(json);
                        if (settings is not null)
                        {
                            if (string.IsNullOrWhiteSpace(settings.Username))
                            {
                                settings.Username = "Mestre";
                            }

                            if (string.IsNullOrWhiteSpace(settings.ServerAddress))
                            {
                                settings.ServerAddress = Environment.GetEnvironmentVariable("CORVUS_SERVER_URL")
                                                         ?? CorvusUserSettings.DefaultCloudServer;
                                SaveInternal(settings);
                            }

                            return settings;
                        }
                        break;
                    }
                    catch (IOException) when (attempt < 2)
                    {
                        Thread.Sleep(25);
                    }
                    catch
                    {
                        // Não sobrescreve o arquivo existente caso esteja corrompido ou bloqueado momentaneamente
                        return new CorvusUserSettings
                        {
                            Username = "Mestre",
                            CustomStatus = "Disponível nas Sombras",
                            ServerAddress = Environment.GetEnvironmentVariable("CORVUS_SERVER_URL")
                                            ?? CorvusUserSettings.DefaultCloudServer,
                            IsNoiseSuppressionEnabled = true,
                            AudioGain = 1.0
                        };
                    }
                }
            }

            var defaultSettings = new CorvusUserSettings
            {
                Username = "Mestre",
                CustomStatus = "Disponível nas Sombras",
                ServerAddress = Environment.GetEnvironmentVariable("CORVUS_SERVER_URL")
                                ?? CorvusUserSettings.DefaultCloudServer,
                IsNoiseSuppressionEnabled = true,
                AudioGain = 1.0
            };

            SaveInternal(defaultSettings);
            return defaultSettings;
        }
    }

    private static readonly HttpClient DiscoveryHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(3.5)
    };

    private const string GitHubServersManifestUrl =
        "https://raw.githubusercontent.com/Ant0nioGabriel/Corvus/main/servers.json";

    public static string StripSchemeAndSlash(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        var value = raw.Trim();
        foreach (var prefix in new[] { "wss://", "ws://", "https://", "http://" })
        {
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                value = value[prefix.Length..];
                break;
            }
        }

        return value.TrimEnd('/');
    }

    public static bool IsEphemeralOrManagedAddress(string? address)
    {
        var host = StripSchemeAndSlash(address);
        if (string.IsNullOrWhiteSpace(host))
        {
            return true;
        }

        return host.Equals(CorvusUserSettings.DefaultCloudServer, StringComparison.OrdinalIgnoreCase) ||
               host.Equals("localhost:5050", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".trycloudflare.com", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsLocalOrLanAddress(string hostWithoutPort)
    {
        if (hostWithoutPort.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(hostWithoutPort, out var ip))
        {
            if (IPAddress.IsLoopback(ip))
            {
                return true;
            }

            var bytes = ip.GetAddressBytes();
            if (bytes.Length == 4)
            {
                return bytes[0] == 10 ||
                       (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                       (bytes[0] == 192 && bytes[1] == 168) ||
                       (bytes[0] == 169 && bytes[1] == 254);
            }
        }

        return false;
    }

    public static async Task<IReadOnlyList<string>> GetCandidateServersAsync(string? configuredAddress)
    {
        var candidates = new List<string>();
        var seenHostKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            var normalized = raw.Trim().TrimEnd('/');
            var hostKey = StripSchemeAndSlash(normalized);
            if (!string.IsNullOrWhiteSpace(hostKey) && seenHostKeys.Add(hostKey))
            {
                // Preserva o esquema explícito (http://, https://, ws://, wss://) quando informado pelo usuário
                candidates.Add(normalized);
            }
        }

        CorvusServerDiscoveryConfig? manifest = null;
        try
        {
            var url = $"{GitHubServersManifestUrl}?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3.5));
            var json = await DiscoveryHttpClient.GetStringAsync(url, cts.Token).ConfigureAwait(false);
            manifest = JsonSerializer.Deserialize<CorvusServerDiscoveryConfig>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch
        {
            // Se o GitHub estiver inacessível no momento, segue com os endereços locais
        }

        var trimmedConfigured = configuredAddress?.Trim().TrimEnd('/') ?? "";
        var configuredHost = StripSchemeAndSlash(trimmedConfigured);

        var matchesManifestFallback = manifest is not null &&
            ((!string.IsNullOrWhiteSpace(manifest.Primary) &&
              StripSchemeAndSlash(manifest.Primary).Equals(configuredHost, StringComparison.OrdinalIgnoreCase)) ||
             (manifest.Fallbacks is not null && manifest.Fallbacks.Exists(
                 fb => StripSchemeAndSlash(fb).Equals(configuredHost, StringComparison.OrdinalIgnoreCase))));

        var isCustomPrivateServer = !string.IsNullOrWhiteSpace(configuredHost) &&
                                    !IsEphemeralOrManagedAddress(configuredHost) &&
                                    !matchesManifestFallback;

        // Servidor privado digitado manualmente pelo usuário vem primeiro (não sobrescreve se for servidor gerenciado/túnel)
        if (isCustomPrivateServer)
        {
            AddCandidate(trimmedConfigured);
        }

        if (manifest is not null)
        {
            AddCandidate(manifest.Primary);
            if (manifest.Fallbacks is not null)
            {
                foreach (var fb in manifest.Fallbacks)
                {
                    AddCandidate(fb);
                }
            }
        }

        AddCandidate(trimmedConfigured);
        AddCandidate(Environment.GetEnvironmentVariable("CORVUS_SERVER_URL"));
        AddCandidate(CorvusUserSettings.DefaultCloudServer);
        AddCandidate("localhost:5050");

        return candidates;
    }

    public static void Save(CorvusUserSettings settings)
    {
        lock (SettingsLock)
        {
            SaveInternal(settings);
        }
    }

    private static void SaveInternal(CorvusUserSettings settings)
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsFilePath)!;
            Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            var tempPath = Path.Combine(dir, $"corvus.settings.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, SettingsFilePath, overwrite: true);
        }
        catch
        {
            // Ignora falha de escrita em diretórios somente leitura
        }
    }
}
