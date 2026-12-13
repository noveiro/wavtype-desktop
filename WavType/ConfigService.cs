using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WavType;

public static class ConfigService
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    /// <summary>
    /// Returns <c>%APPDATA%\WavType</c>, or the directory configured via <c>WAVTYPE_USER_DATA_DIR</c>.
    /// </summary>
    public static string UserDataDir
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("WAVTYPE_USER_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(env))
            {
                return env.Trim();
            }
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, AppConstants.AppName);
        }
    }

    /// <summary>
    /// Returns the WavType backend base URL (defaults to <c>https://wavtype.com</c>, overridable via <c>WAVTYPE_SITE_URL</c>).
    /// </summary>
    public static string WebsiteUrl
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("WAVTYPE_SITE_URL");
            if (!string.IsNullOrWhiteSpace(env))
            {
                return env.Trim().TrimEnd('/');
            }
            return "https://wavtype.com";
        }
    }

    public static string SettingsPath => Path.Combine(UserDataDir, "settings.json");

    public static string EnsureUserDataDir()
    {
        var dir = UserDataDir;
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static AppSettings Load() => LoadFrom(SettingsPath);

    public static AppSettings LoadFrom(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var raw = File.ReadAllText(path);
                var parsed = JsonSerializer.Deserialize<AppSettings>(raw, JsonOptions);
                if (parsed is not null)
                {
                    parsed.ApplyMigrations();
                    return parsed;
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Log($"[CONFIG] Failed to load {path}: {ex.Message}; using defaults.");
        }

        var defaults = new AppSettings();
        defaults.ApplyMigrations();
        return defaults;
    }

    public static void Save(AppSettings settings) => SaveTo(SettingsPath, settings);

    public static void SaveTo(string path, AppSettings settings)
    {
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var json = JsonSerializer.Serialize(settings, JsonOptions);
        var tmpPath = $"{path}.tmp.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}";

        try
        {
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
            }
            catch
            {
                // Ignore temp cleanup failures.
            }
            File.WriteAllText(path, json);
        }
    }

    public static AppSettings ResetToDefaults()
    {
        var path = SettingsPath;
        if (File.Exists(path))
        {
            File.Delete(path);
        }
        var defaults = new AppSettings();
        SaveTo(path, defaults);
        return defaults;
    }
}
