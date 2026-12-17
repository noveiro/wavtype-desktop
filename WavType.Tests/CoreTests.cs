using System;
using System.IO;
using System.Text.Json;
using Xunit;

namespace WavType.Tests;

public sealed class CoreTests
{
    private const string RealElectronSettingsFixture = """
    {
      "apiKey": "wt_example_key_123456",
      "customApiKey": "",
      "apiProvider": "none",
      "customEndpoint": "",
      "customModel": "",
      "isPro": true,
      "openAtLogin": false,
      "hotkey": "Up",
      "cancelHotkey": "Down",
      "enabled": true,
      "autoPaste": false,
      "volume": 60,
      "requestTimeout": 15,
      "windowWidth": 1026,
      "windowHeight": 841,
      "zoomFactor": 1,
      "saveLogsLocally": false,
      "localLogsPath": "",
      "saveAudioLog": true,
      "saveTextLog": true,
      "refineWithLLM": false,
      "llmProvider": "none",
      "llmApiKey": "",
      "llmEndpoint": "",
      "llmModel": "grok-build-0.1",
      "llmPrompt": "",
      "editHotkey": "Shift",
      "customXaiKey": "",
      "dictionary": "Alaverde, UEFN",
      "selectedDeviceId": "default",
      "unknownFutureKey": { "nested": 42 }
    }
    """;

    [Fact]
    public void ConfigService_ParsesElectronSchemaAndPreservesUnknownFields()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wavtype_cfg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var path = Path.Combine(tempDir, "settings.json");
            File.WriteAllText(path, RealElectronSettingsFixture);

            var loaded = ConfigService.LoadFrom(path);
            Assert.Equal("wt_example_key_123456", loaded.ApiKey);
            Assert.False(loaded.HasWritingProvider);
            Assert.False(loaded.OpenAtLogin);
            Assert.Equal("Up", loaded.Hotkey);
            Assert.Equal("Down", loaded.CancelHotkey);
            Assert.Equal("Shift", loaded.EditHotkey);
            Assert.False(loaded.AutoPaste);
            Assert.False(loaded.RefineWithLLM);
            Assert.Equal("Alaverde, UEFN", loaded.Dictionary);
            Assert.Equal(new[] { "Alaverde", "UEFN" }, loaded.GetDictionaryTerms());
            Assert.Equal("default", loaded.SelectedDeviceId);
            Assert.True(loaded.IsDefaultDevice);
            Assert.False(loaded.IsByok);

            var roundTripPath = Path.Combine(tempDir, "settings_saved.json");
            ConfigService.SaveTo(roundTripPath, loaded);

            using var doc = JsonDocument.Parse(File.ReadAllText(roundTripPath));
            Assert.False(doc.RootElement.GetProperty("refineWithLLM").GetBoolean());
            Assert.Equal("Up", doc.RootElement.GetProperty("hotkey").GetString());
            Assert.Equal(42, doc.RootElement.GetProperty("unknownFutureKey").GetProperty("nested").GetInt32());
            Assert.Equal("", doc.RootElement.GetProperty("customXaiKey").GetString());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ConfigService_AppliesLegacyMigrations()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wavtype_mig_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var path = Path.Combine(tempDir, "settings.json");
            File.WriteAllText(path, """
            {
              "apiKey": "sk-or-legacy-token",
              "requestTimeout": 8,
              "customXaiKey": "xai-my-direct-key"
            }
            """);

            var loaded = ConfigService.LoadFrom(path);
            Assert.Equal(string.Empty, loaded.ApiKey);
            Assert.Equal(15, loaded.RequestTimeout);
            Assert.Equal("xai-my-direct-key", loaded.CustomApiKey);
            Assert.Equal("xai", loaded.ApiProvider);
            Assert.True(loaded.IsByok);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Failures_MatchElectronLabelsActionsAndDetailFormatting()
    {
        var noKey = Failures.FromCode(FailureCode.NoKey);
        Assert.Equal("KEY REQUIRED", noKey.Label);
        Assert.Equal(FailureActions.Settings, noKey.Action);
        Assert.True(noKey.IsActionable);

        var devLimit = Failures.FromCode(FailureCode.DeviceLimitExceeded);
        Assert.Equal("DEVICE LIMIT", devLimit.Label);
        Assert.Equal(FailureActions.Account, devLimit.Action);

        var serverErr = Failures.FromCode(FailureCode.ServerError, "WavType 502");
        Assert.EndsWith("(WavType 502)", serverErr.Message);
        Assert.False(serverErr.IsActionable);

        var unknown = Failures.FromCode(FailureCode.Unknown, "custom reason");
        Assert.Equal("custom reason", unknown.Message);
    }

    [Fact]
    public void LogService_SavesLocalAudioAndTextLogs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wavtype_logs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new AppSettings
            {
                SaveLogsLocally = true,
                SaveAudioLog = true,
                SaveTextLog = true,
                LocalLogsPath = tempDir
            };

            var audioPath = LogService.SaveLocalAudioLog(settings, "RIFFtest"u8.ToArray(), DateTime.Now);
            Assert.NotNull(audioPath);
            Assert.True(File.Exists(audioPath));

            var textPath = LogService.SaveLocalTextLog(settings, "Hello WavType");
            Assert.NotNull(textPath);
            Assert.True(File.Exists(textPath));
            Assert.Contains("Hello WavType", File.ReadAllText(textPath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void EmbeddedAssets_AreBundledInAssembly()
    {
        var logo = AppConstants.ReadEmbeddedAssetBytes(AppConstants.LogoResourceName);
        var cancelWav = AppConstants.ReadEmbeddedAssetBytes(AppConstants.CancelSoundResourceName);

        Assert.True(logo.Length > 100, "wavtypelogo.png should be embedded");
        Assert.True(cancelWav.Length > 44, "cancelled.wav should be embedded");
        Assert.Equal((byte)'R', cancelWav[0]);
        Assert.Equal((byte)'I', cancelWav[1]);
        Assert.Equal((byte)'F', cancelWav[2]);
        Assert.Equal((byte)'F', cancelWav[3]);
    }

    [Fact]
    public void Program_ParseCliArgs_HandlesAllModes()
    {
        var def = Program.ParseCliArgs(Array.Empty<string>());
        Assert.Equal(Program.CliMode.Daemon, def.Mode);
        Assert.False(def.Hidden);

        var hidden = Program.ParseCliArgs(new[] { "--hidden" });
        Assert.Equal(Program.CliMode.Daemon, hidden.Mode);
        Assert.True(hidden.Hidden);

        var settings = Program.ParseCliArgs(new[] { "--settings", "--page", "account" });
        Assert.Equal(Program.CliMode.Settings, settings.Mode);
        Assert.Equal("account", settings.Page);

        var shot = Program.ParseCliArgs(new[] { "--screenshot-settings", "account", "C:\\out.png" });
        Assert.Equal(Program.CliMode.Settings, shot.Mode);
        Assert.Equal("account", shot.Page);
        Assert.Equal("C:\\out.png", shot.OutputPath);

        var demo = Program.ParseCliArgs(new[] { "--demo-pill", "editing" });
        Assert.Equal(Program.CliMode.DemoPill, demo.Mode);
        Assert.Equal("editing", demo.PillStateArg);

        var render = Program.ParseCliArgs(new[] { "--render-pill", "failed:no_key", "C:\\pill.png" });
        Assert.Equal(Program.CliMode.RenderPill, render.Mode);
        Assert.Equal("failed:no_key", render.PillStateArg);
        Assert.Equal("C:\\pill.png", render.OutputPath);

        var quit = Program.ParseCliArgs(new[] { "--quit" });
        Assert.Equal(Program.CliMode.QuitDaemon, quit.Mode);
    }

    [Fact]
    public void Program_ParsePillState_MapsAllStates()
    {
        Assert.Equal(PillMode.Listening, Program.ParsePillState("listening").Mode);
        Assert.Equal(PillMode.Editing, Program.ParsePillState("editing").Mode);
        Assert.Equal(PillMode.Transcribing, Program.ParsePillState("transcribing").Mode);
        Assert.Equal(PillMode.ProcessingEdit, Program.ParsePillState("processing-edit").Mode);

        var failed = Program.ParsePillState("failed:no_key");
        Assert.Equal(PillMode.Failed, failed.Mode);
        Assert.Equal("KEY REQUIRED", failed.FailureLabel);
        Assert.True(failed.Actionable);
    }
}
