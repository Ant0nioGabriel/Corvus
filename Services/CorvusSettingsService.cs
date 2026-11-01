using System;
using System.IO;
using System.Text.Json;

namespace Corvus.Services;

public sealed class CorvusUserSettings
{
    public string Username { get; set; } = "Mestre";
    public string ServerAddress { get; set; } = "localhost:5050";
    public bool IsNoiseSuppressionEnabled { get; set; } = true;
    public double AudioGain { get; set; } = 2.0;
}

public static class CorvusSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string SettingsFilePath =>
        Path.Combine(AppContext.BaseDirectory, "corvus.settings.json");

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
                    if (string.IsNullOrWhiteSpace(settings.ServerAddress))
                    {
                        settings.ServerAddress = Environment.GetEnvironmentVariable("CORVUS_SERVER_URL") ?? "localhost:5050";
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
            ServerAddress = Environment.GetEnvironmentVariable("CORVUS_SERVER_URL") ?? "localhost:5050",
            IsNoiseSuppressionEnabled = true,
            AudioGain = 2.0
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

