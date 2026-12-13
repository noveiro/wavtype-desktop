using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WavType;
using Xunit;

namespace WavType.Tests;

public sealed class AudioApiTests
{
    private static byte[] MakeDummyWav(int pcmBytesCount = 3200)
    {
        var pcm = new byte[pcmBytesCount];
        for (int i = 0; i < pcmBytesCount / 2; i++)
        {
            short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / 16000.0) * 10_000);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 2, 2), sample);
        }
        return AudioEngine.BuildWavFromPcm16(pcm);
    }

    #region AudioEngine Tests

    [Fact]
    public void BuildWavFromPcm16_ProducesCanonical16kHzMono16BitHeader()
    {
        var pcm = new byte[32_000]; // Exactly 1.0 second at 16 kHz mono 16-bit
        BitConverter.TryWriteBytes(pcm.AsSpan(0, 2), (short)1234);
        BitConverter.TryWriteBytes(pcm.AsSpan(2, 2), (short)-5678);

        var wav = AudioEngine.BuildWavFromPcm16(pcm);

        Assert.Equal(44 + pcm.Length, wav.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal((uint)(36 + pcm.Length), BitConverter.ToUInt32(wav, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(wav, 12, 4));
        Assert.Equal(16u, BitConverter.ToUInt32(wav, 16));
        Assert.Equal((ushort)1, BitConverter.ToUInt16(wav, 20)); // PCM
        Assert.Equal((ushort)1, BitConverter.ToUInt16(wav, 22)); // Mono
        Assert.Equal(16_000u, BitConverter.ToUInt32(wav, 24));   // Sample rate
        Assert.Equal(32_000u, BitConverter.ToUInt32(wav, 28));   // Byte rate
        Assert.Equal((ushort)2, BitConverter.ToUInt16(wav, 32)); // Block align
        Assert.Equal((ushort)16, BitConverter.ToUInt16(wav, 34)); // Bits per sample
        Assert.Equal("data", Encoding.ASCII.GetString(wav, 36, 4));
        Assert.Equal((uint)pcm.Length, BitConverter.ToUInt32(wav, 40));
        Assert.Equal((short)1234, BitConverter.ToInt16(wav, 44));
        Assert.Equal((short)-5678, BitConverter.ToInt16(wav, 46));
        Assert.Equal(1.0, ApiClient.ComputeWavDurationSeconds(wav), precision: 6);
    }

    [Fact]
    public void ListInputDevices_AlwaysIncludesDefaultFirst_AndResolvesIdsCleanly()
    {
        var devices = AudioEngine.ListInputDevices();
        Assert.NotEmpty(devices);
        Assert.Equal("default", devices[0].Id);
        Assert.True(devices[0].IsDefault);

        var mockDevices = new List<AudioDeviceInfo>
        {
            new("default", "Default System Microphone", true),
            new("USB Mic", "USB Mic", false),
            new("Headset Mic", "Headset Mic", false)
        };

        Assert.Equal(0xFFFF_FFFFu, AudioEngine.ResolveWaveInDeviceId(null, mockDevices));
        Assert.Equal(0xFFFF_FFFFu, AudioEngine.ResolveWaveInDeviceId("default", mockDevices));
        Assert.Equal(0u, AudioEngine.ResolveWaveInDeviceId("USB Mic", mockDevices));
        Assert.Equal(1u, AudioEngine.ResolveWaveInDeviceId("headset mic", mockDevices));
        Assert.Equal(1u, AudioEngine.ResolveWaveInDeviceId("1", mockDevices));
        Assert.Equal(0u, AudioEngine.ResolveWaveInDeviceId("winmm:0", mockDevices));
        Assert.Equal(0xFFFF_FFFFu, AudioEngine.ResolveWaveInDeviceId("legacy-webrtc-hash-abc123", mockDevices));
    }

    [Fact]
    public void Cancel_WithZeroSamples_NeverThrowsOrRaisesError()
    {
        using var engine = new AudioEngine();
        var errors = new List<string>();
        engine.ErrorOccurred += msg => errors.Add(msg);

        // Cancelling while idle with 0 samples is a clean no-op.
        engine.Cancel();
        Assert.False(engine.IsRecording);
        Assert.Empty(errors);

        // If the host has a microphone available, verify immediate Start -> Cancel with ~0 samples never reports an error.
        if (AudioEngine.ListInputDevices().Count > 1)
        {
            engine.Start("default");
            Assert.True(engine.IsRecording);
            engine.Cancel();
            Assert.False(engine.IsRecording);
            Assert.Empty(errors);
        }
    }

    [Fact]
    public void LiveCapture_StartAndStop_ProducesValid16kHzWavWhenMicrophonePresent()
    {
        if (AudioEngine.ListInputDevices().Count <= 1)
        {
            return;
        }

        using var engine = new AudioEngine();
        var errors = new List<string>();
        engine.ErrorOccurred += msg => errors.Add(msg);

        engine.Start("default");
        Assert.True(engine.IsRecording);
        Thread.Sleep(200);
        var wav = engine.Stop();

        Assert.False(engine.IsRecording);
        Assert.Empty(errors);
        Assert.True(wav.Length > 44, $"Expected captured WAV > 44 bytes, got {wav.Length}");
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal(16_000u, BitConverter.ToUInt32(wav, 24));
        Assert.Equal((ushort)1, BitConverter.ToUInt16(wav, 22));
        Assert.Equal((ushort)16, BitConverter.ToUInt16(wav, 34));
    }

    [Fact]
    public void Stop_WithZeroSamples_ThrowsMicError()
    {
        using var engine = new AudioEngine();
        var ex = Assert.Throws<TranscriptionException>(() => engine.Stop());
        Assert.Equal(FailureCode.MicError, ex.Code);
    }

    [Fact]
    public void EditSegments_CaptureSeparatelyAndReturnWavOrNullWhenEmpty()
    {
        using var engine = new AudioEngine();

        // Empty edit segment returns null.
        engine.StartEditSegment();
        Assert.True(engine.IsEditingSegment);
        Assert.Null(engine.StopEditSegment());
        Assert.False(engine.IsEditingSegment);

        // Non-empty edit segment captures only samples fed while editing is active.
        var mainChunk = new byte[640];
        var editChunk = new byte[1600];
        BitConverter.TryWriteBytes(editChunk.AsSpan(0, 2), (short)4321);

        engine.AppendCapturedPcm(mainChunk);
        engine.StartEditSegment();
        engine.AppendCapturedPcm(editChunk);
        var editWav = engine.StopEditSegment();

        Assert.NotNull(editWav);
        Assert.Equal(44 + editChunk.Length, editWav!.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(editWav, 0, 4));
        Assert.Equal(16_000u, BitConverter.ToUInt32(editWav, 24));
        Assert.Equal((short)4321, BitConverter.ToInt16(editWav, 44));

        // Subsequent StopEditSegment is empty again.
        Assert.Null(engine.StopEditSegment());

        // Cancel clears all buffered samples without throwing.
        engine.Cancel();
        Assert.False(engine.IsEditingSegment);
    }

    [Theory]
    [InlineData(FeedbackSound.Start, 0.15)]
    [InlineData(FeedbackSound.Stop, 0.21)]
    [InlineData(FeedbackSound.Success, 0.24)]
    [InlineData(FeedbackSound.Error, 0.35)]
    public void SynthesizeFeedbackPcm16_GeneratesExpectedDurationAndVolumeScaling(FeedbackSound sound, double expectedSeconds)
    {
        const int sampleRate = 44_100;
        var muted = AudioEngine.SynthesizeFeedbackPcm16(sound, 0, sampleRate);
        Assert.Empty(muted);

        var halfVol = AudioEngine.SynthesizeFeedbackPcm16(sound, 40, sampleRate);
        var fullVol = AudioEngine.SynthesizeFeedbackPcm16(sound, 100, sampleRate);

        int expectedBytes = (int)Math.Ceiling(expectedSeconds * sampleRate) * 2;
        Assert.Equal(expectedBytes, fullVol.Length);
        Assert.Equal(expectedBytes, halfVol.Length);

        int peakHalf = PeakAbs16(halfVol);
        int peakFull = PeakAbs16(fullVol);
        Assert.True(peakHalf > 0, $"Expected non-silent PCM for {sound}");
        Assert.True(peakFull > peakHalf, $"Expected volume=100 ({peakFull}) > volume=40 ({peakHalf}) for {sound}");
    }

    [Fact]
    public void EmbeddedCancelWav_DecodesAndScalesByVolume()
    {
        var rawBytes = AppConstants.ReadEmbeddedAssetBytes(AppConstants.CancelSoundResourceName);
        Assert.True(rawBytes.Length > 44, "cancelled.wav must be embedded in WavType assembly");

        var decoded = AudioEngine.DecodePcmWav(rawBytes);
        Assert.NotNull(decoded);
        Assert.Equal(44_100, decoded!.SampleRate);
        Assert.Equal((short)2, decoded.Channels);
        Assert.Equal((short)16, decoded.BitsPerSample);
        Assert.True(decoded.PcmBytes.Length > 0);

        var scaled50 = AudioEngine.ScalePcm16(decoded.PcmBytes, 50);
        var scaled100 = AudioEngine.ScalePcm16(decoded.PcmBytes, 100);
        Assert.True(PeakAbs16(scaled100) > PeakAbs16(scaled50));
        Assert.Equal(0, PeakAbs16(AudioEngine.ScalePcm16(decoded.PcmBytes, 0)));

        var cancelPcm = AudioEngine.SynthesizeFeedbackPcm16(FeedbackSound.Cancel, 60);
        Assert.Equal(decoded.PcmBytes.Length, cancelPcm.Length);
        Assert.True(PeakAbs16(cancelPcm) > 0);
    }

    private static int PeakAbs16(byte[] pcm)
    {
        int peak = 0;
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            int val = Math.Abs((int)BitConverter.ToInt16(pcm, i));
            if (val > peak) peak = val;
        }
        return peak;
    }

    #endregion

    #region ApiClient Request Building Tests

    [Fact]
    public async Task BuildProxySttRequest_SetsExpectedHeadersAndMultipartFields()
    {
        var wav = MakeDummyWav(32_000); // 1.0s
        var settings = new AppSettings
        {
            ApiKey = "wt_test_license",
            Dictionary = "Alaverde, UEFN, " + new string('x', 60) // >50 chars filtered out
        };

        using var req = ApiClient.BuildProxySttRequest(
            "https://wavtype.com/",
            "wt_test_license",
            settings,
            wav,
            "fp-sha256-abc",
            "TEST-PC");

        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://wavtype.com/api/stt", req.RequestUri!.ToString());
        Assert.Equal("Bearer wt_test_license", req.Headers.GetValues("Authorization").Single());
        Assert.Equal("fp-sha256-abc", req.Headers.GetValues("x-device-fingerprint").Single());
        Assert.Equal("TEST-PC", req.Headers.GetValues("x-device-name").Single());
        Assert.Equal("1", req.Headers.GetValues("x-audio-duration").Single());

        var multipartText = await req.Content!.ReadAsStringAsync();
        Assert.Contains("name=format", multipartText);
        Assert.Contains("name=language", multipartText);
        Assert.Contains("Alaverde", multipartText);
        Assert.Contains("UEFN", multipartText);
        Assert.DoesNotContain(new string('x', 60), multipartText);
        Assert.Contains("recording.wav", multipartText);
    }

    [Fact]
    public async Task BuildProviderSttRequest_SupportsAllByokProviders()
    {
        var wav = MakeDummyWav(1600);

        // xAI
        var xaiSettings = new AppSettings { Dictionary = "WavType, Rust" };
        using (var req = ApiClient.BuildProviderSttRequest("xai", "xai-key", xaiSettings, wav))
        {
            Assert.Equal("https://api.x.ai/v1/stt", req.RequestUri!.ToString());
            Assert.Equal("Bearer xai-key", req.Headers.GetValues("Authorization").Single());
            var body = await req.Content!.ReadAsStringAsync();
            Assert.Contains("name=keyterm", body);
            Assert.Contains("WavType", body);
        }

        // OpenAI
        var openaiSettings = new AppSettings { CustomModel = "gpt-4o-transcribe", Dictionary = "UEFN" };
        using (var req = ApiClient.BuildProviderSttRequest("openai", "sk-openai", openaiSettings, wav))
        {
            Assert.Equal("https://api.openai.com/v1/audio/transcriptions", req.RequestUri!.ToString());
            Assert.Equal("Bearer sk-openai", req.Headers.GetValues("Authorization").Single());
            var body = await req.Content!.ReadAsStringAsync();
            Assert.Contains("gpt-4o-transcribe", body);
            Assert.Contains("name=prompt", body);
            Assert.Contains("UEFN", body);
        }

        // Gemini
        var geminiSettings = new AppSettings { CustomModel = "", Dictionary = "Alaverde" };
        using (var req = ApiClient.BuildProviderSttRequest("gemini", "gem-key", geminiSettings, wav))
        {
            Assert.Equal(
                "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent?key=gem-key",
                req.RequestUri!.ToString());
            var body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var parts = doc.RootElement.GetProperty("contents")[0].GetProperty("parts");
            Assert.Equal("audio/wav", parts[0].GetProperty("inlineData").GetProperty("mimeType").GetString());
            Assert.Equal(Convert.ToBase64String(wav), parts[0].GetProperty("inlineData").GetProperty("data").GetString());
            Assert.Contains("Alaverde", parts[1].GetProperty("text").GetString());
        }

        // OpenRouter
        var orSettings = new AppSettings { CustomModel = "" };
        using (var req = ApiClient.BuildProviderSttRequest("openrouter", "or-key", orSettings, wav))
        {
            Assert.Equal("https://openrouter.ai/api/v1/audio/transcriptions", req.RequestUri!.ToString());
            Assert.Equal("Bearer or-key", req.Headers.GetValues("Authorization").Single());
            var body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("openai/whisper-large-v3", doc.RootElement.GetProperty("model").GetString());
            Assert.Equal("wav", doc.RootElement.GetProperty("input_audio").GetProperty("format").GetString());
        }

        // Azure (short region expands to cognitive services URL)
        var azureSettings = new AppSettings { CustomEndpoint = "westus2", CustomModel = "" };
        using (var req = ApiClient.BuildProviderSttRequest("azure", "az-sub-key", azureSettings, wav))
        {
            Assert.Equal(
                "https://westus2.api.cognitive.microsoft.com/speechtotext/transcriptions:transcribe?api-version=2025-10-15",
                req.RequestUri!.ToString());
            Assert.Equal("az-sub-key", req.Headers.GetValues("Ocp-Apim-Subscription-Key").Single());
            var body = await req.Content!.ReadAsStringAsync();
            Assert.Contains("mai-transcribe-1.5", body);
            Assert.Contains("name=audio", body);
        }

        // Azure (explicit full URL preserved)
        var azureCustomUrl = new AppSettings { CustomEndpoint = "https://custom.azure.example/transcribe" };
        using (var req = ApiClient.BuildProviderSttRequest("azure", "az-sub-key", azureCustomUrl, wav))
        {
            Assert.Equal("https://custom.azure.example/transcribe", req.RequestUri!.ToString());
        }

        // ElevenLabs
        var elevenSettings = new AppSettings { CustomModel = "" };
        using (var req = ApiClient.BuildProviderSttRequest("elevenlabs", "el-key", elevenSettings, wav))
        {
            Assert.Equal("https://api.elevenlabs.io/v1/speech-to-text", req.RequestUri!.ToString());
            Assert.Equal("el-key", req.Headers.GetValues("xi-api-key").Single());
            var body = await req.Content!.ReadAsStringAsync();
            Assert.Contains("scribe_v1", body);
        }

        // Custom
        var customSettings = new AppSettings
        {
            CustomEndpoint = "https://local-whisper.example/v1/audio/transcriptions",
            CustomModel = "whisper-large-v3-turbo",
            Dictionary = "WavType"
        };
        using (var req = ApiClient.BuildProviderSttRequest("custom", "custom-tok", customSettings, wav))
        {
            Assert.Equal("https://local-whisper.example/v1/audio/transcriptions", req.RequestUri!.ToString());
            Assert.Equal("Bearer custom-tok", req.Headers.GetValues("Authorization").Single());
            var body = await req.Content!.ReadAsStringAsync();
            Assert.Contains("whisper-large-v3-turbo", body);
            Assert.Contains("WavType", body);
        }
    }

    #endregion

    #region Response Parsing & HTTP Classification Tests

    [Fact]
    public void ParseProviderResponse_HandlesGeminiAzureAndStandardSchemas()
    {
        var geminiJson = """
        {
          "candidates": [
            {
              "content": {
                "parts": [{ "text": "Hello from Gemini" }]
              }
            }
          ]
        }
        """;
        Assert.Equal("Hello from Gemini", ApiClient.ParseProviderResponse("gemini", geminiJson));

        var azureCombinedJson = """
        {
          "combinedPhrases": [
            { "text": "First sentence." },
            { "text": "Second sentence." }
          ]
        }
        """;
        Assert.Equal("First sentence. Second sentence.", ApiClient.ParseProviderResponse("azure", azureCombinedJson));

        var azurePhrasesFallbackJson = """
        {
          "phrases": [
            { "text": "Fallback" },
            { "text": "phrase" }
          ]
        }
        """;
        Assert.Equal("Fallback phrase", ApiClient.ParseProviderResponse("azure", azurePhrasesFallbackJson));

        Assert.Equal("Hello OpenAI", ApiClient.ParseProviderResponse("openai", """{"text":"Hello OpenAI"}"""));
        Assert.Equal("Hello xAI", ApiClient.ParseProviderResponse("xai", """{"text":"Hello xAI"}"""));
        Assert.Equal(string.Empty, ApiClient.ParseProviderResponse("gemini", """{"candidates":[]}"""));
    }

    [Fact]
    public void ClassifyHttpFailure_MatchesMainJsFailureCodes()
    {
        Assert.Equal(
            FailureCode.InvalidKey,
            ApiClient.ClassifyHttpFailure(HttpStatusCode.Unauthorized, "{}", useDirectKey: false, "xai").Code);

        Assert.Equal(
            FailureCode.ProviderAuth,
            ApiClient.ClassifyHttpFailure(HttpStatusCode.Unauthorized, "{}", useDirectKey: true, "openai").Code);

        Assert.Equal(
            FailureCode.DeviceLimitExceeded,
            ApiClient.ClassifyHttpFailure(HttpStatusCode.Forbidden, """{"code":"DEVICE_LIMIT_EXCEEDED"}""", useDirectKey: false, "xai").Code);

        Assert.Equal(
            FailureCode.UsageLimit,
            ApiClient.ClassifyHttpFailure(HttpStatusCode.Forbidden, """{"error":"Monthly usage limit reached"}""", useDirectKey: false, "xai").Code);

        Assert.Equal(
            FailureCode.ProviderAuth,
            ApiClient.ClassifyHttpFailure(HttpStatusCode.Forbidden, """{"error":"Forbidden"}""", useDirectKey: true, "elevenlabs").Code);

        Assert.Equal(
            FailureCode.RateLimit,
            ApiClient.ClassifyHttpFailure((HttpStatusCode)429, "slow down", useDirectKey: false, "xai").Code);

        var proxy502 = ApiClient.ClassifyHttpFailure(HttpStatusCode.BadGateway, "upstream fail", useDirectKey: false, "xai");
        Assert.Equal(FailureCode.ServerError, proxy502.Code);
        Assert.Equal("WavType 502", proxy502.Detail);

        var byok503 = ApiClient.ClassifyHttpFailure(HttpStatusCode.ServiceUnavailable, "overloaded", useDirectKey: true, "openai");
        Assert.Equal(FailureCode.ServerError, byok503.Code);
        Assert.Equal("openai 503", byok503.Detail);

        var badReq = ApiClient.ClassifyHttpFailure(HttpStatusCode.BadRequest, """{"error":{"message":"Invalid audio format"}}""", useDirectKey: true, "openai");
        Assert.Equal(FailureCode.Unknown, badReq.Code);
        Assert.Equal("Invalid audio format", badReq.Detail);
    }

    #endregion

    #region Async Client Flow Tests (Mocked HTTP)

    [Fact]
    public async Task CheckLicenseStatusAsync_ClassifiesValidInvalidDeviceLimitAndServerErrors()
    {
        using var client = CreateMockClient(req =>
        {
            var auth = req.Headers.GetValues("Authorization").Single();
            return auth switch
            {
                "Bearer valid-pro" => JsonResponse(HttpStatusCode.OK, """{"tier":"pro"}"""),
                "Bearer dev-limit" => JsonResponse(HttpStatusCode.Forbidden, """{"code":"DEVICE_LIMIT_EXCEEDED"}"""),
                "Bearer bad-key" => JsonResponse(HttpStatusCode.Unauthorized, """{"error":"invalid"}"""),
                _ => JsonResponse(HttpStatusCode.BadGateway, "gateway error")
            };
        });

        var empty = await client.CheckLicenseStatusAsync("", cachedIsPro: true);
        Assert.False(empty.IsValid);
        Assert.Equal("free", empty.Tier);
        Assert.Null(empty.Error);

        var valid = await client.CheckLicenseStatusAsync("valid-pro", cachedIsPro: false);
        Assert.True(valid.IsValid);
        Assert.Equal("pro", valid.Tier);
        Assert.Null(valid.Error);

        var devLimit = await client.CheckLicenseStatusAsync("dev-limit", cachedIsPro: true);
        Assert.False(devLimit.IsValid);
        Assert.Equal(FailureCode.DeviceLimitExceeded, devLimit.Error);

        var invalid = await client.CheckLicenseStatusAsync("bad-key", cachedIsPro: true);
        Assert.False(invalid.IsValid);
        Assert.Equal(FailureCode.InvalidKey, invalid.Error);

        // 5xx preserves cached Pro tier
        var serverErr = await client.CheckLicenseStatusAsync("server-502", cachedIsPro: true);
        Assert.True(serverErr.IsValid);
        Assert.Equal("pro", serverErr.Tier);
        Assert.Null(serverErr.Error);
    }

    [Fact]
    public async Task TranscribeAsync_HandlesNoKey_NoSpeech_Cancellation_Offline_AndProxyFallback()
    {
        var wav = MakeDummyWav();

        // 1. Missing license key without BYOK throws NoKey
        using (var client = CreateMockClient(_ => JsonResponse(HttpStatusCode.OK, """{"text":"never"}""")))
        {
            var ex = await Assert.ThrowsAsync<TranscriptionException>(() =>
                client.TranscribeAsync(wav, new AppSettings()));
            Assert.Equal(FailureCode.NoKey, ex.Code);
        }

        // 2. Empty transcription throws NoSpeech
        using (var client = CreateMockClient(_ => JsonResponse(HttpStatusCode.OK, """{"text":"   "}""")))
        {
            var ex = await Assert.ThrowsAsync<TranscriptionException>(() =>
                client.TranscribeAsync(wav, new AppSettings { ApiKey = "wt_key" }));
            Assert.Equal(FailureCode.NoSpeech, ex.Code);
        }

        // 3. User cancellation throws OperationCanceledException immediately (NOT TranscriptionException!)
        using (var client = CreateMockClient(async (_, ct) =>
        {
            await Task.Delay(5_000, ct);
            return JsonResponse(HttpStatusCode.OK, """{"text":"too late"}""");
        }))
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                client.TranscribeAsync(wav, new AppSettings { ApiKey = "wt_key", RequestTimeout = 15 }, ct: cts.Token));
        }

        // 3b. Request timeout (user CT not cancelled) throws Timeout failure
        using (var client = CreateMockClient(async (_, ct) =>
        {
            await Task.Delay(5_000, ct);
            return JsonResponse(HttpStatusCode.OK, """{"text":"too slow"}""");
        }))
        {
            var ex = await Assert.ThrowsAsync<TranscriptionException>(() =>
                client.TranscribeAsync(wav, new AppSettings { ApiKey = "wt_key", RequestTimeout = 1 }));
            Assert.Equal(FailureCode.Timeout, ex.Code);
        }

        // 4. Network error throws Offline
        using (var client = CreateMockClient((_, _) => throw new HttpRequestException("DNS failure")))
        {
            var ex = await Assert.ThrowsAsync<TranscriptionException>(() =>
                client.TranscribeAsync(wav, new AppSettings { ApiKey = "wt_key" }));
            Assert.Equal(FailureCode.Offline, ex.Code);
        }

        // 5. Proxy 502 with CustomApiKey falls back directly to xAI and calls onFallbackProVerified
        int callCount = 0;
        bool proVerified = false;
        using (var client = CreateMockClient(req =>
        {
            callCount++;
            if (req.RequestUri!.Host == "wavtype.com")
            {
                return JsonResponse(HttpStatusCode.BadGateway, "proxy down");
            }
            Assert.Equal("https://api.x.ai/v1/stt", req.RequestUri.ToString());
            return JsonResponse(HttpStatusCode.OK, """{"text":"Recovered via direct xAI"}""");
        }))
        {
            var settings = new AppSettings
            {
                ApiKey = "wt_key",
                ApiProvider = "none",
                CustomApiKey = "xai-backup-key"
            };
            var text = await client.TranscribeAsync(
                wav,
                settings,
                onFallbackProVerified: () => proVerified = true);

            Assert.Equal("Recovered via direct xAI", text);
            Assert.Equal(2, callCount);
            Assert.True(proVerified);
        }
    }

    [Fact]
    public async Task RefineAndEditingCommands_WorkAcrossProxyAndDirectProviders()
    {
        var seenBodies = new List<string>();
        var seenUrls = new List<string>();

        using var client = CreateMockClient(async (req, ct) =>
        {
            seenUrls.Add(req.RequestUri!.ToString());
            var reqBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : string.Empty;
            seenBodies.Add(reqBody);

            if (req.RequestUri.AbsolutePath.EndsWith("/stt", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"text":"make it uppercase"}""");
            }
            if (req.RequestUri.AbsolutePath.EndsWith("/api/refine", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"text":"Refined via proxy."}""");
            }
            return JsonResponse(HttpStatusCode.OK, """{"choices":[{"message":{"content":"HELLO WORLD"}}]}""");
        });

        // 1. Proxy refinement
        var proxySettings = new AppSettings
        {
            ApiKey = "wt_key",
            LlmProvider = "none",
            LlmPrompt = "Always end with a period."
        };
        var refinedProxy = await client.RefineTranscriptionAsync("hello world", "Code.exe", "Code.exe", proxySettings);
        Assert.Equal("Refined via proxy.", refinedProxy);
        Assert.Contains("Always end with a period.", seenBodies.Last());

        // 2. Direct Cerebras refinement
        var cerebrasSettings = new AppSettings
        {
            LlmProvider = "cerebras",
            LlmApiKey = "csk-test",
            LlmModel = ""
        };
        var refinedDirect = await client.RefineTranscriptionAsync("hello world", "wt.exe", "wt.exe", cerebrasSettings);
        Assert.Equal("HELLO WORLD", refinedDirect);
        Assert.Equal("https://api.cerebras.ai/v1/chat/completions", seenUrls.Last());
        Assert.Contains("gpt-oss-120b", seenBodies.Last());
        Assert.Contains("reasoning_effort", seenBodies.Last());

        // 3. Shift-hold spoken editing commands (STT edit buffer -> LLM edit)
        var editSettings = new AppSettings
        {
            ApiKey = "wt_key",
            ApiProvider = "xai",
            CustomApiKey = "xai-direct",
            LlmProvider = "openai",
            LlmApiKey = "sk-openai",
            LlmModel = "gpt-4o-mini"
        };
        var edited = await client.ApplyEditingCommandsAsync("hello world", new[] { MakeDummyWav() }, editSettings);
        Assert.Equal("HELLO WORLD", edited);
        Assert.Contains("https://api.x.ai/v1/stt", seenUrls);
        Assert.Equal("https://api.openai.com/v1/chat/completions", seenUrls.Last());
        Assert.Contains("make it uppercase", seenBodies.Last());
    }

    [Fact]
    public async Task LogDirectTranscriptionAsync_SendsPayloadOnlyWhenLicenseKeyPresent()
    {
        var requests = new List<(string Url, string Body, string Auth)>();
        using var client = CreateMockClient(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            requests.Add((req.RequestUri!.ToString(), body, req.Headers.GetValues("Authorization").Single()));
            return JsonResponse(HttpStatusCode.OK, """{"ok":true}""");
        });

        // No license key -> no HTTP request
        await client.LogDirectTranscriptionAsync("hello", 2.5, new AppSettings { ApiKey = "" });
        Assert.Empty(requests);

        // With license key -> POST /api/log-transcription
        await client.LogDirectTranscriptionAsync("  hello world  ", 2.5, new AppSettings { ApiKey = "wt_lic_123" });
        Assert.Single(requests);
        Assert.Equal("https://wavtype.com/api/log-transcription", requests[0].Url);
        Assert.Equal("Bearer wt_lic_123", requests[0].Auth);
        using var doc = JsonDocument.Parse(requests[0].Body);
        Assert.Equal("hello world", doc.RootElement.GetProperty("text").GetString());
        Assert.Equal(2.5, doc.RootElement.GetProperty("duration").GetDouble(), precision: 6);
    }

    private static ApiClient CreateMockClient(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
        CreateMockClient((req, _) => Task.FromResult(handler(req)));

    private static ApiClient CreateMockClient(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        var http = new HttpClient(new StubHttpMessageHandler(handler))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        return new ApiClient(
            http,
            ownsHttpClient: true,
            websiteUrlProvider: () => "https://wavtype.com",
            deviceFingerprintProvider: () => "test-fingerprint",
            deviceNameProvider: () => "TEST-HOST");
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }

    #endregion
}
