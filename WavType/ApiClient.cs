using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WavType;

/// <summary>
/// Async HTTP client for WavType hosted proxy (<c>/api/verify-license</c>, <c>/api/stt</c>, <c>/api/refine</c>, <c>/api/log-transcription</c>),
/// direct BYOK STT providers (<c>xai</c>, <c>openai</c>, <c>gemini</c>, <c>openrouter</c>, <c>azure</c>, <c>elevenlabs</c>, <c>custom</c>),
/// and LLM refinement / Shift-hold spoken editing commands (<c>none</c>, <c>xai</c>, <c>openai</c>, <c>openrouter</c>, <c>cerebras</c>, <c>custom</c>).
/// </summary>
public sealed class ApiClient : IDisposable
{
    public const string DefaultLlmPrompt =
        """
        You are a speech-to-text refinement assistant. Your job is to take raw spoken transcripts and produce the text the user actually intended to type into their current application.

        You are given context about which application the user started recording in (source) and which application they are about to paste into (target). Use this context intelligently.

        Core Directives:
        1. Fix grammar, spelling, punctuation, capitalization, and typos.
        2. Remove speech artifacts: stutter, filler words ("um", "uh", "like like", "you know"), false starts, and self-corrections. Keep the intended meaning.
        3. Use the target application context to infer what the user is trying to type. Think about what kind of input that application accepts and what makes sense:
           - Terminal / shell / command prompt: output should be executable commands. Convert spoken symbols to their characters (e.g., "slash" → /, "dash" → -, "pipe" → |, "dot" → .).
           - Code editor (vscode, cursor, antigravity, etc.): output should be code, commands, or slash-commands as appropriate. If someone says "slash goal fix everything" in a code editor that supports slash commands, output "/goal fix everything" — not "Slash Goal: Fix Everything."
           - Email / messaging (outlook, gmail, slack, etc.): output should be well-formatted prose with proper paragraphs.
           - Chat or AI interface: output what the user intended to send as a message or prompt.
           - General / unknown: use common sense based on the content itself.
        4. When the user speaks a word that clearly represents a symbol in context (like "slash", "dot", "at", "hashtag", "dash"), convert it to the actual character. Use judgment — "I had a slash of inspiration" should stay as words, but "slash goal" at the start of a command should become "/goal".
        5. DETECT AND EXECUTE SPOKEN INSTRUCTIONS: If the user speaks a formatting instruction at the end of their recording (e.g., "please clean up this message so it sounds professional", "format as bullet points", "make this sound like an email"):
           - Apply that instruction to refine the preceding text.
           - Remove the spoken instruction itself from the final output.
        6. Return ONLY the final text the user intended to type. No quotes, no introductions, no explanations, no conversational filler. Just the output.
        """;

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Func<string> _websiteUrlProvider;
    private readonly Func<string> _deviceFingerprintProvider;
    private readonly Func<string> _deviceNameProvider;
    private bool _disposed;

    public ApiClient()
        : this(CreateDefaultHttpClient(), ownsHttpClient: true)
    {
    }

    public ApiClient(
        HttpClient httpClient,
        bool ownsHttpClient = false,
        Func<string>? websiteUrlProvider = null,
        Func<string>? deviceFingerprintProvider = null,
        Func<string>? deviceNameProvider = null)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsHttp = ownsHttpClient;
        _websiteUrlProvider = websiteUrlProvider ?? (() => ConfigService.WebsiteUrl);
        _deviceFingerprintProvider = deviceFingerprintProvider ?? PlatformWin32.GetDeviceFingerprint;
        _deviceNameProvider = deviceNameProvider ?? PlatformWin32.GetDeviceName;
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient
        {
            // Enforce per-request timeouts via linked CancellationTokenSource so user cancel vs timeout are cleanly separated.
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"WavType/{AppConstants.AppVersion}");
        return client;
    }

    /// <summary>
    /// Computes WAV duration in seconds assuming 16 kHz mono 16-bit PCM (32,000 bytes/sec, 44-byte header).
    /// </summary>
    public static double ComputeWavDurationSeconds(byte[]? wavBytes)
    {
        if (wavBytes is null || wavBytes.Length <= 44)
        {
            return 0.0;
        }
        return Math.Max(0.0, (wavBytes.Length - 44) / 32_000.0);
    }

    /// <summary>
    /// Verifies a WavType license key against <c>GET /api/verify-license</c> (5s timeout).
    /// Matches Electron's <c>checkLicenseStatus</c> semantics in <c>main.js</c> lines 285–325.
    /// </summary>
    public async Task<LicenseCheckResult> CheckLicenseStatusAsync(
        string? apiKey,
        bool cachedIsPro,
        CancellationToken ct = default)
    {
        var trimmedKey = apiKey?.Trim() ?? string.Empty;
        if (trimmedKey.Length == 0)
        {
            return new LicenseCheckResult(false, "free", null);
        }

        var url = $"{GetWebsiteBaseUrl()}/api/verify-license";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {trimmedKey}");
        req.Headers.TryAddWithoutValidation("x-device-fingerprint", _deviceFingerprintProvider());
        req.Headers.TryAddWithoutValidation("x-device-name", _deviceNameProvider());

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            using var res = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            var body = await res.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

            if (res.IsSuccessStatusCode)
            {
                var tier = TryExtractJsonString(body, "tier");
                return new LicenseCheckResult(true, string.IsNullOrWhiteSpace(tier) ? "free" : tier, null);
            }

            if (res.StatusCode == HttpStatusCode.Forbidden)
            {
                var code = TryExtractJsonString(body, "code");
                if (string.Equals(code, "DEVICE_LIMIT_EXCEEDED", StringComparison.Ordinal))
                {
                    return new LicenseCheckResult(false, "free", FailureCode.DeviceLimitExceeded);
                }
                return new LicenseCheckResult(false, "free", FailureCode.InvalidKey);
            }

            if (res.StatusCode == HttpStatusCode.Unauthorized || res.StatusCode == HttpStatusCode.NotFound)
            {
                return new LicenseCheckResult(false, "free", FailureCode.InvalidKey);
            }

            // Server 5xx or unexpected status: preserve cached Pro tier.
            return new LicenseCheckResult(true, cachedIsPro ? "pro" : "free", null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Log($"License check failed: {ex.Message}");
            return new LicenseCheckResult(true, cachedIsPro ? "pro" : "free", null);
        }
    }

    /// <summary>
    /// Transcribes a 16 kHz mono 16-bit WAV buffer via the WavType proxy or direct BYOK provider.
    /// Automatically falls back to direct BYOK if the proxy returns 5xx and a <c>CustomApiKey</c> is configured.
    /// Propagates <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled by the user.
    /// </summary>
    public async Task<string> TranscribeAsync(
        byte[] wavBytes,
        AppSettings settings,
        Action<string>? onStatus = null,
        Action<FailureCode?>? onLicenseProblem = null,
        Action? onFallbackProVerified = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wavBytes);
        ArgumentNullException.ThrowIfNull(settings);

        bool useDirectKey = settings.IsByok;
        string token = useDirectKey ? settings.CustomApiKey.Trim() : settings.ApiKey.Trim();
        string provider = useDirectKey ? settings.ApiProvider.Trim().ToLowerInvariant() : "xai";

        if (!useDirectKey && token.Length == 0)
        {
            throw new TranscriptionException(FailureCode.NoKey);
        }

        onStatus?.Invoke(useDirectKey
            ? $"Sending audio directly to {provider}..."
            : "Sending audio via WavType Proxy...");

        int timeoutSeconds = settings.RequestTimeout > 0 ? settings.RequestTimeout : 15;
        string websiteUrl = GetWebsiteBaseUrl();

        using var primaryReq = useDirectKey
            ? BuildProviderSttRequest(provider, token, settings, wavBytes)
            : BuildProxySttRequest(websiteUrl, token, settings, wavBytes, _deviceFingerprintProvider(), _deviceNameProvider());

        var (statusCode, isSuccess, body) = await SendWithTimeoutAsync(primaryReq, timeoutSeconds, ct).ConfigureAwait(false);

        if (!isSuccess)
        {
            // Device limit always surfaces immediately.
            if (statusCode == HttpStatusCode.Forbidden &&
                string.Equals(TryExtractJsonString(body, "code"), "DEVICE_LIMIT_EXCEEDED", StringComparison.Ordinal))
            {
                onLicenseProblem?.Invoke(FailureCode.DeviceLimitExceeded);
                throw new TranscriptionException(FailureCode.DeviceLimitExceeded);
            }

            bool retriesViaDirect = !useDirectKey &&
                                    (int)statusCode >= 500 &&
                                    !string.IsNullOrWhiteSpace(settings.CustomApiKey);

            if (!retriesViaDirect)
            {
                var classified = ClassifyHttpFailure(statusCode, body, useDirectKey, provider);
                if (!useDirectKey && classified.Code == FailureCode.InvalidKey)
                {
                    onLicenseProblem?.Invoke(FailureCode.InvalidKey);
                }
                throw classified;
            }

            // Proxy returned 5xx and user also has a custom API key: retry directly.
            string directProvider = string.IsNullOrWhiteSpace(settings.ApiProvider) ||
                                    settings.ApiProvider.Equals("none", StringComparison.OrdinalIgnoreCase)
                ? "xai"
                : settings.ApiProvider.Trim().ToLowerInvariant();

            LogService.Log($"Proxy failed ({(int)statusCode}), retrying directly to {directProvider}...");
            onStatus?.Invoke($"Proxy unavailable, retrying directly via {directProvider}...");

            using var retryReq = BuildProviderSttRequest(directProvider, settings.CustomApiKey.Trim(), settings, wavBytes);
            var (retryStatus, retrySuccess, retryBody) = await SendWithTimeoutAsync(retryReq, timeoutSeconds, ct).ConfigureAwait(false);

            if (retrySuccess)
            {
                onFallbackProVerified?.Invoke();
                useDirectKey = true;
                provider = directProvider;
                body = retryBody;
            }
            else
            {
                throw new TranscriptionException(
                    FailureCode.ServerError,
                    $"WavType {(int)statusCode}, {directProvider} {(int)retryStatus}");
            }
        }
        else if (!useDirectKey)
        {
            onLicenseProblem?.Invoke(null);
        }

        string text;
        try
        {
            text = ParseProviderResponse(useDirectKey ? provider : "xai", body);
        }
        catch (JsonException ex)
        {
            throw new TranscriptionException(FailureCode.Unknown, $"Invalid transcription response: {ex.Message}", ex);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new TranscriptionException(FailureCode.NoSpeech);
        }

        return text;
    }

    /// <summary>
    /// Refines a raw transcript using the WavType LLM proxy or a direct LLM provider.
    /// Returns the original <paramref name="text"/> on non-cancellation errors, or propagates <see cref="OperationCanceledException"/> on user cancel.
    /// </summary>
    public async Task<string> RefineTranscriptionAsync(
        string text,
        string startAppName,
        string endAppName,
        AppSettings settings,
        Action<string>? onStatus = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(settings);

        string provider = string.IsNullOrWhiteSpace(settings.LlmProvider)
            ? "none"
            : settings.LlmProvider.Trim().ToLowerInvariant();

        using var req = BuildRefineRequest(GetWebsiteBaseUrl(), text, startAppName, endAppName, settings);
        if (req is null)
        {
            if (provider == "none")
            {
                LogService.Log("Refinement skipped: missing WavType License Key for proxy.");
            }
            else
            {
                LogService.Log($"Refinement skipped: missing endpoint or unsupported LLM provider '{provider}'.");
            }
            return text;
        }

        onStatus?.Invoke(provider == "none"
            ? "Refining transcript via WavType LLM Proxy..."
            : $"Refining transcript directly via {provider}...");

        int timeoutSeconds = Math.Max(settings.RequestTimeout > 0 ? settings.RequestTimeout : 15, 30);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            using var res = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            var body = await res.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

            if (!res.IsSuccessStatusCode)
            {
                LogService.Log(provider == "none"
                    ? $"WavType LLM Proxy returned error status {(int)res.StatusCode}: {Truncate(body, 200)}"
                    : $"Direct LLM {provider} call returned error status {(int)res.StatusCode}: {Truncate(body, 200)}");
                return text;
            }

            var refined = provider == "none"
                ? TryExtractJsonString(body, "text")
                : TryExtractChatCompletionContent(body);

            if (!string.IsNullOrWhiteSpace(refined))
            {
                var trimmed = refined.Trim();
                LogService.Log(provider == "none"
                    ? $"Refined text successfully via proxy: {Truncate(trimmed, 60)}..."
                    : $"Refined text successfully via direct LLM {provider}: {Truncate(trimmed, 60)}...");
                return trimmed;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Log(provider == "none"
                ? $"WavType LLM Proxy call failed: {ex.Message}"
                : $"Direct LLM {provider} call failed: {ex.Message}");
        }

        return text;
    }

    /// <summary>
    /// Transcribes Shift-hold spoken editing audio segments and applies them to <paramref name="mainText"/> via LLM.
    /// </summary>
    public async Task<string> ApplyEditingCommandsAsync(
        string mainText,
        IReadOnlyList<byte[]> editWavBuffers,
        AppSettings settings,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(settings);

        if (editWavBuffers is null || editWavBuffers.Count == 0)
        {
            return mainText;
        }

        LogService.Log($"[EDITING] Applying {editWavBuffers.Count} editing command(s) to transcript");

        var instructions = new List<string>(editWavBuffers.Count);
        foreach (var wavBuffer in editWavBuffers)
        {
            ct.ThrowIfCancellationRequested();
            if (wavBuffer is null || wavBuffer.Length == 0)
            {
                continue;
            }

            var editText = await TranscribeEditBufferAsync(wavBuffer, settings, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(editText))
            {
                instructions.Add(editText.Trim());
            }
        }

        if (instructions.Count == 0)
        {
            LogService.Log("[EDITING] No editing instructions transcribed, returning original text");
            return mainText;
        }

        LogService.Log($"[EDITING] Editing instructions: {string.Join(" | ", instructions)}");

        string provider = string.IsNullOrWhiteSpace(settings.LlmProvider)
            ? "none"
            : settings.LlmProvider.Trim().ToLowerInvariant();

        using var req = BuildEditRequest(GetWebsiteBaseUrl(), mainText, instructions, settings);
        if (req is null)
        {
            return mainText;
        }

        int timeoutSeconds = Math.Max(settings.RequestTimeout > 0 ? settings.RequestTimeout : 15, 30);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            using var res = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            var body = await res.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

            if (res.IsSuccessStatusCode)
            {
                var edited = provider == "none"
                    ? TryExtractJsonString(body, "text")
                    : TryExtractChatCompletionContent(body);

                if (!string.IsNullOrWhiteSpace(edited))
                {
                    LogService.Log(provider == "none"
                        ? "[EDITING] Edits applied successfully via proxy"
                        : $"[EDITING] Edits applied successfully via {provider}");
                    return edited.Trim();
                }
            }
            else
            {
                LogService.Log($"[EDITING] LLM returned status {(int)res.StatusCode}: {Truncate(body, 200)}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Log($"[EDITING] Failed to apply edits via LLM: {ex.Message}");
        }

        return mainText;
    }

    /// <summary>
    /// Logs a direct BYOK transcription to <c>POST /api/log-transcription</c> for the Activity Console when a WavType license key is configured.
    /// Never throws on network errors.
    /// </summary>
    public async Task LogDirectTranscriptionAsync(
        string text,
        double durationSeconds,
        AppSettings settings,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var licenseKey = settings.ApiKey?.Trim() ?? string.Empty;
        if (licenseKey.Length == 0 || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var url = $"{GetWebsiteBaseUrl()}/api/log-transcription";
        LogService.Log($"Attempting to log direct transcription to backend: {url}");

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {licenseKey}");
        req.Headers.TryAddWithoutValidation("x-device-fingerprint", _deviceFingerprintProvider());
        req.Headers.TryAddWithoutValidation("x-device-name", _deviceNameProvider());

        var payload = JsonSerializer.Serialize(new
        {
            text = text.Trim(),
            duration = Math.Max(0.0, durationSeconds)
        });
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            using var res = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            var body = await res.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            LogService.Log($"Direct transcription backend response status: {(int)res.StatusCode}");
            if (!string.IsNullOrWhiteSpace(body))
            {
                LogService.Log($"Direct transcription backend response body: {Truncate(body, 200)}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Ignore cancellation for background logging.
        }
        catch (Exception ex)
        {
            LogService.Log($"Failed to log direct transcription: {ex.Message}");
        }
    }

    /// <summary>
    /// Builds the multipart HTTP request for the WavType hosted STT proxy (<c>POST /api/stt</c>).
    /// </summary>
    public static HttpRequestMessage BuildProxySttRequest(
        string websiteUrl,
        string token,
        AppSettings settings,
        byte[] wavBytes,
        string deviceFingerprint,
        string deviceName)
    {
        var baseUrl = websiteUrl.TrimEnd('/');
        var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/stt");
        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        req.Headers.TryAddWithoutValidation("x-device-fingerprint", deviceFingerprint);
        req.Headers.TryAddWithoutValidation("x-device-name", deviceName);
        req.Headers.TryAddWithoutValidation(
            "x-audio-duration",
            ComputeWavDurationSeconds(wavBytes).ToString(CultureInfo.InvariantCulture));

        var form = CreateMultipartContent();
        form.Add(new StringContent("true"), "format");
        form.Add(new StringContent("en"), "language");
        foreach (var term in settings.GetDictionaryTerms())
        {
            form.Add(new StringContent(term), "keyterm");
        }
        AddAudioFilePart(form, "file", wavBytes);
        req.Content = form;
        return req;
    }

    /// <summary>
    /// Builds the HTTP request for direct BYOK STT providers:
    /// <c>xai</c>, <c>openai</c>, <c>gemini</c>, <c>openrouter</c>, <c>azure</c>, <c>elevenlabs</c>, and <c>custom</c>.
    /// </summary>
    public static HttpRequestMessage BuildProviderSttRequest(
        string provider,
        string token,
        AppSettings settings,
        byte[] wavBytes)
    {
        var normalized = (provider ?? string.Empty).Trim().ToLowerInvariant();
        var customModel = settings.CustomModel?.Trim() ?? string.Empty;
        var customEndpoint = settings.CustomEndpoint?.Trim() ?? string.Empty;
        var dictionary = settings.Dictionary?.Trim() ?? string.Empty;

        switch (normalized)
        {
            case "xai":
            {
                var req = new HttpRequestMessage(HttpMethod.Post, "https://api.x.ai/v1/stt");
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
                var form = CreateMultipartContent();
                form.Add(new StringContent("true"), "format");
                form.Add(new StringContent("en"), "language");
                foreach (var term in settings.GetDictionaryTerms())
                {
                    form.Add(new StringContent(term), "keyterm");
                }
                AddAudioFilePart(form, "file", wavBytes);
                req.Content = form;
                return req;
            }

            case "openai":
            {
                var req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/audio/transcriptions");
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
                var form = CreateMultipartContent();
                form.Add(new StringContent(customModel.Length > 0 ? customModel : "whisper-1"), "model");
                form.Add(new StringContent("en"), "language");
                if (dictionary.Length > 0)
                {
                    form.Add(new StringContent(dictionary), "prompt");
                }
                AddAudioFilePart(form, "file", wavBytes);
                req.Content = form;
                return req;
            }

            case "gemini":
            {
                var model = customModel.Length > 0 ? customModel : "gemini-2.5-flash";
                var endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={Uri.EscapeDataString(token)}";
                var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
                var base64Audio = Convert.ToBase64String(wavBytes);
                var promptText = "Transcribe this audio. Output only the transcription, nothing else. Do not add any introduction, tags, or formatting.";
                if (dictionary.Length > 0)
                {
                    promptText += $" Pay special attention to these terms: {dictionary}";
                }

                var payload = JsonSerializer.Serialize(new
                {
                    contents = new[]
                    {
                        new
                        {
                            parts = new object[]
                            {
                                new
                                {
                                    inlineData = new
                                    {
                                        mimeType = "audio/wav",
                                        data = base64Audio
                                    }
                                },
                                new
                                {
                                    text = promptText
                                }
                            }
                        }
                    },
                    generationConfig = new { temperature = 0.0 }
                });
                req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                return req;
            }

            case "openrouter":
            {
                var req = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai/api/v1/audio/transcriptions");
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
                var payload = JsonSerializer.Serialize(new
                {
                    model = customModel.Length > 0 ? customModel : "openai/whisper-large-v3",
                    input_audio = new
                    {
                        data = Convert.ToBase64String(wavBytes),
                        format = "wav"
                    }
                });
                req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                return req;
            }

            case "azure":
            {
                var url = customEndpoint.Length > 0 ? customEndpoint : "eastus";
                if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    url = $"https://{url}.api.cognitive.microsoft.com/speechtotext/transcriptions:transcribe?api-version=2025-10-15";
                }

                var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", token);

                var definitionJson = JsonSerializer.Serialize(new
                {
                    locales = new[] { "en-US" },
                    profanityFilterMode = "Masked",
                    model = customModel.Length > 0 ? customModel : "mai-transcribe-1.5"
                });

                var form = CreateMultipartContent();
                form.Add(new StringContent(definitionJson, Encoding.UTF8, "application/json"), "definition");
                AddAudioFilePart(form, "audio", wavBytes);
                req.Content = form;
                return req;
            }

            case "elevenlabs":
            {
                var req = new HttpRequestMessage(HttpMethod.Post, "https://api.elevenlabs.io/v1/speech-to-text");
                req.Headers.TryAddWithoutValidation("xi-api-key", token);
                var form = CreateMultipartContent();
                form.Add(new StringContent(customModel.Length > 0 ? customModel : "scribe_v1"), "model_id");
                AddAudioFilePart(form, "file", wavBytes);
                req.Content = form;
                return req;
            }

            case "custom":
            {
                if (customEndpoint.Length == 0 || !Uri.TryCreate(customEndpoint, UriKind.Absolute, out _))
                {
                    throw new TranscriptionException(
                        FailureCode.Unknown,
                        "Custom transcription endpoint URL is missing or invalid.");
                }

                var req = new HttpRequestMessage(HttpMethod.Post, customEndpoint);
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
                var form = CreateMultipartContent();
                if (customModel.Length > 0)
                {
                    form.Add(new StringContent(customModel), "model");
                }
                form.Add(new StringContent("en"), "language");
                if (dictionary.Length > 0)
                {
                    form.Add(new StringContent(dictionary), "prompt");
                }
                AddAudioFilePart(form, "file", wavBytes);
                req.Content = form;
                return req;
            }

            default:
                throw new TranscriptionException(
                    FailureCode.Unknown,
                    $"Unsupported transcription provider: {provider}");
        }
    }

    /// <summary>
    /// Parses transcribed text from a provider JSON response body (Gemini, Azure, OpenAI/xAI/OpenRouter/ElevenLabs/Custom).
    /// </summary>
    public static string ParseProviderResponse(string provider, string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return string.Empty;
        }

        using var doc = JsonDocument.Parse(responseBody);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        var normalized = (provider ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized == "gemini")
        {
            if (root.TryGetProperty("candidates", out var candidates) &&
                candidates.ValueKind == JsonValueKind.Array &&
                candidates.GetArrayLength() > 0)
            {
                var first = candidates[0];
                if (first.TryGetProperty("content", out var content) &&
                    content.TryGetProperty("parts", out var parts) &&
                    parts.ValueKind == JsonValueKind.Array &&
                    parts.GetArrayLength() > 0 &&
                    parts[0].TryGetProperty("text", out var textEl) &&
                    textEl.ValueKind == JsonValueKind.String)
                {
                    return textEl.GetString() ?? string.Empty;
                }
            }
            return string.Empty;
        }

        if (normalized == "azure")
        {
            if (TryJoinAzurePhraseTexts(root, "combinedPhrases", out var combined))
            {
                return combined;
            }
            if (TryJoinAzurePhraseTexts(root, "phrases", out var phrases))
            {
                return phrases;
            }
            return string.Empty;
        }

        if (root.TryGetProperty("text", out var defaultText) && defaultText.ValueKind == JsonValueKind.String)
        {
            return defaultText.GetString() ?? string.Empty;
        }

        return string.Empty;
    }

    /// <summary>
    /// Maps an HTTP error status and response payload to the exact <see cref="FailureCode"/> semantics from <c>main.js</c>.
    /// </summary>
    public static TranscriptionException ClassifyHttpFailure(
        HttpStatusCode statusCode,
        string? responseBody,
        bool useDirectKey,
        string provider)
    {
        int codeInt = (int)statusCode;
        string rawBody = responseBody ?? string.Empty;
        string? parsedCode = null;
        string errMsg = rawBody;

        if (!string.IsNullOrWhiteSpace(rawBody))
        {
            try
            {
                using var doc = JsonDocument.Parse(rawBody);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.String)
                    {
                        parsedCode = codeEl.GetString();
                    }

                    if (root.TryGetProperty("error", out var errEl))
                    {
                        if (errEl.ValueKind == JsonValueKind.Object &&
                            errEl.TryGetProperty("message", out var msgEl) &&
                            msgEl.ValueKind == JsonValueKind.String)
                        {
                            errMsg = msgEl.GetString() ?? errMsg;
                        }
                        else if (errEl.ValueKind == JsonValueKind.String)
                        {
                            errMsg = errEl.GetString() ?? errMsg;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Non-JSON error body; keep raw text.
            }
        }

        if (string.IsNullOrWhiteSpace(errMsg))
        {
            errMsg = $"HTTP {codeInt}";
        }

        if (statusCode == HttpStatusCode.Forbidden &&
            string.Equals(parsedCode, "DEVICE_LIMIT_EXCEEDED", StringComparison.Ordinal))
        {
            return new TranscriptionException(FailureCode.DeviceLimitExceeded);
        }

        string detail = Truncate(errMsg, 200);

        if (statusCode == HttpStatusCode.Unauthorized)
        {
            return new TranscriptionException(useDirectKey ? FailureCode.ProviderAuth : FailureCode.InvalidKey);
        }

        if (statusCode == HttpStatusCode.Forbidden)
        {
            if (!useDirectKey && detail.Contains("limit reached", StringComparison.OrdinalIgnoreCase))
            {
                return new TranscriptionException(FailureCode.UsageLimit);
            }
            if (useDirectKey)
            {
                return new TranscriptionException(FailureCode.ProviderAuth);
            }
        }

        if (statusCode == (HttpStatusCode)429)
        {
            return new TranscriptionException(FailureCode.RateLimit);
        }

        if (codeInt >= 500)
        {
            string label = !useDirectKey && string.Equals(provider, "xai", StringComparison.OrdinalIgnoreCase)
                ? "WavType"
                : provider;
            return new TranscriptionException(FailureCode.ServerError, $"{label} {codeInt}");
        }

        return new TranscriptionException(FailureCode.Unknown, string.IsNullOrWhiteSpace(detail) ? $"HTTP {codeInt}" : detail);
    }

    /// <summary>
    /// Builds the HTTP request for LLM transcript refinement (proxy or direct).
    /// Returns <c>null</c> when required credentials/endpoint are absent or the provider is unsupported.
    /// </summary>
    public static HttpRequestMessage? BuildRefineRequest(
        string websiteUrl,
        string text,
        string startAppName,
        string endAppName,
        AppSettings settings)
    {
        var prompt = !string.IsNullOrWhiteSpace(settings.LlmPrompt)
            ? $"{DefaultLlmPrompt}\n\nUser-Defined Refinement Rules:\n{settings.LlmPrompt}"
            : DefaultLlmPrompt;

        var provider = string.IsNullOrWhiteSpace(settings.LlmProvider)
            ? "none"
            : settings.LlmProvider.Trim().ToLowerInvariant();

        if (provider == "none")
        {
            var proxyKey = settings.ApiKey?.Trim() ?? string.Empty;
            if (proxyKey.Length == 0)
            {
                return null;
            }

            var req = new HttpRequestMessage(HttpMethod.Post, $"{websiteUrl.TrimEnd('/')}/api/refine");
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {proxyKey}");
            var payload = JsonSerializer.Serialize(new
            {
                prompt,
                text,
                startAppName = startAppName ?? string.Empty,
                endAppName = endAppName ?? string.Empty
            });
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            return req;
        }

        var apiKey = !string.IsNullOrWhiteSpace(settings.LlmApiKey)
            ? settings.LlmApiKey.Trim()
            : settings.CustomApiKey?.Trim() ?? string.Empty;

        var userContent =
            $"Transcript to refine:\n\"\"\"\n{text}\n\"\"\"\n\nContext details:\n- Source application: {(string.IsNullOrWhiteSpace(startAppName) ? "unknown" : startAppName)}\n- Target/destination application: {(string.IsNullOrWhiteSpace(endAppName) ? "unknown" : endAppName)}";

        var messages = new[]
        {
            new { role = "system", content = prompt },
            new { role = "user", content = userContent }
        };

        return BuildDirectLlmRequest(provider, apiKey, settings.LlmModel, settings.LlmEndpoint, messages);
    }

    /// <summary>
    /// Builds the HTTP request for applying Shift-hold spoken editing instructions via LLM (proxy or direct).
    /// </summary>
    public static HttpRequestMessage? BuildEditRequest(
        string websiteUrl,
        string mainText,
        IReadOnlyList<string> editingInstructions,
        AppSettings settings)
    {
        if (editingInstructions is null || editingInstructions.Count == 0)
        {
            return null;
        }

        var numbered = string.Join("\n", editingInstructions.Select((inst, i) => $"{i + 1}. {inst}"));
        var editPrompt =
            $"You are a text editing assistant. Apply the following spoken editing instruction(s) to the given text. Return ONLY the modified text with the edits applied. No explanations, no quotes, no introductions.\n\nText to edit:\n\"\"\"\n{mainText}\n\"\"\"\n\nEditing instruction(s):\n{numbered}\n\nReturn only the edited text:";

        var provider = string.IsNullOrWhiteSpace(settings.LlmProvider)
            ? "none"
            : settings.LlmProvider.Trim().ToLowerInvariant();

        if (provider == "none")
        {
            var proxyKey = settings.ApiKey?.Trim() ?? string.Empty;
            if (proxyKey.Length == 0)
            {
                return null;
            }

            var req = new HttpRequestMessage(HttpMethod.Post, $"{websiteUrl.TrimEnd('/')}/api/refine");
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {proxyKey}");
            var payload = JsonSerializer.Serialize(new
            {
                prompt = editPrompt,
                text = mainText,
                startAppName = string.Empty,
                endAppName = string.Empty,
                isEdit = true
            });
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            return req;
        }

        var apiKey = !string.IsNullOrWhiteSpace(settings.LlmApiKey)
            ? settings.LlmApiKey.Trim()
            : settings.CustomApiKey?.Trim() ?? string.Empty;

        var messages = new[]
        {
            new { role = "user", content = editPrompt }
        };

        return BuildDirectLlmRequest(provider, apiKey, settings.LlmModel, settings.LlmEndpoint, messages);
    }

    private static HttpRequestMessage? BuildDirectLlmRequest(
        string provider,
        string apiKey,
        string? configuredModel,
        string? customEndpoint,
        object[] messages)
    {
        var modelTrimmed = configuredModel?.Trim() ?? string.Empty;

        string endpoint;
        string bodyJson;

        switch (provider)
        {
            case "openrouter":
                endpoint = "https://openrouter.ai/api/v1/chat/completions";
                bodyJson = JsonSerializer.Serialize(new
                {
                    model = modelTrimmed.Length > 0 ? modelTrimmed : "google/gemini-2.5-flash",
                    messages,
                    temperature = 0.1
                });
                break;

            case "openai":
                endpoint = "https://api.openai.com/v1/chat/completions";
                bodyJson = JsonSerializer.Serialize(new
                {
                    model = modelTrimmed.Length > 0 ? modelTrimmed : "gpt-4o-mini",
                    messages,
                    temperature = 0.1
                });
                break;

            case "xai":
                endpoint = "https://api.x.ai/v1/chat/completions";
                bodyJson = JsonSerializer.Serialize(new
                {
                    model = modelTrimmed.Length > 0 ? modelTrimmed : AppConstants.DefaultLlmModel,
                    messages,
                    temperature = 0.1
                });
                break;

            case "cerebras":
                endpoint = "https://api.cerebras.ai/v1/chat/completions";
                bodyJson = JsonSerializer.Serialize(new
                {
                    model = modelTrimmed.Length > 0 ? modelTrimmed : "gpt-oss-120b",
                    messages,
                    reasoning_effort = "medium",
                    temperature = 1,
                    top_p = 1
                });
                break;

            case "custom":
                endpoint = customEndpoint?.Trim() ?? string.Empty;
                if (endpoint.Length == 0 || !Uri.TryCreate(endpoint, UriKind.Absolute, out _))
                {
                    return null;
                }
                bodyJson = JsonSerializer.Serialize(new
                {
                    model = modelTrimmed.Length > 0 ? modelTrimmed : AppConstants.DefaultLlmModel,
                    messages,
                    temperature = 0.1
                });
                break;

            default:
                return null;
        }

        var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
        req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
        return req;
    }

    private async Task<string> TranscribeEditBufferAsync(byte[] wavBuffer, AppSettings settings, CancellationToken ct)
    {
        bool useDirectKey = settings.IsByok;
        string token = useDirectKey ? settings.CustomApiKey.Trim() : settings.ApiKey.Trim();
        string provider = useDirectKey ? settings.ApiProvider.Trim().ToLowerInvariant() : "xai";

        if (!useDirectKey && token.Length == 0)
        {
            return string.Empty;
        }

        int timeoutSeconds = settings.RequestTimeout > 0 ? settings.RequestTimeout : 15;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            using var req = useDirectKey
                ? BuildProviderSttRequest(provider, token, settings, wavBuffer)
                : BuildProxySttRequest(GetWebsiteBaseUrl(), token, settings, wavBuffer, _deviceFingerprintProvider(), _deviceNameProvider());

            using var res = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            var body = await res.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

            if (!res.IsSuccessStatusCode)
            {
                LogService.Log($"[EDITING] STT error: {(int)res.StatusCode} {Truncate(body, 200)}");
                return string.Empty;
            }

            return ParseProviderResponse(useDirectKey ? provider : "xai", body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Log($"[EDITING] STT request failed: {ex.Message}");
            return string.Empty;
        }
    }

    private async Task<(HttpStatusCode StatusCode, bool IsSuccess, string Body)> SendWithTimeoutAsync(
        HttpRequestMessage req,
        int timeoutSeconds,
        CancellationToken userCt)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(userCt);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            using var res = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            var body = await res.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            return (res.StatusCode, res.IsSuccessStatusCode, body);
        }
        catch (OperationCanceledException) when (userCt.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new TranscriptionException(FailureCode.Timeout, null, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new TranscriptionException(FailureCode.Offline, ex.Message, ex);
        }
    }

    private string GetWebsiteBaseUrl()
    {
        var url = _websiteUrlProvider()?.Trim();
        return string.IsNullOrEmpty(url) ? "https://wavtype.com" : url.TrimEnd('/');
    }

    private static MultipartFormDataContent CreateMultipartContent()
    {
        var boundary = $"----WavTypeBoundary{Guid.NewGuid():N}";
        var form = new MultipartFormDataContent(boundary);
        form.Headers.Remove("Content-Type");
        form.Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={boundary}");
        return form;
    }

    private static void AddAudioFilePart(MultipartFormDataContent form, string fieldName, byte[] wavBytes)
    {
        var audioContent = new ByteArrayContent(wavBytes);
        audioContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audioContent, fieldName, "recording.wav");
    }

    private static bool TryJoinAzurePhraseTexts(JsonElement root, string propertyName, out string joined)
    {
        joined = string.Empty;
        if (!root.TryGetProperty(propertyName, out var arr) ||
            arr.ValueKind != JsonValueKind.Array ||
            arr.GetArrayLength() == 0)
        {
            return false;
        }

        var parts = new List<string>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("text", out var t) &&
                t.ValueKind == JsonValueKind.String)
            {
                parts.Add(t.GetString() ?? string.Empty);
            }
        }

        if (parts.Count == 0)
        {
            return false;
        }

        joined = string.Join(" ", parts);
        return true;
    }

    private static string? TryExtractJsonString(string json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(propertyName, out var el) &&
                el.ValueKind == JsonValueKind.String)
            {
                return el.GetString();
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON.
        }
        return null;
    }

    private static string? TryExtractChatCompletionContent(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("message", out var msg) &&
                msg.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
            {
                return content.GetString();
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON.
        }
        return null;
    }

    private static string Truncate(string s, int maxLen)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= maxLen)
        {
            return s;
        }
        return s[..maxLen];
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
