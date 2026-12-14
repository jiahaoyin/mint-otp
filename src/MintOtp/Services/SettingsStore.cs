using System;
using System.IO;
using System.Text.Json;

namespace MintOtp.Services;

public static class SettingsStore
{
    private static readonly string SettingsPath = OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "MintOtp", "settings.json")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MintOtp", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath) || new FileInfo(SettingsPath).Length > 16 * 1024)
            {
                AppLog.Write("settings.defaults_loaded");
                return new AppSettings();
            }
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
            AppLog.Write("settings.loaded", settings);
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or System.Security.SecurityException or NotSupportedException)
        {
            AppLog.Write("settings.load_failed", error: ex);
            return new AppSettings();
        }
    }

    public static bool Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            // The DTO intentionally has no account, password, secret, or clipboard fields.
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings,
                new JsonSerializerOptions { WriteIndented = true }));
            AppLog.Write("settings.saved", settings);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or NotSupportedException)
        {
            AppLog.Write("settings.save_failed", error: ex);
            return false;
        }
    }
}
