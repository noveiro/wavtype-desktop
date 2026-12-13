using System;
using System.IO;
using System.Text;

namespace WavType;

public static class LogService
{
    private static readonly object SyncLock = new();

    public static string LogPath => Path.Combine(ConfigService.UserDataDir, "app.log");
    public static string CrashLogPath => Path.Combine(ConfigService.UserDataDir, "crash.log");

    public static void Log(string message)
    {
        var ts = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        AppendLine(LogPath, $"[{ts}] {message}");
    }

    public static void LogCrash(string label, Exception ex)
    {
        LogCrash(label, ex.ToString());
    }

    public static void LogCrash(string label, string detail)
    {
        var ts = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        AppendLine(CrashLogPath, $"[{ts}] {label}: {detail}");
    }

    public static string FormatDateForFilename(DateTime dt) => dt.ToString("yyyyMMdd_HHmmss");

    public static string? SaveLocalAudioLog(AppSettings settings, byte[]? wavBytes, DateTime startedAt)
    {
        if (!settings.SaveLogsLocally ||
            !settings.SaveAudioLog ||
            string.IsNullOrWhiteSpace(settings.LocalLogsPath) ||
            wavBytes is null ||
            wavBytes.Length == 0)
        {
            return null;
        }

        var dir = settings.LocalLogsPath.Trim();
        if (!Directory.Exists(dir))
        {
            Log($"Local logs directory does not exist: {dir}");
            return null;
        }

        try
        {
            var filename = $"wavtype_audio_{FormatDateForFilename(startedAt)}.wav";
            var fullPath = Path.Combine(dir, filename);
            File.WriteAllBytes(fullPath, wavBytes);
            Log($"Saved local audio log: {fullPath}");
            return fullPath;
        }
        catch (Exception ex)
        {
            Log($"Failed to save local audio log: {ex.Message}");
            return null;
        }
    }

    public static string? SaveLocalTextLog(AppSettings settings, string? text)
    {
        if (!settings.SaveLogsLocally ||
            !settings.SaveTextLog ||
            string.IsNullOrWhiteSpace(settings.LocalLogsPath) ||
            string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var dir = settings.LocalLogsPath.Trim();
        if (!Directory.Exists(dir))
        {
            Log($"Local logs directory does not exist: {dir}");
            return null;
        }

        try
        {
            var now = DateTime.Now;
            var filename = $"wavtype_text_{FormatDateForFilename(now)}.txt";
            var fullPath = Path.Combine(dir, filename);
            var content = $"Transcription Completed: {now:yyyy-MM-dd HH:mm:ss}\n\n{text.Trim()}\n";
            File.WriteAllText(fullPath, content, Encoding.UTF8);
            Log($"Saved local text log: {fullPath}");
            return fullPath;
        }
        catch (Exception ex)
        {
            Log($"Failed to save local text log: {ex.Message}");
            return null;
        }
    }

    private static void AppendLine(string path, string line)
    {
        lock (SyncLock)
        {
            try
            {
                var parent = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // Logging must never crash the application.
            }
        }
    }
}
