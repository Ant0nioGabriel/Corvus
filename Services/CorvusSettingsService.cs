using System;
using System.IO;
using System.Text.Json;

namespace Corvus.Services;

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
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var json = File.ReadAllText(SettingsFilePath);
                var settings = JsonSerializer.Deserialize<CorvusUserSettings>(json);
                if (settings is not null)
                {
                    if (string.IsNullOrWhiteSpace(settings.Username))
                    {
                        settings.Username = "Mestre";
                    }

                    // Migra automaticamente configurações antigas de localhost:5050 para o servidor oficial na nuvem
                    if (string.IsNullOrWhiteSpace(settings.ServerAddress) ||
                        settings.ServerAddress.Equals("localhost:5050", StringComparison.OrdinalIgnoreCase))
                    {
                        settings.ServerAddress = Environment.GetEnvironmentVariable("CORVUS_SERVER_URL")
                                                 ?? CorvusUserSettings.DefaultCloudServer;
                        Save(settings);
                    }

                    return settings;
                }
            }
        }
        catch
        {
            // Ignora falha de leitura e retorna padrão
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

        Save(defaultSettings);
        return defaultSettings;
    }

    public static void Save(CorvusUserSettings settings)
    {
        try
        {
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(SettingsFilePath, json);
        }
        catch
        {
            // Ignora falha de escrita em diretórios somente leitura
        }
    }
}
