using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WavType;

public static class AppConstants
{
    public const string AppName = "WavType";
    public const string AppVersion = "1.2.0";
    public const string DefaultHotkey = "CmdOrCtrl+Shift+V";
    public const string DefaultCancelHotkey = "CmdOrCtrl+Shift+X";
    public const string DefaultEditHotkey = "Shift";
    public const string DefaultLlmModel = "grok-build-0.1";

    public const string LogoResourceName = "WavType.Assets.wavtypelogo.png";
    public const string CancelSoundResourceName = "WavType.Assets.cancelled.wav";

    public static Stream? OpenEmbeddedAsset(string logicalName)
    {
        return Assembly.GetExecutingAssembly().GetManifestResourceStream(logicalName);
    }

    public static byte[] ReadEmbeddedAssetBytes(string logicalName)
    {
        using var stream = OpenEmbeddedAsset(logicalName);
        if (stream is null)
        {
            return Array.Empty<byte>();
        }
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppState
{
    Idle,
    Checking,
    Recording,
    Processing,
    Failed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FailureCode
{
    NoKey,
    InvalidKey,
    DeviceLimitExceeded,
    UsageLimit,
    ProviderAuth,
    RateLimit,
    Offline,
    Timeout,
    ServerError,
    MicError,
    NoSpeech,
    Unknown
}

public static class FailureActions
{
    public const string Settings = "settings";
    public const string Account = "account";
}

public sealed record FailureInfo(
    [property: JsonPropertyName("code")] FailureCode Code,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("action")] string? Action)
{
    [JsonIgnore]
    public bool IsActionable => !string.IsNullOrEmpty(Action);
}

/// <summary>
/// Canonical failure catalog matching Electron's <c>FAILURES</c> map in <c>main.js</c>.
/// </summary>
public static class Failures
{
    public static string GetLabel(FailureCode code) => code switch
    {
        FailureCode.NoKey => "KEY REQUIRED",
        FailureCode.InvalidKey => "INVALID KEY",
        FailureCode.DeviceLimitExceeded => "DEVICE LIMIT",
        FailureCode.UsageLimit => "USAGE LIMIT",
        FailureCode.ProviderAuth => "BAD API KEY",
        FailureCode.RateLimit => "RATE LIMITED",
        FailureCode.Offline => "OFFLINE",
        FailureCode.Timeout => "TIMED OUT",
        FailureCode.ServerError => "SERVER ERROR",
        FailureCode.MicError => "MIC ERROR",
        FailureCode.NoSpeech => "NO SPEECH",
        _ => "ERROR"
    };

    public static string GetDefaultMessage(FailureCode code) => code switch
    {
        FailureCode.NoKey => "Choose a transcription provider and enter its API key in Settings > Account & providers.",
        FailureCode.InvalidKey => "Your history sync key was not recognized. Copy it from your WavType account.",
        FailureCode.DeviceLimitExceeded => "WavType is already active on 3 devices. Remove a device on your account page, then try again.",
        FailureCode.UsageLimit => "Check the usage limit for your transcription provider.",
        FailureCode.ProviderAuth => "Your transcription provider rejected the API key. Check it in Settings > Account.",
        FailureCode.RateLimit => "The transcription service is rate limiting requests. Wait a moment and retry.",
        FailureCode.Offline => "Could not reach the transcription service. Check your internet connection and retry.",
        FailureCode.Timeout => "The transcription service took too long to respond. Retry, or raise the request timeout in Settings.",
        FailureCode.ServerError => "The transcription service had a problem. Retry in a moment.",
        FailureCode.MicError => "WavType could not use your microphone. Check Windows microphone permissions and the selected device in Settings.",
        FailureCode.NoSpeech => "No speech was detected. Check your microphone and try again.",
        _ => "Something went wrong."
    };

    public static string? GetAction(FailureCode code) => code switch
    {
        FailureCode.NoKey or FailureCode.InvalidKey or FailureCode.ProviderAuth or FailureCode.MicError => FailureActions.Settings,
        FailureCode.DeviceLimitExceeded or FailureCode.UsageLimit => FailureActions.Account,
        _ => null
    };

    public static FailureInfo FromCode(FailureCode code, string? detail = null)
    {
        var baseMsg = GetDefaultMessage(code);
        var trimmed = string.IsNullOrWhiteSpace(detail) ? null : detail.Trim();
        var message = (code, trimmed) switch
        {
            (FailureCode.Unknown, not null) => trimmed,
            (FailureCode.ServerError or FailureCode.MicError, not null) => $"{baseMsg} ({trimmed})",
            _ => baseMsg
        };
        return new FailureInfo(code, GetLabel(code), message, GetAction(code));
    }
}

public sealed class TranscriptionException : Exception
{
    public FailureCode Code { get; }
    public string? Detail { get; }

    public TranscriptionException(FailureCode code, string? detail = null, Exception? inner = null)
        : base(string.IsNullOrWhiteSpace(detail) ? Failures.GetDefaultMessage(code) : detail, inner)
    {
        Code = code;
        Detail = string.IsNullOrWhiteSpace(detail) ? null : detail.Trim();
    }

    public FailureInfo ToFailureInfo() => Failures.FromCode(Code, Detail);
}

public enum PillMode
{
    Hidden,
    Listening,
    Editing,
    Transcribing,
    ProcessingEdit,
    Failed
}

public sealed record PillVisualState(
    PillMode Mode,
    string? FailureLabel = null,
    string? FailureMessage = null,
    bool Actionable = false)
{
    public static PillVisualState Hidden { get; } = new(PillMode.Hidden);
    public static PillVisualState Listening { get; } = new(PillMode.Listening);
    public static PillVisualState Editing { get; } = new(PillMode.Editing);
    public static PillVisualState Transcribing { get; } = new(PillMode.Transcribing);
    public static PillVisualState ProcessingEdit { get; } = new(PillMode.ProcessingEdit);

    public static PillVisualState Failed(string label, string message, bool actionable) =>
        new(PillMode.Failed, label, message, actionable);

    public static PillVisualState FromFailure(FailureInfo info) =>
        new(PillMode.Failed, info.Label, info.Message, info.IsActionable);
}

public enum PillEvent
{
    Cancel,
    Finish,
    Retry,
    FailureAction,
    OpenSettings,
    Quit
}

public enum TrayEvent
{
    OpenSettings,
    ToggleEnabled,
    Quit
}

public enum EditKeyEvent
{
    Pressed,
    Released
}

public enum FeedbackSound
{
    Start,
    Stop,
    Success,
    Error,
    Cancel
}

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault);

public sealed record LicenseCheckResult(bool IsValid, FailureCode? Error = null);

public sealed record HotkeySpec(uint Modifiers, uint VirtualKey, string Raw);

public sealed class DaemonStatus
{
    [JsonPropertyName("state")]
    public AppState State { get; set; } = AppState.Idle;

    [JsonPropertyName("message")]
    public string Message { get; set; } = "Ready to dictate";

    [JsonPropertyName("licenseProblem")]
    public FailureInfo? LicenseProblem { get; set; }

    [JsonPropertyName("daemonPid")]
    public int DaemonPid { get; set; } = Environment.ProcessId;

    [JsonPropertyName("updatedAtMs")]
    public long UpdatedAtMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

/// <summary>
/// Lenient integer JSON converter so numbers serialized as floats (e.g. 60.0) or strings load cleanly.
/// </summary>
public sealed class LenientInt32Converter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            if (reader.TryGetInt32(out var i)) return i;
            if (reader.TryGetDouble(out var d)) return (int)Math.Round(d);
        }
        if (reader.TokenType == JsonTokenType.String && int.TryParse(reader.GetString(), out var parsed))
        {
            return parsed;
        }
        return 0;
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value);
    }
}

/// <summary>
/// 100% compatible with Electron's <c>%APPDATA%\WavType\settings.json</c> schema.
/// Preserves unknown/legacy properties via <see cref="Extra"/>.
/// </summary>
public sealed class AppSettings
{
    [JsonPropertyName("apiKey")]
    public string ApiKey { get; set; } = string.Empty;

    [JsonPropertyName("customApiKey")]
    public string CustomApiKey { get; set; } = string.Empty;

    [JsonPropertyName("apiProvider")]
    public string ApiProvider { get; set; } = "none";

    [JsonPropertyName("customEndpoint")]
    public string CustomEndpoint { get; set; } = string.Empty;

    [JsonPropertyName("customModel")]
    public string CustomModel { get; set; } = string.Empty;

    [JsonPropertyName("openAtLogin")]
    public bool OpenAtLogin { get; set; } = true;

    [JsonPropertyName("hotkey")]
    public string Hotkey { get; set; } = AppConstants.DefaultHotkey;

    [JsonPropertyName("cancelHotkey")]
    public string CancelHotkey { get; set; } = AppConstants.DefaultCancelHotkey;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("autoPaste")]
    public bool AutoPaste { get; set; } = true;

    [JsonPropertyName("volume")]
    [JsonConverter(typeof(LenientInt32Converter))]
    public int Volume { get; set; } = 60;

    [JsonPropertyName("requestTimeout")]
    [JsonConverter(typeof(LenientInt32Converter))]
    public int RequestTimeout { get; set; } = 15;

    [JsonPropertyName("windowWidth")]
    [JsonConverter(typeof(LenientInt32Converter))]
    public int WindowWidth { get; set; } = 960;

    [JsonPropertyName("windowHeight")]
    [JsonConverter(typeof(LenientInt32Converter))]
    public int WindowHeight { get; set; } = 740;

    [JsonPropertyName("zoomFactor")]
    public double ZoomFactor { get; set; } = 1.0;

    [JsonPropertyName("saveLogsLocally")]
    public bool SaveLogsLocally { get; set; }

    [JsonPropertyName("localLogsPath")]
    public string LocalLogsPath { get; set; } = string.Empty;

    [JsonPropertyName("saveAudioLog")]
    public bool SaveAudioLog { get; set; } = true;

    [JsonPropertyName("saveTextLog")]
    public bool SaveTextLog { get; set; } = true;

    [JsonPropertyName("refineWithLLM")]
    public bool RefineWithLLM { get; set; } = true;

    [JsonPropertyName("llmProvider")]
    public string LlmProvider { get; set; } = "none";

    [JsonPropertyName("llmApiKey")]
    public string LlmApiKey { get; set; } = string.Empty;

    [JsonPropertyName("llmEndpoint")]
    public string LlmEndpoint { get; set; } = string.Empty;

    [JsonPropertyName("llmModel")]
    public string LlmModel { get; set; } = AppConstants.DefaultLlmModel;

    [JsonPropertyName("llmPrompt")]
    public string LlmPrompt { get; set; } = string.Empty;

    [JsonPropertyName("editHotkey")]
    public string EditHotkey { get; set; } = AppConstants.DefaultEditHotkey;

    [JsonPropertyName("dictionary")]
    public string Dictionary { get; set; } = string.Empty;

    [JsonPropertyName("selectedDeviceId")]
    public string SelectedDeviceId { get; set; } = "default";

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    [JsonIgnore]
    public bool UsesPersonalProvider => !string.IsNullOrWhiteSpace(ApiProvider) &&
        !string.Equals(ApiProvider.Trim(), "none", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsByok => UsesPersonalProvider && !string.IsNullOrWhiteSpace(CustomApiKey);

    [JsonIgnore]
    public bool HasWritingProvider => !string.IsNullOrWhiteSpace(LlmProvider) &&
        !string.Equals(LlmProvider.Trim(), "none", StringComparison.OrdinalIgnoreCase) &&
        (!string.IsNullOrWhiteSpace(LlmApiKey) ||
         (string.Equals(LlmProvider, "custom", StringComparison.OrdinalIgnoreCase)
            ? !string.IsNullOrWhiteSpace(LlmEndpoint)
            : IsByok && string.Equals(LlmProvider, ApiProvider, StringComparison.OrdinalIgnoreCase)));

    [JsonIgnore]
    public bool IsDefaultDevice =>
        string.IsNullOrWhiteSpace(SelectedDeviceId) ||
        string.Equals(SelectedDeviceId.Trim(), "default", StringComparison.OrdinalIgnoreCase);

    public List<string> GetDictionaryTerms()
    {
        if (string.IsNullOrWhiteSpace(Dictionary)) return new List<string>();
        return Dictionary
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length > 0 && t.Length <= 50)
            .ToList();
    }

    public void ApplyMigrations()
    {
        ApiKey ??= string.Empty;
        CustomApiKey ??= string.Empty;
        ApiProvider = string.IsNullOrWhiteSpace(ApiProvider) ? "none" : ApiProvider;
        CustomEndpoint ??= string.Empty;
        CustomModel ??= string.Empty;
        Hotkey ??= AppConstants.DefaultHotkey;
        CancelHotkey ??= AppConstants.DefaultCancelHotkey;
        LocalLogsPath ??= string.Empty;
        LlmProvider = string.IsNullOrWhiteSpace(LlmProvider) ? "none" : LlmProvider;
        LlmApiKey ??= string.Empty;
        LlmEndpoint ??= string.Empty;
        LlmModel = string.IsNullOrWhiteSpace(LlmModel) ? AppConstants.DefaultLlmModel : LlmModel;
        LlmPrompt ??= string.Empty;
        EditHotkey = string.IsNullOrWhiteSpace(EditHotkey) ? AppConstants.DefaultEditHotkey : EditHotkey;
        Dictionary ??= string.Empty;
        SelectedDeviceId ??= "default";

        var trimmedKey = ApiKey.Trim();
        if (trimmedKey.Length == 0 ||
            trimmedKey.StartsWith("sk-or-", StringComparison.Ordinal))
        {
            ApiKey = string.Empty;
        }

        if (RequestTimeout == 8)
        {
            RequestTimeout = 15;
        }
        RequestTimeout = Math.Clamp(RequestTimeout <= 0 ? 15 : RequestTimeout, 5, 120);
        Volume = Math.Clamp(Volume, 0, 100);
        if (WindowWidth < 400) WindowWidth = 960;
        if (WindowHeight < 300) WindowHeight = 740;
        if (ZoomFactor <= 0.1 || double.IsNaN(ZoomFactor)) ZoomFactor = 1.0;

        // Legacy customXaiKey migration from Electron main.js lines 369-372.
        if (string.IsNullOrWhiteSpace(CustomApiKey) &&
            Extra is not null &&
            Extra.TryGetValue("customXaiKey", out var legacyEl) &&
            legacyEl.ValueKind == JsonValueKind.String)
        {
            var legacy = legacyEl.GetString();
            if (!string.IsNullOrWhiteSpace(legacy))
            {
                CustomApiKey = legacy.Trim();
                ApiProvider = "xai";
            }
        }
    }

    public AppSettings Clone()
    {
        var json = JsonSerializer.Serialize(this, ConfigService.JsonOptions);
        return JsonSerializer.Deserialize<AppSettings>(json, ConfigService.JsonOptions) ?? new AppSettings();
    }
}
