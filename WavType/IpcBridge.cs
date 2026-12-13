using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WavType;

/// <summary>
/// Lightweight Win32 IPC between the background daemon and the <c>--settings</c> WPF process.
/// </summary>
public static class IpcBridge
{
    public const uint WM_USER = 0x0400;
    public const uint WM_RELOAD_SETTINGS = WM_USER + 101;
    public const uint WM_SUSPEND_HOTKEYS = WM_USER + 102;
    public const uint WM_RESUME_HOTKEYS = WM_USER + 103;
    public const uint WM_OPEN_SETTINGS = WM_USER + 104;
    public const uint WM_QUIT_APP = WM_USER + 105;
    public const uint WM_VERIFY_LICENSE = WM_USER + 106;

    public const int HOTKEY_ID_TOGGLE = 1;
    public const int HOTKEY_ID_CANCEL = 2;

    public const string BaseDaemonWindowName = "WavTypeNativeDaemonMsgWindow";
    public const string BaseSingleInstanceMutexName = "Local\\WavTypeNativeSingleInstance";
    public const string SettingsWindowTitle = "WavType Settings";

    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private static string? GetInstanceSuffix()
    {
        var overrideDir = Environment.GetEnvironmentVariable("WAVTYPE_USER_DATA_DIR");
        if (string.IsNullOrWhiteSpace(overrideDir))
        {
            return null;
        }
        var normalized = overrideDir.Trim().Replace('/', '\\').ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $"_{hash[0]:x2}{hash[1]:x2}{hash[2]:x2}{hash[3]:x2}";
    }

    /// <summary>
    /// Window title/name of the daemon's hidden Win32 message window.
    /// Scoped automatically when <c>WAVTYPE_USER_DATA_DIR</c> is overridden for isolated tests.
    /// </summary>
    public static string DaemonWindowName =>
        GetInstanceSuffix() is { } suffix ? $"{BaseDaemonWindowName}{suffix}" : BaseDaemonWindowName;

    /// <summary>
    /// Named single-instance mutex (scoped automatically when <c>WAVTYPE_USER_DATA_DIR</c> is overridden).
    /// </summary>
    public static string SingleInstanceMutexName =>
        GetInstanceSuffix() is { } suffix ? $"{BaseSingleInstanceMutexName}{suffix}" : BaseSingleInstanceMutexName;

    public static string RuntimeStatusPath => Path.Combine(ConfigService.UserDataDir, "runtime-status.json");

    public static IntPtr FindDaemonWindow() => FindWindowW(null, DaemonWindowName);

    public static bool IsDaemonRunning() => FindDaemonWindow() != IntPtr.Zero;

    public static bool PostToDaemon(uint msg, IntPtr wParam = default, IntPtr lParam = default)
    {
        var hwnd = FindDaemonWindow();
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }
        return PostMessageW(hwnd, msg, wParam, lParam);
    }

    public static bool NotifyReloadSettings() => PostToDaemon(WM_RELOAD_SETTINGS);
    public static bool SuspendHotkeys() => PostToDaemon(WM_SUSPEND_HOTKEYS);
    public static bool ResumeHotkeys() => PostToDaemon(WM_RESUME_HOTKEYS);
    public static bool RequestOpenSettings() => PostToDaemon(WM_OPEN_SETTINGS);
    public static bool RequestQuitApp() => PostToDaemon(WM_QUIT_APP);
    public static bool RequestVerifyLicense() => PostToDaemon(WM_VERIFY_LICENSE);

    public static void WriteDaemonStatus(DaemonStatus status)
    {
        status.DaemonPid = Environment.ProcessId;
        status.UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var path = RuntimeStatusPath;
        try
        {
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }
            var json = JsonSerializer.Serialize(status, ConfigService.JsonOptions);
            var tmp = $"{path}.tmp.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}";
            try
            {
                File.WriteAllText(tmp, json, Encoding.UTF8);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                File.WriteAllText(path, json, Encoding.UTF8);
            }
        }
        catch (Exception ex)
        {
            LogService.Log($"[IPC] Failed to write runtime status: {ex.Message}");
        }
    }

    public static DaemonStatus? ReadDaemonStatus()
    {
        try
        {
            var path = RuntimeStatusPath;
            if (!File.Exists(path)) return null;
            var raw = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<DaemonStatus>(raw, ConfigService.JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static void ClearDaemonStatus()
    {
        try
        {
            var path = RuntimeStatusPath;
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }

    public static bool FocusExistingSettingsWindow()
    {
        var hwnd = FindWindowW(null, SettingsWindowTitle);
        if (hwnd == IntPtr.Zero) return false;
        ShowWindow(hwnd, IsIconic(hwnd) ? SW_RESTORE : SW_SHOW);
        SetForegroundWindow(hwnd);
        return true;
    }

    public static void SpawnOrFocusSettings(string? initialPage = null)
    {
        if (FocusExistingSettingsWindow())
        {
            return;
        }

        var procPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(procPath))
        {
            throw new InvalidOperationException("Unable to determine WavType executable path.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = procPath,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // Support launching both from WavType.exe AppHost and from `dotnet exec WavType.dll`.
        if (Path.GetFileName(procPath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            var entryDll = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrWhiteSpace(entryDll))
            {
                throw new InvalidOperationException("Unable to determine entry assembly DLL path.");
            }
            psi.ArgumentList.Add("exec");
            psi.ArgumentList.Add(entryDll);
        }

        psi.ArgumentList.Add("--settings");
        if (!string.IsNullOrWhiteSpace(initialPage))
        {
            psi.ArgumentList.Add("--page");
            psi.ArgumentList.Add(initialPage);
        }

        Process.Start(psi);
    }
}
