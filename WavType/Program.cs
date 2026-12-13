using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WavType;

internal static class Program
{
    [STAThread]
    internal static int Main(string[] args)
    {
        InstallGlobalCrashHandlers();

        var parsed = ParseCliArgs(args);

        switch (parsed.Mode)
        {
            case CliMode.Settings:
                return RunSettingsMode(parsed.Page, parsed.OutputPath);

            case CliMode.RenderPill:
                if (string.IsNullOrWhiteSpace(parsed.OutputPath))
                {
                    LogService.Log("[CLI] --render-pill requires <state> <output.png>.");
                    return 2;
                }
                FloatingPill.RenderStateToPng(ParsePillState(parsed.PillStateArg), parsed.OutputPath);
                return 0;

            case CliMode.DemoPill:
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                return FloatingPill.RunDemoMode(ParsePillState(parsed.PillStateArg));

            case CliMode.QuitDaemon:
                return IpcBridge.RequestQuitApp() ? 0 : 1;

            case CliMode.Daemon:
            default:
                return RunDaemon(hidden: parsed.Hidden);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSettingsMode(string? page, string? outputPath)
    {
        return SettingsWindow.RunSettingsApp(page, outputPath);
    }

    internal enum CliMode
    {
        Daemon,
        Settings,
        RenderPill,
        DemoPill,
        QuitDaemon
    }

    internal sealed record CliOptions(
        CliMode Mode,
        bool Hidden = false,
        string? Page = null,
        string? OutputPath = null,
        string? PillStateArg = null);

    internal static CliOptions ParseCliArgs(string[] args)
    {
        if (args.Length == 0)
        {
            return new CliOptions(CliMode.Daemon, Hidden: false);
        }

        bool hidden = false;
        bool settings = false;
        string? page = null;
        string? screenshotPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            if (arg.Equals("--hidden", StringComparison.OrdinalIgnoreCase))
            {
                hidden = true;
            }
            else if (arg.Equals("--settings", StringComparison.OrdinalIgnoreCase))
            {
                settings = true;
            }
            else if (arg.Equals("--page", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                page = args[++i];
            }
            else if (arg.Equals("--screenshot", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                screenshotPath = args[++i];
            }
            else if (arg.Equals("--screenshot-settings", StringComparison.OrdinalIgnoreCase))
            {
                // Supports both `--screenshot-settings <page> <png>` and `--screenshot-settings <png>`.
                if (i + 2 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) && !args[i + 2].StartsWith("--", StringComparison.Ordinal))
                {
                    var p = args[++i];
                    var outPng = args[++i];
                    return new CliOptions(CliMode.Settings, Page: p, OutputPath: outPng);
                }
                if (i + 1 < args.Length)
                {
                    var outPng = args[++i];
                    return new CliOptions(CliMode.Settings, Page: "general", OutputPath: outPng);
                }
                return new CliOptions(CliMode.Settings, Page: "general");
            }
            else if (arg.Equals("--demo-pill", StringComparison.OrdinalIgnoreCase))
            {
                var stateArg = i + 1 < args.Length ? args[++i] : "listening";
                return new CliOptions(CliMode.DemoPill, PillStateArg: stateArg);
            }
            else if (arg.Equals("--render-pill", StringComparison.OrdinalIgnoreCase))
            {
                var stateArg = i + 1 < args.Length ? args[++i] : "listening";
                var outPng = i + 1 < args.Length ? args[++i] : null;
                return new CliOptions(CliMode.RenderPill, PillStateArg: stateArg, OutputPath: outPng);
            }
            else if (arg.Equals("--quit", StringComparison.OrdinalIgnoreCase))
            {
                return new CliOptions(CliMode.QuitDaemon);
            }
        }

        if (settings)
        {
            return new CliOptions(CliMode.Settings, Page: page, OutputPath: screenshotPath);
        }

        return new CliOptions(CliMode.Daemon, Hidden: hidden);
    }

    internal static PillVisualState ParsePillState(string? raw)
    {
        var value = (raw ?? "listening").Trim().ToLowerInvariant();
        if (value.StartsWith("failed:", StringComparison.Ordinal))
        {
            var reason = value["failed:".Length..].Trim();
            var code = reason switch
            {
                "no_key" or "nokey" => FailureCode.NoKey,
                "invalid_key" or "invalidkey" => FailureCode.InvalidKey,
                "device_limit" or "device_limit_exceeded" => FailureCode.DeviceLimitExceeded,
                "usage_limit" => FailureCode.UsageLimit,
                "provider_auth" => FailureCode.ProviderAuth,
                "rate_limit" => FailureCode.RateLimit,
                "offline" => FailureCode.Offline,
                "timeout" => FailureCode.Timeout,
                "server_error" => FailureCode.ServerError,
                "mic_error" => FailureCode.MicError,
                "no_speech" => FailureCode.NoSpeech,
                _ => FailureCode.Unknown
            };
            return PillVisualState.FromFailure(Failures.FromCode(code));
        }

        return value switch
        {
            "listening" or "recording" => PillVisualState.Listening,
            "editing" => PillVisualState.Editing,
            "transcribing" or "processing" => PillVisualState.Transcribing,
            "processing-edit" or "processingedit" => PillVisualState.ProcessingEdit,
            "failed" or "error" => PillVisualState.FromFailure(Failures.FromCode(FailureCode.Offline)),
            _ => PillVisualState.Listening
        };
    }

    private static int RunDaemon(bool hidden)
    {
        using var singleInstance = PlatformWin32.TryAcquireSingleInstanceMutex(IpcBridge.SingleInstanceMutexName);
        if (singleInstance is null)
        {
            if (!hidden)
            {
                if (!IpcBridge.RequestOpenSettings())
                {
                    try
                    {
                        IpcBridge.SpawnOrFocusSettings();
                    }
                    catch (Exception ex)
                    {
                        LogService.Log($"[STARTUP] Secondary launch failed to open settings: {ex.Message}");
                    }
                }
            }
            return 0;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => LogService.LogCrash("UI_THREAD_EXCEPTION", e.Exception);

        using var daemon = new DaemonContext(hidden);
        Application.Run(daemon);
        return 0;
    }

    private static void InstallGlobalCrashHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                LogService.LogCrash("UNHANDLED_EXCEPTION", ex);
            }
            else
            {
                LogService.LogCrash("UNHANDLED_EXCEPTION", e.ExceptionObject?.ToString() ?? "Unknown error");
            }
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogService.LogCrash("UNOBSERVED_TASK_EXCEPTION", e.Exception);
            e.SetObserved();
        };
    }
}

/// <summary>
/// Pure Win32/WinForms background daemon controller (zero WPF/WebView loaded in daemon process).
/// Owns single-instance message loop, global hotkeys, Shift-to-edit hook, WinMM capture,
/// HTTP STT/LLM pipeline, clipboard/auto-paste, system tray, and native layered floating pill.
/// </summary>
internal sealed class DaemonContext : ApplicationContext
{
    private const int DebounceMs = 350;
    private const int PasteSettleDelayMs = 80;
    private const int MouseIgnoreRestoreDelayMs = 250;

    private readonly SynchronizationContext _uiContext;
    private readonly DaemonMessageWindow _msgWindow;
    private readonly AudioEngine _audioEngine;
    private readonly ApiClient _apiClient;
    private readonly FloatingPill _pill;
    private readonly TrayManager _tray;
    private readonly bool _isIsolatedTestInstance;

    private AppSettings _settings;
    private AppState _state = AppState.Idle;
    private FailureCode? _licenseProblem;
    private FailureInfo? _lastFailure;
    private bool _hotkeysSuspended;
    private bool _isEditingMode;
    private bool _shouldAutoPaste;
    private bool _isManualAbort;
    private bool _disposed;

    private long _lastToggleTick;
    private long _lastCancelTick;
    private (int X, int Y)? _startCursorPoint;
    private DateTime _recordingStartTimestamp;
    private string _recordingStartAppName = string.Empty;

    private byte[]? _lastWavBuffer;
    private List<byte[]> _editingAudioBuffers = new();
    private List<byte[]> _lastEditBuffers = new();
    private IDisposable? _editKeyHook;
    private CancellationTokenSource? _activeTranscriptionCts;

    public DaemonContext(bool hidden)
    {
        _isIsolatedTestInstance = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAVTYPE_USER_DATA_DIR"));
        ConfigService.EnsureUserDataDir();
        LogService.Log($"[STARTUP] Native WavType {AppConstants.AppVersion} daemon initializing (hidden={hidden})...");

        // Install WinForms SynchronizationContext BEFORE creating TrayManager/FloatingPill
        // so all UI callbacks & async continuations marshal cleanly onto the daemon STA thread.
        var wfContext = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(wfContext);
        _uiContext = wfContext;

        _settings = ConfigService.Load();

        _msgWindow = new DaemonMessageWindow(this);
        _audioEngine = new AudioEngine();
        _audioEngine.ErrorOccurred += OnAudioEngineError;

        _apiClient = new ApiClient();

        _pill = new FloatingPill();
        _pill.EventReceived += OnPillEvent;

        _tray = new TrayManager(_settings.Enabled);
        _tray.EventReceived += OnTrayEvent;

        SyncStartupRegistration();
        RegisterHotkeys();

        if (!string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            _ = VerifyLicenseAsync();
        }

        if (!hidden)
        {
            OpenSettingsWindow();
        }

        LogService.Log("[STARTUP] Native daemon initialization complete.");
    }

    internal void HandleHotkey(int hotkeyId)
    {
        if (hotkeyId == IpcBridge.HOTKEY_ID_TOGGLE)
        {
            ToggleRecording();
        }
        else if (hotkeyId == IpcBridge.HOTKEY_ID_CANCEL)
        {
            CancelRecording();
        }
    }

    internal void HandleIpcMessage(uint msg)
    {
        switch (msg)
        {
            case IpcBridge.WM_RELOAD_SETTINGS:
                ReloadSettings();
                break;

            case IpcBridge.WM_SUSPEND_HOTKEYS:
                SuspendHotkeys();
                break;

            case IpcBridge.WM_RESUME_HOTKEYS:
                ResumeHotkeys();
                break;

            case IpcBridge.WM_OPEN_SETTINGS:
                OpenSettingsWindow();
                break;

            case IpcBridge.WM_VERIFY_LICENSE:
                _settings = ConfigService.Load();
                _ = VerifyLicenseAsync();
                break;

            case IpcBridge.WM_QUIT_APP:
                QuitApplication();
                break;
        }
    }

    private void ReloadSettings()
    {
        var previousApiKey = _settings.ApiKey;
        _settings = ConfigService.Load();
        _tray.SetShortcutsEnabled(_settings.Enabled);
        SyncStartupRegistration();

        if (!_hotkeysSuspended)
        {
            RegisterHotkeys();
        }
        else
        {
            PublishStatus(_state, "Settings reloaded (shortcuts suspended).");
        }

        if (!string.Equals(previousApiKey, _settings.ApiKey, StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(_settings.ApiKey))
            {
                _settings.IsPro = false;
                SetLicenseProblem(null);
            }
            else
            {
                _ = VerifyLicenseAsync();
            }
        }
    }

    private void SuspendHotkeys()
    {
        _hotkeysSuspended = true;
        UnregisterAllHotkeys();
        PublishStatus(_state, "Global shortcut temporarily suspended.");
        LogService.Log("[HOTKEY] Global shortcuts suspended for key capture.");
    }

    private void ResumeHotkeys()
    {
        _hotkeysSuspended = false;
        _settings = ConfigService.Load();
        RegisterHotkeys();
        LogService.Log("[HOTKEY] Global shortcuts resumed.");
    }

    private void UnregisterAllHotkeys()
    {
        PlatformWin32.UnregisterHotKey(_msgWindow.Handle, IpcBridge.HOTKEY_ID_TOGGLE);
        PlatformWin32.UnregisterHotKey(_msgWindow.Handle, IpcBridge.HOTKEY_ID_CANCEL);
    }

    private void RegisterHotkeys()
    {
        UnregisterAllHotkeys();

        if (!_settings.Enabled)
        {
            PublishStatus(_state, "Global hotkeys are currently disabled.");
            return;
        }

        bool settingsMutated = false;

        bool toggleRegistered = false;
        if (!string.IsNullOrWhiteSpace(_settings.Hotkey))
        {
            toggleRegistered = PlatformWin32.RegisterHotKeyWithFallback(
                _msgWindow.Handle,
                IpcBridge.HOTKEY_ID_TOGGLE,
                _settings.Hotkey,
                AppConstants.DefaultHotkey,
                out var activeToggle);

            if (toggleRegistered && !string.Equals(activeToggle, _settings.Hotkey, StringComparison.OrdinalIgnoreCase))
            {
                LogService.Log($"[HOTKEY] Reverted toggle shortcut from '{_settings.Hotkey}' to '{activeToggle}'.");
                _settings.Hotkey = activeToggle;
                settingsMutated = true;
            }
        }

        bool cancelRegistered = false;
        if (!string.IsNullOrWhiteSpace(_settings.CancelHotkey))
        {
            cancelRegistered = PlatformWin32.RegisterHotKeyWithFallback(
                _msgWindow.Handle,
                IpcBridge.HOTKEY_ID_CANCEL,
                _settings.CancelHotkey,
                AppConstants.DefaultCancelHotkey,
                out var activeCancel);

            if (cancelRegistered && !string.Equals(activeCancel, _settings.CancelHotkey, StringComparison.OrdinalIgnoreCase))
            {
                LogService.Log($"[HOTKEY] Reverted cancel shortcut from '{_settings.CancelHotkey}' to '{activeCancel}'.");
                _settings.CancelHotkey = activeCancel;
                settingsMutated = true;
            }
        }

        if (settingsMutated)
        {
            try
            {
                ConfigService.Save(_settings);
            }
            catch (Exception ex)
            {
                LogService.Log($"[HOTKEY] Failed to persist fallback hotkeys: {ex.Message}");
            }
        }

        string statusMsg = (toggleRegistered, cancelRegistered) switch
        {
            (true, true) => $"Shortcuts active: Toggle \"{_settings.Hotkey}\" | Cancel \"{_settings.CancelHotkey}\"",
            (true, false) => $"Toggle shortcut \"{_settings.Hotkey}\" active (Cancel failed)",
            (false, true) => $"Cancel shortcut \"{_settings.CancelHotkey}\" active (Toggle failed)",
            (false, false) => "Error: Failed to register shortcuts."
        };

        PublishStatus(_state, statusMsg);
    }

    private void SyncStartupRegistration()
    {
        if (_isIsolatedTestInstance)
        {
            return;
        }
        PlatformWin32.SetOpenAtLogin(_settings.OpenAtLogin);
    }

    private FailureCode? GetPreflightProblem()
    {
        if (_settings.IsByok) return null;
        if (string.IsNullOrWhiteSpace(_settings.ApiKey)) return FailureCode.NoKey;
        return _licenseProblem;
    }

    private void ToggleRecording()
    {
        long now = Environment.TickCount64;
        if (now - _lastToggleTick < DebounceMs) return;
        _lastToggleTick = now;

        switch (_state)
        {
            case AppState.Idle:
                StartRecording();
                break;
            case AppState.Recording:
                StopRecording();
                break;
            case AppState.Processing:
                LogService.Log("[STATE] Toggle ignored while transcribing.");
                break;
            case AppState.Failed:
                RetryTranscription();
                break;
        }
    }

    private void StartRecording()
    {
        if (_state != AppState.Idle) return;

        var problem = GetPreflightProblem();
        if (problem is { } preflightCode)
        {
            _lastWavBuffer = null;
            _lastEditBuffers.Clear();
            if (preflightCode == FailureCode.NoKey)
            {
                ReportFailure(FailureCode.NoKey);
                return;
            }

            // Cached license problem might be stale (e.g. device freed on account page); re-check once.
            _state = AppState.Checking;
            PublishStatus(AppState.Checking, "Checking license status...");
            _ = RecheckPreflightAndStartAsync();
            return;
        }

        _lastFailure = null;
        _isEditingMode = false;
        _editingAudioBuffers.Clear();
        _state = AppState.Recording;
        _recordingStartTimestamp = DateTime.Now;
        _recordingStartAppName = string.Empty;

        try
        {
            _audioEngine.Start(_settings.SelectedDeviceId);
        }
        catch (TranscriptionException tex)
        {
            _state = AppState.Idle;
            _lastWavBuffer = null;
            ReportFailure(tex.Code, tex.Detail);
            return;
        }
        catch (Exception ex)
        {
            _state = AppState.Idle;
            _lastWavBuffer = null;
            ReportFailure(FailureCode.MicError, ex.Message);
            return;
        }

        AudioEngine.PlayFeedback(FeedbackSound.Start, _settings.Volume);
        _startCursorPoint = PlatformWin32.GetCursorPos();
        _pill.Show(PillVisualState.Listening);
        _tray.SetRecordingState(true);
        StartEditKeyHook();

        if (_settings.RefineWithLLM)
        {
            _recordingStartAppName = PlatformWin32.GetActiveWindowProcessAndTitle();
        }

        PublishStatus(AppState.Recording, "Recording started...");
    }

    private async Task RecheckPreflightAndStartAsync()
    {
        await VerifyLicenseAsync();
        if (_state != AppState.Checking) return;

        _state = AppState.Idle;
        var stillBad = GetPreflightProblem();
        if (stillBad is { } code)
        {
            ReportFailure(code);
        }
        else
        {
            StartRecording();
        }
    }

    private void StopRecording()
    {
        if (_state != AppState.Recording) return;
        _state = AppState.Processing;

        // If user stopped recording while still holding the edit key, finalize the edit segment first.
        if (_isEditingMode)
        {
            _isEditingMode = false;
            var seg = _audioEngine.StopEditSegment();
            if (seg is { Length: > 44 })
            {
                _editingAudioBuffers.Add(seg);
            }
        }

        StopEditKeyHook();

        var endCursorPoint = PlatformWin32.GetCursorPos();
        var isSettingsFocused = PlatformWin32.IsWindowWithTitleFocused(IpcBridge.SettingsWindowTitle);
        _shouldAutoPaste = PlatformWin32.ShouldAutoPaste(
            _settings.AutoPaste,
            _startCursorPoint,
            endCursorPoint,
            isSettingsFocused);

        _tray.SetRecordingState(false);
        _pill.SetState(PillVisualState.Transcribing);
        AudioEngine.PlayFeedback(FeedbackSound.Stop, _settings.Volume);

        byte[] wavBytes;
        try
        {
            wavBytes = _audioEngine.Stop();
        }
        catch (TranscriptionException tex)
        {
            _lastWavBuffer = null;
            ReportFailure(tex.Code, tex.Detail);
            return;
        }
        catch (Exception ex)
        {
            _lastWavBuffer = null;
            ReportFailure(FailureCode.MicError, ex.Message);
            return;
        }

        var editSegments = new List<byte[]>(_editingAudioBuffers);
        _editingAudioBuffers.Clear();

        PublishStatus(AppState.Processing, "Recording stopped. Transcribing...");
        _ = HandleTranscriptionAsync(wavBytes, editSegments);
    }

    private void CancelRecording()
    {
        long now = Environment.TickCount64;
        if (now - _lastCancelTick < DebounceMs) return;
        _lastCancelTick = now;

        if (_state is AppState.Recording or AppState.Checking)
        {
            // Transition to Idle BEFORE cancelling audio so no stale error can trigger MIC_ERROR.
            _state = AppState.Idle;
            _isEditingMode = false;
            _editingAudioBuffers.Clear();
            _lastEditBuffers.Clear();
            _lastWavBuffer = null;
            _lastFailure = null;

            StopEditKeyHook();
            _audioEngine.Cancel();
            _tray.SetRecordingState(false);
            _pill.Hide();
            AudioEngine.PlayFeedback(FeedbackSound.Cancel, _settings.Volume);
            PublishStatus(AppState.Idle, "Recording discarded.");
        }
        else if (_state == AppState.Processing)
        {
            CancelActiveTranscription();
            _state = AppState.Idle;
            _editingAudioBuffers.Clear();
            _lastEditBuffers.Clear();
            _lastWavBuffer = null;
            _lastFailure = null;

            _tray.SetRecordingState(false);
            _pill.Hide();
            AudioEngine.PlayFeedback(FeedbackSound.Cancel, _settings.Volume);
            PublishStatus(AppState.Idle, "Transcription cancelled.");
        }
        else if (_state == AppState.Failed)
        {
            _state = AppState.Idle;
            _editingAudioBuffers.Clear();
            _lastEditBuffers.Clear();
            _lastWavBuffer = null;
            _lastFailure = null;

            _pill.Hide();
            AudioEngine.PlayFeedback(FeedbackSound.Cancel, _settings.Volume);
            PublishStatus(AppState.Idle, "Retry discarded.");
        }
    }

    private void RetryTranscription()
    {
        if (_lastWavBuffer is null || _lastWavBuffer.Length <= 44)
        {
            _state = AppState.Idle;
            _pill.Hide();
            StartRecording();
            return;
        }

        _lastFailure = null;
        _state = AppState.Processing;
        _pill.SetState(PillVisualState.Transcribing);
        PublishStatus(AppState.Processing, "Retrying transcription...");
        _ = HandleTranscriptionAsync(_lastWavBuffer, new List<byte[]>(_lastEditBuffers));
    }

    private void CancelActiveTranscription()
    {
        var cts = _activeTranscriptionCts;
        if (cts is not null)
        {
            _isManualAbort = true;
            _activeTranscriptionCts = null;
            try { cts.Cancel(); } catch { }
            cts.Dispose();
            LogService.Log("[TRANSCRIPTION] Active transcription request manually aborted by user.");
        }
    }

    private async Task HandleTranscriptionAsync(byte[] wavBytes, List<byte[]> editBuffers)
    {
        _lastWavBuffer = wavBytes;
        _lastEditBuffers = new List<byte[]>(editBuffers);

        LogService.SaveLocalAudioLog(_settings, wavBytes, _recordingStartTimestamp);

        CancelActiveTranscription();
        var cts = new CancellationTokenSource();
        _activeTranscriptionCts = cts;
        _isManualAbort = false;

        var settingsSnapshot = _settings.Clone();
        var useDirectKey = settingsSnapshot.IsByok;

        if (useDirectKey && !string.IsNullOrWhiteSpace(settingsSnapshot.ApiKey))
        {
            _ = VerifyLicenseAsync();
        }

        try
        {
            var text = await _apiClient.TranscribeAsync(
                wavBytes,
                settingsSnapshot,
                onStatus: msg => PostToUi(() =>
                {
                    if (_state == AppState.Processing)
                    {
                        PublishStatus(AppState.Processing, msg);
                    }
                }),
                onLicenseProblem: code => PostToUi(() => SetLicenseProblem(code)),
                onFallbackProVerified: () => PostToUi(() =>
                {
                    if (!_settings.IsPro)
                    {
                        _settings.IsPro = true;
                        try { ConfigService.Save(_settings); } catch { }
                    }
                }),
                ct: cts.Token);

            if (cts.IsCancellationRequested || _state != AppState.Processing) return;

            if (string.IsNullOrWhiteSpace(text))
            {
                throw new TranscriptionException(FailureCode.NoSpeech);
            }

            if (settingsSnapshot.RefineWithLLM)
            {
                try
                {
                    var endApp = PlatformWin32.GetActiveWindowProcessAndTitle();
                    LogService.Log($"Active apps detected: Start: {(_recordingStartAppName.Length > 0 ? _recordingStartAppName : "unknown")}, End: {(endApp.Length > 0 ? endApp : "unknown")}");
                    text = await _apiClient.RefineTranscriptionAsync(
                        text,
                        _recordingStartAppName,
                        endApp,
                        settingsSnapshot,
                        onStatus: msg => PostToUi(() =>
                        {
                            if (_state == AppState.Processing)
                            {
                                PublishStatus(AppState.Processing, msg);
                            }
                        }),
                        ct: cts.Token);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogService.Log($"[LLM] Failed to refine transcription: {ex.Message}");
                }
            }

            if (cts.IsCancellationRequested || _state != AppState.Processing) return;

            if (editBuffers.Count > 0)
            {
                try
                {
                    _pill.SetState(PillVisualState.ProcessingEdit);
                    text = await _apiClient.ApplyEditingCommandsAsync(text, editBuffers, settingsSnapshot, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogService.Log($"[EDITING] Failed to apply editing commands: {ex.Message}");
                }
            }

            if (cts.IsCancellationRequested || _state != AppState.Processing) return;

            var finalText = text.Trim();
            LogService.SaveLocalTextLog(settingsSnapshot, finalText);

            if (useDirectKey && !string.IsNullOrWhiteSpace(settingsSnapshot.ApiKey))
            {
                var durationSecs = ApiClient.ComputeWavDurationSeconds(wavBytes);
                _ = _apiClient.LogDirectTranscriptionAsync(finalText, durationSecs, settingsSnapshot);
            }

            PlatformWin32.SetClipboardText(finalText);
            AudioEngine.PlayFeedback(FeedbackSound.Success, settingsSnapshot.Volume);

            bool pasteSucceeded = false;
            if (_shouldAutoPaste)
            {
                _pill.Hide();
                _pill.SetMouseIgnored(true);
                try
                {
                    pasteSucceeded = await PlatformWin32.TriggerAutoPasteAsync(PasteSettleDelayMs);
                }
                finally
                {
                    _ = Task.Delay(MouseIgnoreRestoreDelayMs).ContinueWith(_ =>
                        PostToUi(() => _pill.SetMouseIgnored(false)));
                }
            }
            else
            {
                _pill.Hide();
            }

            var preview = finalText.Length > 60 ? finalText[..60] + "..." : finalText;
            var notifBody = finalText.Length > 120 ? finalText[..120] + "..." : finalText;
            _tray.ShowNotification(
                pasteSucceeded ? "Speech-to-Text Pasted!" : "Speech-to-Text Copied!",
                notifBody);

            _state = AppState.Idle;
            _lastEditBuffers.Clear();
            PublishStatus(
                AppState.Idle,
                pasteSucceeded
                    ? $"Transcription pasted: \"{preview}\""
                    : $"Transcription copied: \"{preview}\"");
        }
        catch (OperationCanceledException)
        {
            if (_isManualAbort || _state == AppState.Idle)
            {
                return;
            }
            ReportFailure(FailureCode.Timeout);
        }
        catch (TranscriptionException tex)
        {
            if (_isManualAbort || _state == AppState.Idle) return;
            ReportFailure(tex.Code, tex.Detail);
        }
        catch (Exception ex)
        {
            if (_isManualAbort || _state == AppState.Idle) return;
            LogService.Log($"[TRANSCRIPTION] Unexpected error: {ex}");
            ReportFailure(FailureCode.Unknown, ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_activeTranscriptionCts, cts))
            {
                _activeTranscriptionCts = null;
                cts.Dispose();
            }
        }
    }

    private void ReportFailure(FailureCode code, string? detail = null)
    {
        var info = Failures.FromCode(code, detail);
        _lastFailure = info;
        _state = AppState.Failed;
        _isEditingMode = false;
        StopEditKeyHook();
        _tray.SetRecordingState(false);

        LogService.Log($"[FAILURE] {code}: {info.Message}");
        AudioEngine.PlayFeedback(FeedbackSound.Error, _settings.Volume);
        PublishStatus(AppState.Failed, $"Error: {info.Label} - {info.Message}");
        _tray.ShowNotification($"WavType: {info.Label}", info.Message);
        _pill.Show(PillVisualState.FromFailure(info));
    }

    private void RunFailureAction(string? action)
    {
        if (string.Equals(action, FailureActions.Account, StringComparison.OrdinalIgnoreCase))
        {
            PlatformWin32.OpenUrl($"{ConfigService.WebsiteUrl}/account");
        }
        else if (string.Equals(action, FailureActions.Settings, StringComparison.OrdinalIgnoreCase))
        {
            var targetPage = _lastFailure?.Code == FailureCode.MicError ? "audio" : "account";
            CancelRecording();
            OpenSettingsWindow(targetPage);
        }
    }

    private async Task VerifyLicenseAsync()
    {
        var apiKey = _settings.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _settings.IsPro = false;
            SetLicenseProblem(null);
            return;
        }

        var result = await _apiClient.CheckLicenseStatusAsync(apiKey, _settings.IsPro);
        if (_disposed) return;

        if (result.Error is { } errCode)
        {
            SetLicenseProblem(errCode);
            if (_settings.IsPro)
            {
                _settings.IsPro = false;
                try { ConfigService.Save(_settings); } catch { }
            }
            PublishStatus(_state, $"License issue: {Failures.GetLabel(errCode)}");
            return;
        }

        SetLicenseProblem(null);
        bool nowPro = result.IsValid && string.Equals(result.Tier, "pro", StringComparison.OrdinalIgnoreCase);
        if (_settings.IsPro != nowPro)
        {
            _settings.IsPro = nowPro;
            try { ConfigService.Save(_settings); } catch { }
        }
        PublishStatus(_state, _state == AppState.Idle ? "Ready to dictate" : _state.ToString());
    }

    private void SetLicenseProblem(FailureCode? code)
    {
        if (_licenseProblem == code) return;
        _licenseProblem = code;
        PublishStatus(_state, _state == AppState.Idle ? "Ready to dictate" : _state.ToString());
    }

    private void StartEditKeyHook()
    {
        StopEditKeyHook();
        try
        {
            _editKeyHook = PlatformWin32.StartEditKeyHook(_settings.EditHotkey, evt =>
            {
                PostToUi(() => OnEditKeyEvent(evt));
            });
        }
        catch (Exception ex)
        {
            LogService.Log($"[EDITING] Failed to start edit key hook: {ex.Message}");
        }
    }

    private void StopEditKeyHook()
    {
        _isEditingMode = false;
        var hook = _editKeyHook;
        _editKeyHook = null;
        if (hook is not null)
        {
            try { hook.Dispose(); } catch { }
        }
    }

    private void OnEditKeyEvent(EditKeyEvent evt)
    {
        if (_disposed) return;

        if (evt == EditKeyEvent.Pressed)
        {
            if (_state == AppState.Recording && !_isEditingMode)
            {
                _isEditingMode = true;
                LogService.Log("[EDITING] Edit key held — editing mode activated.");
                _pill.SetState(PillVisualState.Editing);
                _audioEngine.StartEditSegment();
            }
        }
        else if (evt == EditKeyEvent.Released)
        {
            if (_isEditingMode)
            {
                _isEditingMode = false;
                LogService.Log("[EDITING] Edit key released — editing mode deactivated.");
                if (_state == AppState.Recording)
                {
                    _pill.SetState(PillVisualState.Listening);
                }
                var seg = _audioEngine.StopEditSegment();
                if (seg is { Length: > 44 })
                {
                    _editingAudioBuffers.Add(seg);
                    LogService.Log($"[EDITING] Captured editing segment ({seg.Length} bytes).");
                }
            }
        }
    }

    private void OnAudioEngineError(string message)
    {
        PostToUi(() =>
        {
            // Ignore stale mic errors if user already cancelled or returned to idle.
            if (_state is not (AppState.Recording or AppState.Processing))
            {
                return;
            }
            _audioEngine.Cancel();
            _lastWavBuffer = null;
            ReportFailure(FailureCode.MicError, message);
        });
    }

    private void OnPillEvent(PillEvent evt)
    {
        PostToUi(() =>
        {
            switch (evt)
            {
                case PillEvent.Cancel:
                    CancelRecording();
                    break;
                case PillEvent.Finish:
                    StopRecording();
                    break;
                case PillEvent.Retry:
                    if (_state == AppState.Failed)
                    {
                        RetryTranscription();
                    }
                    break;
                case PillEvent.FailureAction:
                    if (_state == AppState.Failed && _lastFailure is not null)
                    {
                        RunFailureAction(_lastFailure.Action);
                    }
                    break;
                case PillEvent.OpenSettings:
                    CancelRecording();
                    OpenSettingsWindow();
                    break;
                case PillEvent.Quit:
                    QuitApplication();
                    break;
            }
        });
    }

    private void OnTrayEvent(TrayEvent evt)
    {
        PostToUi(() =>
        {
            switch (evt)
            {
                case TrayEvent.OpenSettings:
                    OpenSettingsWindow();
                    break;
                case TrayEvent.ToggleEnabled:
                    _settings.Enabled = !_settings.Enabled;
                    _tray.SetShortcutsEnabled(_settings.Enabled);
                    try { ConfigService.Save(_settings); } catch { }
                    if (!_hotkeysSuspended)
                    {
                        RegisterHotkeys();
                    }
                    break;
                case TrayEvent.Quit:
                    QuitApplication();
                    break;
            }
        });
    }

    private void OpenSettingsWindow(string? page = null)
    {
        try
        {
            IpcBridge.SpawnOrFocusSettings(page);
        }
        catch (Exception ex)
        {
            LogService.Log($"[SETTINGS] Failed to open Settings window: {ex.Message}");
        }
    }

    private void PublishStatus(AppState state, string message)
    {
        LogService.Log($"[STATUS] {state}: {message}");
        var status = new DaemonStatus
        {
            State = state,
            Message = message,
            LicenseProblem = _licenseProblem is { } code ? Failures.FromCode(code) : null,
            IsPro = _settings.IsPro
        };
        IpcBridge.WriteDaemonStatus(status);
    }

    private void PostToUi(Action action)
    {
        if (_disposed) return;
        if (SynchronizationContext.Current == _uiContext)
        {
            action();
        }
        else
        {
            _uiContext.Post(_ =>
            {
                if (!_disposed) action();
            }, null);
        }
    }

    private void QuitApplication()
    {
        if (_disposed) return;
        LogService.Log("[SHUTDOWN] Daemon exiting cleanly.");
        Dispose(true);
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;

        if (disposing)
        {
            CancelActiveTranscription();
            StopEditKeyHook();
            UnregisterAllHotkeys();

            _audioEngine.ErrorOccurred -= OnAudioEngineError;
            _audioEngine.Dispose();

            _pill.EventReceived -= OnPillEvent;
            _pill.Dispose();

            _tray.EventReceived -= OnTrayEvent;
            _tray.Dispose();

            _apiClient.Dispose();
            _msgWindow.DestroyHandle();
            IpcBridge.ClearDaemonStatus();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Invisible top-level Win32 window receiving global <c>WM_HOTKEY</c> and cross-process <c>WM_USER</c> IPC messages.
    /// (Top-level with no <c>WS_VISIBLE</c> so <c>FindWindowW(null, DaemonWindowName)</c> locates it reliably.)
    /// </summary>
    private sealed class DaemonMessageWindow : NativeWindow
    {
        private const int WM_HOTKEY = 0x0312;
        private readonly DaemonContext _owner;

        public DaemonMessageWindow(DaemonContext owner)
        {
            _owner = owner;
            var cp = new CreateParams
            {
                Caption = IpcBridge.DaemonWindowName,
                Style = 0,
                ExStyle = 0,
                X = 0,
                Y = 0,
                Width = 0,
                Height = 0
            };
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                _owner.HandleHotkey(m.WParam.ToInt32());
                return;
            }

            uint msg = unchecked((uint)m.Msg);
            if (msg is IpcBridge.WM_RELOAD_SETTINGS
                or IpcBridge.WM_SUSPEND_HOTKEYS
                or IpcBridge.WM_RESUME_HOTKEYS
                or IpcBridge.WM_OPEN_SETTINGS
                or IpcBridge.WM_QUIT_APP
                or IpcBridge.WM_VERIFY_LICENSE)
            {
                _owner.HandleIpcMessage(msg);
                return;
            }

            base.WndProc(ref m);
        }
    }
}
