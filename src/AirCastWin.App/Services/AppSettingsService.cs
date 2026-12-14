using System.Text.Json;
using AirCastWin.Core.Models;

namespace AirCastWin.App.Services;

public sealed class UserSettings
{
    public string FriendlyName { get; set; } = Environment.MachineName;
    public bool EnableMiracast { get; set; } = true;
    public bool EnableGoogleCast { get; set; } = true;
    public ReceptionMode ReceptionMode { get; set; } = ReceptionMode.VideoAudioAndInputControl;
    public string SelectedAudioDeviceId { get; set; } = string.Empty;
    public bool BlockNewConnectionsWhenBusy { get; set; } = false;
    public bool RequireApprovalForNewDevices { get; set; } = false;
    public List<string> TrustedDeviceIds { get; set; } = new();
}

public static class AppSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinCast",
        "settings.json");

    public static UserSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<UserSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.FriendlyName))
                        loaded.FriendlyName = Environment.MachineName;
                    return loaded;
                }
            }
        }
        catch
        {
            // Usar valores predeterminados si el archivo está corrupto
        }

        return new UserSettings();
    }

    public static void Save(UserSettings settings)
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Ignorar errores de disco
        }
    }
}
