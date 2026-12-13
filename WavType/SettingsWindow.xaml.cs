using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

using WpfApplication = System.Windows.Application;
using WpfBrush = System.Windows.Media.Brush;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfKey = System.Windows.Input.Key;
using WpfMessageBox = System.Windows.MessageBox;
using WpfSolidColorBrush = System.Windows.Media.SolidColorBrush;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace WavType;

public partial class SettingsWindow : Window
{
    private sealed record ProviderOption(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record DeviceOption(AudioDeviceInfo Device)
    {
        public string Id => Device.Id;
        public string Name => Device.Name;
        public bool IsDefault => Device.IsDefault;
        public override string ToString() => Device.Name;
    }

    private sealed record PageMeta(string Id, string Title, string Description, WpfButton NavButton);
    private sealed record SearchablePanel(string PageId, Border Panel, string SearchText);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private static readonly ProviderOption[] TranscriptionProviders =
    {
        new("none", "WavType"),
        new("openrouter", "OpenRouter"),
        new("elevenlabs", "ElevenLabs"),
        new("azure", "Microsoft MAI Transcribe 1.5"),
        new("openai", "OpenAI Whisper"),
        new("xai", "xAI"),
        new("gemini", "Gemini"),
        new("custom", "Custom (OpenAI-Compatible)")
    };

    private static readonly ProviderOption[] WritingProviders =
    {
        new("none", "WavType"),
        new("openrouter", "OpenRouter"),
        new("openai", "OpenAI"),
        new("xai", "xAI (Grok)"),
        new("cerebras", "Cerebras"),
        new("custom", "Custom (OpenAI-Compatible)")
    };

    private readonly string _initialPage;
    private readonly string? _screenshotPath;
    private readonly bool _isScreenshotMode;

    private readonly DispatcherTimer _saveDebounceTimer;
    private readonly DispatcherTimer _saveIdleTimer;
    private readonly DispatcherTimer _keySavedConfirmTimer;
    private readonly DispatcherTimer _statusPollTimer;

    private readonly Dictionary<string, PageMeta> _pages = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SearchablePanel> _searchablePanels = new();
    private readonly List<string> _dictTerms = new();

    private AppSettings _settings = new();
    private List<DeviceOption> _audioDevices = new();
    private string _currentPage = "general";
    private string _lastSavedApiKey = string.Empty;
    private int _loadedWindowWidth = 960;
    private int _loadedWindowHeight = 740;
    private bool _isLoading = true;
    private bool _isDarkTheme;
    private bool _hotkeysSuspended;
    private bool _hasPendingSave;
    private bool _daemonIsPro;
    private FailureInfo? _activeLicenseProblem;
    private WpfTextBox? _capturingBox;

    public SettingsWindow(string? initialPage = null, string? screenshotPath = null)
    {
        _initialPage = NormalizePageId(initialPage);
        _screenshotPath = string.IsNullOrWhiteSpace(screenshotPath) ? null : screenshotPath.Trim();
        _isScreenshotMode = _screenshotPath is not null;

        InitializeComponent();

        Title = IpcBridge.SettingsWindowTitle;
        SidebarVersionText.Text = $"v{AppConstants.AppVersion}";
        AboutVersionText.Text = $"Version {AppConstants.AppVersion} · Native Windows";
        AboutRuntimeInfoText.Text = $"{AppConstants.AppName} {AppConstants.AppVersion} — Native Windows Desktop";

        _saveDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _saveDebounceTimer.Tick += (_, _) => FlushSave();

        _saveIdleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2400) };
        _saveIdleTimer.Tick += (_, _) =>
        {
            _saveIdleTimer.Stop();
            SetSaveState("idle");
        };

        _keySavedConfirmTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2200) };
        _keySavedConfirmTimer.Tick += (_, _) =>
        {
            _keySavedConfirmTimer.Stop();
            KeySavedConfirmText.Visibility = Visibility.Collapsed;
        };

        _statusPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _statusPollTimer.Tick += (_, _) => RefreshDaemonStatus();

        InitializePages();
        InitializeStaticDropdowns();
        LoadEmbeddedBranding();

        _isDarkTheme = DetectSystemDarkTheme();
        ApplyTheme(_isDarkTheme);

        LoadSettingsIntoUi();
        RefreshDaemonStatus();
        ShowPage(_initialPage);

        if (_isScreenshotMode)
        {
            ShowActivated = false;
            ContentRendered += OnContentRenderedForScreenshot;
        }
        else
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _statusPollTimer.Start();
        }
    }

    public static int RunSettingsApp(string? initialPage = null, string? screenshotPath = null)
    {
        if (WpfApplication.Current is { } existingApp)
        {
            var win = new SettingsWindow(initialPage, screenshotPath);
            win.ShowDialog();
            return 0;
        }

        var app = new WpfApplication
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose
        };
        var window = new SettingsWindow(initialPage, screenshotPath);
        return app.Run(window);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyDwmTitleBarTheme(_isDarkTheme);
    }

    // ==================== INITIALIZATION ====================

    private void InitializePages()
    {
        _pages["general"] = new PageMeta("general", "General", "Make WavType feel at home in your workflow.", NavGeneral);
        _pages["audio"] = new PageMeta("audio", "Microphone & audio", "Choose what WavType hears, and how it sounds.", NavAudio);
        _pages["shortcuts"] = new PageMeta("shortcuts", "Keyboard shortcuts", "A few keys to keep your hands in the flow.", NavShortcuts);
        _pages["writing"] = new PageMeta("writing", "Writing", "Fine-tune your words without changing your voice.", NavWriting);
        _pages["storage"] = new PageMeta("storage", "Local storage", "Choose whether to keep a copy of your dictations.", NavStorage);
        _pages["account"] = new PageMeta("account", "Account & providers", "Connect your WavType license or use your own provider.", NavAccount);
        _pages["about"] = new PageMeta("about", "About WavType", "A quieter way to get your thoughts down.", NavAbout);

        NavGeneral.CommandParameter = "general";
        NavAudio.CommandParameter = "audio";
        NavShortcuts.CommandParameter = "shortcuts";
        NavWriting.CommandParameter = "writing";
        NavStorage.CommandParameter = "storage";
        NavAccount.CommandParameter = "account";
        NavAbout.CommandParameter = "about";

        _searchablePanels.Add(new SearchablePanel(
            "general",
            PanelGeneral,
            "general voice typing keyboard shortcut dictation paste automatically active app pointer open at login startup launch"));
        _searchablePanels.Add(new SearchablePanel(
            "audio",
            PanelAudio,
            "microphone audio preferences input device default system microphone feedback volume response timeout sound"));
        _searchablePanels.Add(new SearchablePanel(
            "shortcuts",
            PanelShortcuts,
            "keyboard shortcuts recording start stop cancel hold to edit hotkey keybinding shift"));
        _searchablePanels.Add(new SearchablePanel(
            "writing",
            PanelWritingLlm,
            "writing ai refinement punctuation formatting llm provider wavtype openrouter openai xai grok cerebras custom api key endpoint url model identifier custom instructions prompt"));
        _searchablePanels.Add(new SearchablePanel(
            "writing",
            PanelWritingDict,
            "writing personal dictionary names phrases specialist terms vocabulary words"));
        _searchablePanels.Add(new SearchablePanel(
            "storage",
            PanelStorage,
            "local storage save dictations locally audio logs wav text logs txt folder destination browse open"));
        _searchablePanels.Add(new SearchablePanel(
            "account",
            PanelAccount,
            "account providers license key transcription pro byok free wavtype openrouter elevenlabs microsoft mai transcribe azure openai whisper xai gemini custom direct api key endpoint url model"));
        _searchablePanels.Add(new SearchablePanel(
            "about",
            PanelAbout,
            "about wavtype application version native windows reset all settings defaults restore"));
    }

    private void InitializeStaticDropdowns()
    {
        ApiProviderCombo.ItemsSource = TranscriptionProviders;
        LlmProviderCombo.ItemsSource = WritingProviders;
    }

    private void LoadEmbeddedBranding()
    {
        try
        {
            using var stream = AppConstants.OpenEmbeddedAsset(AppConstants.LogoResourceName);
            if (stream is null) return;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.Freeze();

            SidebarLogoImage.Source = bmp;
            AboutLogoImage.Source = bmp;
            Icon = bmp;
        }
        catch (Exception ex)
        {
            LogService.Log($"[SETTINGS] Failed to load embedded logo: {ex.Message}");
        }
    }

    private static string NormalizePageId(string? page)
    {
        if (string.IsNullOrWhiteSpace(page)) return "general";
        return page.Trim().ToLowerInvariant() switch
        {
            "general" => "general",
            "audio" or "mic" or "microphone" => "audio",
            "shortcuts" or "shortcut" or "hotkeys" or "hotkey" or "keyboard" => "shortcuts",
            "writing" or "llm" or "dictionary" or "ai" => "writing",
            "storage" or "local-storage" or "localstorage" or "logs" => "storage",
            "account" or "providers" or "license" or "api" => "account",
            "about" => "about",
            _ => "general"
        };
    }

    // ==================== THEME DETECTION & STYLING ====================

    private static bool DetectSystemDarkTheme()
    {
        var envTheme = Environment.GetEnvironmentVariable("WAVTYPE_THEME");
        if (!string.IsNullOrWhiteSpace(envTheme))
        {
            if (envTheme.Equals("dark", StringComparison.OrdinalIgnoreCase)) return true;
            if (envTheme.Equals("light", StringComparison.OrdinalIgnoreCase)) return false;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            if (val is int dword)
            {
                return dword == 0;
            }
        }
        catch
        {
            // Fall back to dark theme when registry cannot be queried.
        }

        return true;
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
        {
            Dispatcher.BeginInvoke(() =>
            {
                var nextDark = DetectSystemDarkTheme();
                if (nextDark != _isDarkTheme)
                {
                    _isDarkTheme = nextDark;
                    ApplyTheme(_isDarkTheme);
                    ApplyDwmTitleBarTheme(_isDarkTheme);
                }
            });
        }
    }

    private void ApplyTheme(bool dark)
    {
        if (dark)
        {
            SetBrush("BgBrush", "#FF202123");
            SetBrush("SidebarBgBrush", "#FF191A1D");
            SetBrush("MainBgBrush", "#FF1D1E21");
            SetBrush("PanelBgBrush", "#FF25262A");
            SetBrush("PanelBorderBrush", "#18FFFFFF");
            SetBrush("TextPrimaryBrush", "#FFECECEF");
            SetBrush("TextSecondaryBrush", "#FFA1A2AB");
            SetBrush("InputBgBrush", "#FF2A2B30");
            SetBrush("InputBorderBrush", "#24FFFFFF");
            SetBrush("AccentBrush", "#FFE3E4E8");
            SetBrush("AccentHoverBrush", "#FFFFFFFF");
            SetBrush("AccentLightBrush", "#12FFFFFF");
            SetBrush("SelectionBrush", "#18FFFFFF");
            SetBrush("SelectionBorderBrush", "#16FFFFFF");
            SetBrush("DangerBrush", "#FFFF858C");
            SetBrush("DangerBgBrush", "#1CFF5560");
            SetBrush("FocusBrush", "#FF89BFFF");
            SetBrush("ToggleThumbBrush", "#FF25262A");
            SetBrush("ToggleThumbOffBrush", "#FFECECEF");
            SetBrush("TrackBrush", "#FF4D4E55");
            SetBrush("SuccessBrush", "#FF83C9A7");
            SetBrush("ProcessingBrush", "#FFCA9844");
            SetBrush("PopupBgBrush", "#FF2B2C32");
            SetBrush("KbdBgBrush", "#FF2B2C32");
            SetBrush("ScrollThumbBrush", "#44A1A2AB");
        }
        else
        {
            SetBrush("BgBrush", "#FFF7F7F8");
            SetBrush("SidebarBgBrush", "#FFEFEFF2");
            SetBrush("MainBgBrush", "#FFFAFAFB");
            SetBrush("PanelBgBrush", "#FFFFFFFF");
            SetBrush("PanelBorderBrush", "#18171A1F");
            SetBrush("TextPrimaryBrush", "#FF242529");
            SetBrush("TextSecondaryBrush", "#FF6C6E76");
            SetBrush("InputBgBrush", "#FFFFFFFF");
            SetBrush("InputBorderBrush", "#26171A1F");
            SetBrush("AccentBrush", "#FF323438");
            SetBrush("AccentHoverBrush", "#FF121316");
            SetBrush("AccentLightBrush", "#0F202328");
            SetBrush("SelectionBrush", "#FFFFFFFF");
            SetBrush("SelectionBorderBrush", "#18171A1F");
            SetBrush("DangerBrush", "#FFBF343E");
            SetBrush("DangerBgBrush", "#14BF343E");
            SetBrush("FocusBrush", "#FF0078D4");
            SetBrush("ToggleThumbBrush", "#FFFFFFFF");
            SetBrush("ToggleThumbOffBrush", "#FFFFFFFF");
            SetBrush("TrackBrush", "#FFD8D9DE");
            SetBrush("SuccessBrush", "#FF328665");
            SetBrush("ProcessingBrush", "#FFCA9844");
            SetBrush("PopupBgBrush", "#FFFFFFFF");
            SetBrush("KbdBgBrush", "#FFF1F2F4");
            SetBrush("ScrollThumbBrush", "#446C6E76");
        }
    }

    private void SetBrush(string key, string argbHex)
    {
        var color = (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(argbHex);
        var brush = new WpfSolidColorBrush(color);
        brush.Freeze();
        Resources[key] = brush;
    }

    private void ApplyDwmTitleBarTheme(bool dark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var useDark = dark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref useDark, sizeof(int));
            }
        }
        catch
        {
            // Ignore on unsupported Windows builds.
        }
    }

    // ==================== LOAD & SYNC SETTINGS ====================

    private void LoadSettingsIntoUi()
    {
        _isLoading = true;
        try
        {
            _settings = ConfigService.Load();
            _lastSavedApiKey = _settings.ApiKey.Trim();
            _daemonIsPro = _settings.IsPro;

            // Restore saved window geometry cleanly without exceeding screen working area.
            var workArea = SystemParameters.WorkArea;
            var targetWidth = _isScreenshotMode ? 960 : Math.Clamp(_settings.WindowWidth, (int)MinWidth, Math.Max((int)MinWidth, (int)workArea.Width - 40));
            var targetHeight = _isScreenshotMode ? 740 : Math.Clamp(_settings.WindowHeight, (int)MinHeight, Math.Max((int)MinHeight, (int)workArea.Height - 40));
            Width = targetWidth;
            Height = targetHeight;
            _loadedWindowWidth = targetWidth;
            _loadedWindowHeight = targetHeight;

            // General
            EnabledToggle.IsChecked = _settings.Enabled;
            AutoPasteToggle.IsChecked = _settings.AutoPaste;
            OpenAtLoginToggle.IsChecked = _settings.OpenAtLogin;

            // Audio
            PopulateAudioDevices();
            VolumeSlider.Value = Math.Clamp(_settings.Volume, 0, 100);
            VolumeValueText.Text = $"{_settings.Volume}%";
            TimeoutSlider.Maximum = Math.Max(30, _settings.RequestTimeout);
            TimeoutSlider.Value = Math.Clamp(_settings.RequestTimeout, 5, (int)TimeoutSlider.Maximum);
            TimeoutValueText.Text = $"{_settings.RequestTimeout}s";

            // Shortcuts
            HotkeyTextBox.Text = FormatHotkeyForDisplay(_settings.Hotkey);
            CancelHotkeyTextBox.Text = FormatHotkeyForDisplay(_settings.CancelHotkey);
            EditHotkeyTextBox.Text = FormatHotkeyForDisplay(_settings.EditHotkey);
            HotkeyTipText.Text = $"Click and press keys. Default: {FormatHotkeyForDisplay(AppConstants.DefaultHotkey)}.";
            CancelHotkeyTipText.Text = $"Click and press keys. Default: {FormatHotkeyForDisplay(AppConstants.DefaultCancelHotkey)}.";
            EditHotkeyTipText.Text = $"Hold this key during recording to speak editing commands. Default: {AppConstants.DefaultEditHotkey}.";
            UpdateOverviewShortcut();

            // Writing (AI refinement + personal dictionary)
            LlmToggle.IsChecked = _settings.RefineWithLLM;
            LlmDetailsPanel.Visibility = _settings.RefineWithLLM ? Visibility.Visible : Visibility.Collapsed;
            SelectComboValue(LlmProviderCombo, WritingProviders, _settings.LlmProvider);
            LlmApiKeyBox.Password = _settings.LlmApiKey;
            UpdatePasswordPlaceholder(LlmApiKeyBox, LlmApiKeyPlaceholder);
            LlmEndpointBox.Text = _settings.LlmEndpoint;
            LlmModelBox.Text = _settings.LlmModel;
            LlmPromptBox.Text = _settings.LlmPrompt;
            UpdateLlmProviderFields();

            _dictTerms.Clear();
            _dictTerms.AddRange(_settings.GetDictionaryTerms());
            RenderDictTags();

            // Local storage
            LocalLogsToggle.IsChecked = _settings.SaveLogsLocally;
            LocalLogsDetailsPanel.Visibility = _settings.SaveLogsLocally ? Visibility.Visible : Visibility.Collapsed;
            SaveAudioLogCheck.IsChecked = _settings.SaveAudioLog;
            SaveTextLogCheck.IsChecked = _settings.SaveTextLog;
            LocalLogsPathBox.Text = _settings.LocalLogsPath;
            OpenFolderButton.Visibility = string.IsNullOrWhiteSpace(_settings.LocalLogsPath) ? Visibility.Collapsed : Visibility.Visible;

            // Account & providers
            ApiKeyBox.Password = _settings.ApiKey;
            UpdatePasswordPlaceholder(ApiKeyBox, ApiKeyPlaceholder);
            SelectComboValue(ApiProviderCombo, TranscriptionProviders, _settings.ApiProvider);
            CustomApiKeyBox.Password = _settings.CustomApiKey;
            UpdatePasswordPlaceholder(CustomApiKeyBox, CustomApiKeyPlaceholder);
            CustomEndpointBox.Text = _settings.CustomEndpoint;
            CustomModelBox.Text = _settings.CustomModel;
            UpdateProviderFields();
            UpdateAccountStatusBadge();
            UpdateResetButtonVisibilities();
            SetSaveState("idle");
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void PopulateAudioDevices()
    {
        var previousLoading = _isLoading;
        _isLoading = true;
        try
        {
            var devices = AudioEngine.ListInputDevices();
            if (devices.Count == 0 || !devices.Any(d => d.IsDefault || d.Id.Equals("default", StringComparison.OrdinalIgnoreCase)))
            {
                devices.Insert(0, new AudioDeviceInfo("default", "Default System Microphone", true));
            }

            // Preserve saved device entry even if temporarily disconnected.
            var savedId = _settings.IsDefaultDevice ? "default" : _settings.SelectedDeviceId.Trim();
            if (!devices.Any(d => d.Id.Equals(savedId, StringComparison.OrdinalIgnoreCase)))
            {
                devices.Add(new AudioDeviceInfo(savedId, $"{savedId} (disconnected)", false));
            }

            _audioDevices = devices.Select(d => new DeviceOption(d)).ToList();
            InputDeviceCombo.ItemsSource = null;
            InputDeviceCombo.ItemsSource = _audioDevices;

            var match = _audioDevices.FirstOrDefault(d => d.Id.Equals(savedId, StringComparison.OrdinalIgnoreCase))
                        ?? _audioDevices.FirstOrDefault();
            InputDeviceCombo.SelectedItem = match;
        }
        catch (Exception ex)
        {
            LogService.Log($"[SETTINGS] Failed to enumerate audio devices: {ex.Message}");
            _audioDevices = new List<DeviceOption> { new(new AudioDeviceInfo("default", "Default System Microphone", true)) };
            InputDeviceCombo.ItemsSource = _audioDevices;
            InputDeviceCombo.SelectedIndex = 0;
        }
        finally
        {
            _isLoading = previousLoading;
        }
    }

    private static void SelectComboValue(System.Windows.Controls.ComboBox combo, ProviderOption[] options, string? value)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? "none" : value.Trim();
        var match = options.FirstOrDefault(o => o.Value.Equals(normalized, StringComparison.OrdinalIgnoreCase)) ?? options[0];
        combo.SelectedItem = match;
    }

    private void UpdateOverviewShortcut()
    {
        OverviewShortcutText.Text = FormatHotkeyForDisplay(_settings.Hotkey);
    }

    private void UpdateProviderFields()
    {
        var provider = (ApiProviderCombo.SelectedItem as ProviderOption)?.Value ?? "none";

        ProviderByokTipText.Visibility = provider == "none" ? Visibility.Visible : Visibility.Collapsed;
        CustomKeyGroup.Visibility = provider == "none" ? Visibility.Collapsed : Visibility.Visible;
        CustomEndpointGroup.Visibility = Visibility.Collapsed;
        CustomModelGroup.Visibility = Visibility.Collapsed;

        // Always keep the clear BYOK-is-free message visible.
        CustomKeyTipText.Text = "Free to use with your own API key — bypasses the WavType proxy.";

        switch (provider)
        {
            case "none":
                break;
            case "xai":
                CustomKeyLabel.Text = "Direct xAI API Key";
                CustomApiKeyPlaceholder.Text = "Enter xai-... key";
                break;
            case "openai":
                CustomKeyLabel.Text = "OpenAI API Key";
                CustomApiKeyPlaceholder.Text = "Enter sk-... key";
                CustomModelGroup.Visibility = Visibility.Visible;
                CustomModelLabel.Text = "Model Name";
                CustomModelBox.Tag = "whisper-1";
                CustomModelTipText.Text = "Target transcription model (defaults to whisper-1).";
                break;
            case "gemini":
                CustomKeyLabel.Text = "Gemini API Key";
                CustomApiKeyPlaceholder.Text = "Enter AIzaSy... key";
                break;
            case "openrouter":
                CustomKeyLabel.Text = "OpenRouter API Key";
                CustomApiKeyPlaceholder.Text = "Enter sk-or-... key";
                CustomModelGroup.Visibility = Visibility.Visible;
                CustomModelLabel.Text = "Model Identifier";
                CustomModelBox.Tag = "openai/whisper-large-v3";
                CustomModelTipText.Text = "Model routing path (defaults to openai/whisper-large-v3).";
                break;
            case "azure":
                CustomKeyLabel.Text = "Azure Subscription Key";
                CustomApiKeyPlaceholder.Text = "Enter subscription key";
                CustomEndpointGroup.Visibility = Visibility.Visible;
                CustomEndpointLabel.Text = "Azure Region / Endpoint URL";
                CustomEndpointBox.Tag = "e.g. eastus";
                CustomEndpointTipText.Text = "Your Azure Speech resource region or full custom URL.";
                CustomModelGroup.Visibility = Visibility.Visible;
                CustomModelLabel.Text = "Model Name";
                CustomModelBox.Tag = "mai-transcribe-1.5";
                CustomModelTipText.Text = "Target transcription model (defaults to mai-transcribe-1.5).";
                break;
            case "elevenlabs":
                CustomKeyLabel.Text = "ElevenLabs API Key";
                CustomApiKeyPlaceholder.Text = "Enter ElevenLabs API key";
                break;
            case "custom":
                CustomKeyLabel.Text = "Custom API Key";
                CustomApiKeyPlaceholder.Text = "Enter custom API key";
                CustomEndpointGroup.Visibility = Visibility.Visible;
                CustomEndpointLabel.Text = "Endpoint Base URL";
                CustomEndpointBox.Tag = "https://api.yourprovider.com/v1";
                CustomEndpointTipText.Text = "Base URL of your custom STT endpoint (usually ending in /v1).";
                CustomModelGroup.Visibility = Visibility.Visible;
                CustomModelLabel.Text = "Model Name";
                CustomModelBox.Tag = "whisper-1";
                CustomModelTipText.Text = "Model target name for the custom endpoint.";
                break;
        }
    }

    private void UpdateLlmProviderFields()
    {
        var provider = (LlmProviderCombo.SelectedItem as ProviderOption)?.Value ?? "none";

        LlmKeyGroup.Visibility = Visibility.Collapsed;
        LlmEndpointGroup.Visibility = Visibility.Collapsed;
        LlmModelGroup.Visibility = Visibility.Collapsed;

        switch (provider)
        {
            case "none":
                break;
            case "openrouter":
                LlmKeyGroup.Visibility = Visibility.Visible;
                LlmModelGroup.Visibility = Visibility.Visible;
                LlmModelBox.Tag = "google/gemini-2.5-flash";
                LlmModelTipText.Text = "Model identifier (defaults to google/gemini-2.5-flash).";
                break;
            case "openai":
                LlmKeyGroup.Visibility = Visibility.Visible;
                LlmModelGroup.Visibility = Visibility.Visible;
                LlmModelBox.Tag = "gpt-4o-mini";
                LlmModelTipText.Text = "Model identifier (defaults to gpt-4o-mini).";
                break;
            case "xai":
                LlmKeyGroup.Visibility = Visibility.Visible;
                LlmModelGroup.Visibility = Visibility.Visible;
                LlmModelBox.Tag = "grok-build-0.1";
                LlmModelTipText.Text = "Model identifier (defaults to grok-build-0.1).";
                break;
            case "cerebras":
                LlmKeyGroup.Visibility = Visibility.Visible;
                LlmModelGroup.Visibility = Visibility.Visible;
                LlmModelBox.Tag = "gpt-oss-120b";
                LlmModelTipText.Text = "Model identifier (e.g. gpt-oss-120b).";
                break;
            case "custom":
                LlmKeyGroup.Visibility = Visibility.Visible;
                LlmEndpointGroup.Visibility = Visibility.Visible;
                LlmModelGroup.Visibility = Visibility.Visible;
                LlmModelBox.Tag = "e.g. llama-3";
                LlmModelTipText.Text = "Model identifier for the custom endpoint.";
                break;
        }
    }

    private void UpdateAccountStatusBadge()
    {
        var isPro = _daemonIsPro || _settings.IsPro;
        var isByok = _settings.IsByok;

        ProActiveBadge.Visibility = isPro ? Visibility.Visible : Visibility.Collapsed;

        string label;
        string colorHex;
        if (isPro && isByok)
        {
            label = "PRO + BYOK";
            colorHex = "#FF10B981";
        }
        else if (isPro)
        {
            label = "PRO";
            colorHex = "#FFF59E0B";
        }
        else if (isByok)
        {
            label = "BYOK";
            colorHex = "#FF3B82F6";
        }
        else
        {
            label = "FREE";
            colorHex = "#FF94A3B8";
        }

        AccountStatusText.Text = label;
        AccountStatusText.Foreground = new WpfSolidColorBrush((WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(colorHex));

        if (_activeLicenseProblem is { } problem)
        {
            LicenseProblemText.Text = $"{problem.Label}: {problem.Message}";
            LicenseProblemBanner.Visibility = Visibility.Visible;
        }
        else
        {
            LicenseProblemBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateResetButtonVisibilities()
    {
        ResetEnabledButton.Visibility = !_settings.Enabled ? Visibility.Visible : Visibility.Collapsed;
        ResetAutoPasteButton.Visibility = !_settings.AutoPaste ? Visibility.Visible : Visibility.Collapsed;
        ResetStartupButton.Visibility = !_settings.OpenAtLogin ? Visibility.Visible : Visibility.Collapsed;

        ResetDeviceButton.Visibility = !_settings.IsDefaultDevice ? Visibility.Visible : Visibility.Collapsed;
        ResetVolumeButton.Visibility = _settings.Volume != 60 ? Visibility.Visible : Visibility.Collapsed;
        ResetTimeoutButton.Visibility = _settings.RequestTimeout != 15 ? Visibility.Visible : Visibility.Collapsed;

        ResetHotkeyButton.Visibility = !string.Equals(_settings.Hotkey, AppConstants.DefaultHotkey, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible : Visibility.Collapsed;
        ResetCancelHotkeyButton.Visibility = !string.Equals(_settings.CancelHotkey, AppConstants.DefaultCancelHotkey, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible : Visibility.Collapsed;
        ResetEditHotkeyButton.Visibility = !string.Equals(_settings.EditHotkey, AppConstants.DefaultEditHotkey, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible : Visibility.Collapsed;

        var logsChanged = _settings.SaveLogsLocally ||
                          !string.IsNullOrWhiteSpace(_settings.LocalLogsPath) ||
                          !_settings.SaveAudioLog ||
                          !_settings.SaveTextLog;
        ResetLogsButton.Visibility = logsChanged ? Visibility.Visible : Visibility.Collapsed;

        var llmChanged = !_settings.RefineWithLLM ||
                         !string.Equals(_settings.LlmProvider, "none", StringComparison.OrdinalIgnoreCase) ||
                         !string.IsNullOrWhiteSpace(_settings.LlmApiKey) ||
                         !string.IsNullOrWhiteSpace(_settings.LlmEndpoint) ||
                         !string.Equals(_settings.LlmModel, AppConstants.DefaultLlmModel, StringComparison.Ordinal) ||
                         !string.IsNullOrWhiteSpace(_settings.LlmPrompt);
        ResetLlmButton.Visibility = llmChanged ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshDaemonStatus()
    {
        var status = IpcBridge.ReadDaemonStatus();
        if (status is not null)
        {
            _daemonIsPro = status.IsPro;
            _activeLicenseProblem = status.LicenseProblem;
            UpdateAccountStatusBadge();

            switch (status.State)
            {
                case AppState.Recording:
                    StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "DangerBrush");
                    StatusLabel.Text = "Recording Audio";
                    return;
                case AppState.Checking:
                    StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ProcessingBrush");
                    StatusLabel.Text = "Checking license…";
                    return;
                case AppState.Processing:
                    StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ProcessingBrush");
                    StatusLabel.Text = "Transcribing…";
                    return;
                case AppState.Failed:
                    StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "DangerBrush");
                    StatusLabel.Text = !string.IsNullOrWhiteSpace(status.Message) ? status.Message : "Action needed";
                    return;
                case AppState.Idle:
                default:
                    break;
            }
        }
        else
        {
            _activeLicenseProblem = null;
            UpdateAccountStatusBadge();
        }

        if (_settings.Enabled)
        {
            StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "SuccessBrush");
            StatusLabel.Text = "Ready to dictate";
        }
        else
        {
            StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "TextSecondaryBrush");
            StatusLabel.Text = "Voice typing paused";
        }
    }

    // ==================== NAVIGATION & LIVE SEARCH ====================

    private void ShowPage(string pageId)
    {
        if (!_pages.TryGetValue(pageId, out var meta)) return;
        _currentPage = meta.Id;

        if (!string.IsNullOrEmpty(SearchTextBox.Text))
        {
            SearchTextBox.Text = string.Empty;
        }

        PageTitleText.Text = meta.Title;
        PageDescriptionText.Text = meta.Description;

        foreach (var entry in _pages.Values)
        {
            entry.NavButton.Tag = entry.Id == _currentPage ? "Selected" : null;
        }

        GeneralOverviewBanner.Visibility = _currentPage == "general" ? Visibility.Visible : Visibility.Collapsed;
        AboutHeroPanel.Visibility = _currentPage == "about" ? Visibility.Visible : Visibility.Collapsed;

        foreach (var sp in _searchablePanels)
        {
            sp.Panel.Visibility = sp.PageId == _currentPage ? Visibility.Visible : Visibility.Collapsed;
        }

        SearchEmptyPanel.Visibility = Visibility.Collapsed;
        MainScrollViewer.ScrollToTop();
    }

    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.CommandParameter is string pageId)
        {
            ShowPage(pageId);
        }
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var raw = SearchTextBox.Text;
        var hasText = !string.IsNullOrEmpty(raw);
        SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearSearchButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;

        var query = raw.Trim();
        if (query.Length == 0)
        {
            ShowPage(_currentPage);
            return;
        }

        var lower = query.ToLowerInvariant();
        var matchCount = 0;

        GeneralOverviewBanner.Visibility = Visibility.Collapsed;
        AboutHeroPanel.Visibility = Visibility.Collapsed;

        foreach (var entry in _pages.Values)
        {
            entry.NavButton.Tag = null;
        }

        foreach (var sp in _searchablePanels)
        {
            var matched = sp.SearchText.Contains(lower, StringComparison.OrdinalIgnoreCase);
            sp.Panel.Visibility = matched ? Visibility.Visible : Visibility.Collapsed;
            if (matched) matchCount++;
        }

        PageTitleText.Text = "Search settings";
        PageDescriptionText.Text = $"{matchCount} {(matchCount == 1 ? "group matches" : "groups match")} “{query}”";
        SearchEmptyPanel.Visibility = matchCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        MainScrollViewer.ScrollToTop();
    }

    private void SearchTextBox_GotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        SearchContainer.SetResourceReference(Border.BorderBrushProperty, "FocusBrush");
    }

    private void SearchTextBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        SearchContainer.SetResourceReference(Border.BorderBrushProperty, "InputBorderBrush");
    }

    private void SearchTextBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == WpfKey.Escape)
        {
            e.Handled = true;
            SearchTextBox.Text = string.Empty;
            ShowPage(_currentPage);
            if (_pages.TryGetValue(_currentPage, out var meta))
            {
                meta.NavButton.Focus();
            }
        }
    }

    private void ClearSearchButton_Click(object sender, RoutedEventArgs e)
    {
        SearchTextBox.Text = string.Empty;
        ShowPage(_currentPage);
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // Do not hijack Ctrl+F while user is actively capturing a shortcut key.
        if (_capturingBox is not null) return;

        if (e.Key == WpfKey.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            SearchTextBox.Focus();
            SearchTextBox.SelectAll();
        }
    }

    // ==================== AUTO-SAVE & DEBOUNCE ====================

    private void ScheduleSave()
    {
        if (_isLoading || _isScreenshotMode) return;
        _hasPendingSave = true;
        _saveIdleTimer.Stop();
        SetSaveState("saving");
        _saveDebounceTimer.Stop();
        _saveDebounceTimer.Start();
    }

    private void FlushSave(bool forceEvenIfUnchanged = false)
    {
        _saveDebounceTimer.Stop();
        if (_isScreenshotMode) return;
        if (!_hasPendingSave && !forceEvenIfUnchanged) return;

        try
        {
            CaptureWindowDimensionsIntoSettings();
            var previousApiKey = _lastSavedApiKey;
            var currentApiKey = _settings.ApiKey.Trim();
            _settings.ApiKey = currentApiKey;

            ConfigService.Save(_settings);
            _hasPendingSave = false;
            _loadedWindowWidth = _settings.WindowWidth;
            _loadedWindowHeight = _settings.WindowHeight;

            IpcBridge.NotifyReloadSettings();

            if (!string.Equals(previousApiKey, currentApiKey, StringComparison.Ordinal))
            {
                _lastSavedApiKey = currentApiKey;
                IpcBridge.RequestVerifyLicense();
                if (!string.IsNullOrEmpty(currentApiKey))
                {
                    FlashKeyUpdatedConfirm();
                }
            }

            SetSaveState("saved");
            _saveIdleTimer.Stop();
            _saveIdleTimer.Start();
        }
        catch (Exception ex)
        {
            LogService.Log($"[SETTINGS] Auto-save failed: {ex.Message}");
            SetSaveState("error");
        }
    }

    private void CaptureWindowDimensionsIntoSettings()
    {
        if (WindowState == WindowState.Normal && ActualWidth >= MinWidth && ActualHeight >= MinHeight)
        {
            _settings.WindowWidth = (int)Math.Round(ActualWidth);
            _settings.WindowHeight = (int)Math.Round(ActualHeight);
        }
    }

    private void SetSaveState(string state)
    {
        switch (state)
        {
            case "saving":
                SaveStateText.Text = "Saving…";
                SaveStateText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                break;
            case "saved":
                SaveStateText.Text = "Changes saved";
                SaveStateText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                break;
            case "reset":
                SaveStateText.Text = "Defaults restored";
                SaveStateText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                break;
            case "error":
                SaveStateText.Text = "Couldn't save. Try again.";
                SaveStateText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
                break;
            default:
                SaveStateText.Text = "Saves automatically";
                SaveStateText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                break;
        }
    }

    private void FlashKeyUpdatedConfirm()
    {
        KeySavedConfirmText.Visibility = Visibility.Visible;
        _keySavedConfirmTimer.Stop();
        _keySavedConfirmTimer.Start();
    }

    // ==================== PAGE 1: GENERAL HANDLERS ====================

    private void GeneralToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;
        _settings.Enabled = EnabledToggle.IsChecked == true;
        _settings.AutoPaste = AutoPasteToggle.IsChecked == true;
        _settings.OpenAtLogin = OpenAtLoginToggle.IsChecked == true;

        UpdateResetButtonVisibilities();
        RefreshDaemonStatus();
        ScheduleSave();
    }

    private void ResetEnabledButton_Click(object sender, RoutedEventArgs e)
    {
        EnabledToggle.IsChecked = true;
    }

    private void ResetAutoPasteButton_Click(object sender, RoutedEventArgs e)
    {
        AutoPasteToggle.IsChecked = true;
    }

    private void ResetStartupButton_Click(object sender, RoutedEventArgs e)
    {
        OpenAtLoginToggle.IsChecked = true;
    }

    // ==================== PAGE 2: AUDIO HANDLERS ====================

    private void InputDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;
        if (InputDeviceCombo.SelectedItem is DeviceOption dev)
        {
            _settings.SelectedDeviceId = dev.IsDefault ? "default" : dev.Id;
            UpdateResetButtonVisibilities();
            ScheduleSave();
        }
    }

    private void RefreshDevicesButton_Click(object sender, RoutedEventArgs e)
    {
        PopulateAudioDevices();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeValueText is null) return;
        var val = (int)Math.Round(VolumeSlider.Value);
        VolumeValueText.Text = $"{val}%";
        if (_isLoading) return;
        _settings.Volume = val;
        UpdateResetButtonVisibilities();
        ScheduleSave();
    }

    private void TimeoutSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TimeoutValueText is null) return;
        var val = (int)Math.Round(TimeoutSlider.Value);
        TimeoutValueText.Text = $"{val}s";
        if (_isLoading) return;
        _settings.RequestTimeout = val;
        UpdateResetButtonVisibilities();
        ScheduleSave();
    }

    private void ResetDeviceButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.SelectedDeviceId = "default";
        var def = _audioDevices.FirstOrDefault(d => d.IsDefault || d.Id.Equals("default", StringComparison.OrdinalIgnoreCase));
        if (def is not null) InputDeviceCombo.SelectedItem = def;
        UpdateResetButtonVisibilities();
        ScheduleSave();
    }

    private void ResetVolumeButton_Click(object sender, RoutedEventArgs e)
    {
        VolumeSlider.Value = 60;
    }

    private void ResetTimeoutButton_Click(object sender, RoutedEventArgs e)
    {
        TimeoutSlider.Maximum = 30;
        TimeoutSlider.Value = 15;
    }

    // ==================== PAGE 3: SHORTCUT CAPTURE ====================

    private void SuspendHotkeysIfNeeded()
    {
        if (_hotkeysSuspended || _isScreenshotMode) return;
        _hotkeysSuspended = true;
        IpcBridge.SuspendHotkeys();
    }

    private void ResumeHotkeysIfNeeded()
    {
        if (!_hotkeysSuspended) return;
        _hotkeysSuspended = false;
        IpcBridge.ResumeHotkeys();
    }

    private void HotkeyBox_GotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not WpfTextBox box) return;
        _capturingBox = box;
        SuspendHotkeysIfNeeded();

        if (box == HotkeyTextBox)
        {
            HotkeyTipText.Text = "Listening… press any key combination (Esc to cancel).";
        }
        else if (box == CancelHotkeyTextBox)
        {
            CancelHotkeyTipText.Text = "Listening… press any key combination (Esc to cancel).";
        }
        else if (box == EditHotkeyTextBox)
        {
            EditHotkeyTipText.Text = "Listening… press any single key or modifier (Esc to cancel).";
        }
    }

    private void HotkeyBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is WpfTextBox box)
        {
            RestoreHotkeyDisplay(box);
            if (_capturingBox == box)
            {
                _capturingBox = null;
            }
        }
        ResumeHotkeysIfNeeded();
    }

    private void RestoreHotkeyDisplay(WpfTextBox box)
    {
        if (box == HotkeyTextBox)
        {
            HotkeyTextBox.Text = FormatHotkeyForDisplay(_settings.Hotkey);
            HotkeyTipText.Text = $"Click and press keys. Default: {FormatHotkeyForDisplay(AppConstants.DefaultHotkey)}.";
        }
        else if (box == CancelHotkeyTextBox)
        {
            CancelHotkeyTextBox.Text = FormatHotkeyForDisplay(_settings.CancelHotkey);
            CancelHotkeyTipText.Text = $"Click and press keys. Default: {FormatHotkeyForDisplay(AppConstants.DefaultCancelHotkey)}.";
        }
        else if (box == EditHotkeyTextBox)
        {
            EditHotkeyTextBox.Text = FormatHotkeyForDisplay(_settings.EditHotkey);
            EditHotkeyTipText.Text = $"Hold this key during recording to speak editing commands. Default: {AppConstants.DefaultEditHotkey}.";
        }
    }

    private void EndHotkeyCapture(WpfTextBox box)
    {
        _capturingBox = null;
        RestoreHotkeyDisplay(box);
        Keyboard.ClearFocus();
        MainScrollViewer.Focus();
        ResumeHotkeysIfNeeded();
    }

    private void HotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not WpfTextBox box) return;
        e.Handled = true;

        var key = e.Key == WpfKey.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;

        // Unmodified Escape cancels capture and restores previous hotkey cleanly.
        if (key == WpfKey.Escape && mods == ModifierKeys.None)
        {
            EndHotkeyCapture(box);
            return;
        }

        // Pure modifier press: display chord preview without committing yet.
        if (IsModifierKey(key))
        {
            var previewParts = BuildModifierList(mods, key);
            if (previewParts.Count > 0)
            {
                box.Text = string.Join(" + ", previewParts) + " + …";
            }
            return;
        }

        var keyName = MapKeyToAcceleratorToken(key);
        if (string.IsNullOrEmpty(keyName))
        {
            return;
        }

        var parts = BuildModifierList(mods, null);
        parts.Add(keyName);
        var accelerator = string.Join("+", parts);

        if (box == HotkeyTextBox)
        {
            _settings.Hotkey = accelerator;
            UpdateOverviewShortcut();
        }
        else if (box == CancelHotkeyTextBox)
        {
            _settings.CancelHotkey = accelerator;
        }

        UpdateResetButtonVisibilities();
        ScheduleSave();
        EndHotkeyCapture(box);
    }

    private void EditHotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not WpfTextBox box) return;
        e.Handled = true;

        var key = e.Key == WpfKey.System ? e.SystemKey : e.Key;

        if (key == WpfKey.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            EndHotkeyCapture(box);
            return;
        }

        var keyName = key switch
        {
            WpfKey.LeftShift or WpfKey.RightShift => "Shift",
            WpfKey.LeftCtrl or WpfKey.RightCtrl => "Ctrl",
            WpfKey.LeftAlt or WpfKey.RightAlt => "Alt",
            WpfKey.LWin or WpfKey.RWin => "Meta",
            WpfKey.Capital => "CapsLock",
            _ => MapKeyToAcceleratorToken(key)
        };

        if (string.IsNullOrEmpty(keyName))
        {
            return;
        }

        _settings.EditHotkey = keyName;
        UpdateResetButtonVisibilities();
        ScheduleSave();
        EndHotkeyCapture(box);
    }

    private void ResetHotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.Hotkey = AppConstants.DefaultHotkey;
        HotkeyTextBox.Text = FormatHotkeyForDisplay(_settings.Hotkey);
        UpdateOverviewShortcut();
        UpdateResetButtonVisibilities();
        ScheduleSave();
    }

    private void ResetCancelHotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.CancelHotkey = AppConstants.DefaultCancelHotkey;
        CancelHotkeyTextBox.Text = FormatHotkeyForDisplay(_settings.CancelHotkey);
        UpdateResetButtonVisibilities();
        ScheduleSave();
    }

    private void ResetEditHotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.EditHotkey = AppConstants.DefaultEditHotkey;
        EditHotkeyTextBox.Text = FormatHotkeyForDisplay(_settings.EditHotkey);
        UpdateResetButtonVisibilities();
        ScheduleSave();
    }

    internal static string FormatHotkeyForDisplay(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return raw
            .Trim()
            .Replace("CommandOrControl", "Ctrl", StringComparison.OrdinalIgnoreCase)
            .Replace("CmdOrCtrl", "Ctrl", StringComparison.OrdinalIgnoreCase)
            .Replace("Control", "Ctrl", StringComparison.OrdinalIgnoreCase)
            .Replace("+", " + ");
    }

    private static bool IsModifierKey(WpfKey key) => key is
        WpfKey.LeftCtrl or WpfKey.RightCtrl or
        WpfKey.LeftShift or WpfKey.RightShift or
        WpfKey.LeftAlt or WpfKey.RightAlt or
        WpfKey.LWin or WpfKey.RWin;

    private static List<string> BuildModifierList(ModifierKeys mods, WpfKey? pressedModifier)
    {
        var list = new List<string>(4);
        var hasCtrl = (mods & ModifierKeys.Control) != 0 || pressedModifier is WpfKey.LeftCtrl or WpfKey.RightCtrl;
        var hasWin = (mods & ModifierKeys.Windows) != 0 || pressedModifier is WpfKey.LWin or WpfKey.RWin;
        var hasAlt = (mods & ModifierKeys.Alt) != 0 || pressedModifier is WpfKey.LeftAlt or WpfKey.RightAlt;
        var hasShift = (mods & ModifierKeys.Shift) != 0 || pressedModifier is WpfKey.LeftShift or WpfKey.RightShift;

        if (hasCtrl) list.Add("Ctrl");
        if (hasWin) list.Add("Super");
        if (hasAlt) list.Add("Alt");
        if (hasShift) list.Add("Shift");
        return list;
    }

    internal static string MapKeyToAcceleratorToken(WpfKey key)
    {
        if (key >= WpfKey.A && key <= WpfKey.Z) return key.ToString();
        if (key >= WpfKey.D0 && key <= WpfKey.D9) return ((int)(key - WpfKey.D0)).ToString();
        if (key >= WpfKey.NumPad0 && key <= WpfKey.NumPad9) return $"num{(int)(key - WpfKey.NumPad0)}";
        if (key >= WpfKey.F1 && key <= WpfKey.F24) return key.ToString();

        return key switch
        {
            WpfKey.Space => "Space",
            WpfKey.Return => "Enter",
            WpfKey.Tab => "Tab",
            WpfKey.Back => "Backspace",
            WpfKey.Delete => "Delete",
            WpfKey.Insert => "Insert",
            WpfKey.PageUp => "PageUp",
            WpfKey.PageDown => "PageDown",
            WpfKey.Home => "Home",
            WpfKey.End => "End",
            WpfKey.Up => "Up",
            WpfKey.Down => "Down",
            WpfKey.Left => "Left",
            WpfKey.Right => "Right",
            WpfKey.OemComma => ",",
            WpfKey.OemPeriod => ".",
            WpfKey.OemSemicolon => ";",
            WpfKey.OemQuotes => "'",
            WpfKey.OemOpenBrackets => "[",
            WpfKey.OemCloseBrackets => "]",
            WpfKey.OemPipe => "\\",
            WpfKey.OemQuestion => "/",
            WpfKey.OemMinus => "-",
            WpfKey.OemPlus => "=",
            WpfKey.OemTilde => "`",
            WpfKey.Capital => "CapsLock",
            WpfKey.Pause => "Pause",
            WpfKey.PrintScreen => "PrintScreen",
            WpfKey.Scroll => "ScrollLock",
            _ => string.Empty
        };
    }

    // ==================== PAGE 4: WRITING & DICTIONARY ====================

    private void LlmToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;
        _settings.RefineWithLLM = LlmToggle.IsChecked == true;
        LlmDetailsPanel.Visibility = _settings.RefineWithLLM ? Visibility.Visible : Visibility.Collapsed;
        UpdateResetButtonVisibilities();
        ScheduleSave();
    }

    private void LlmProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateLlmProviderFields();
        if (_isLoading) return;
        _settings.LlmProvider = (LlmProviderCombo.SelectedItem as ProviderOption)?.Value ?? "none";
        UpdateResetButtonVisibilities();
        ScheduleSave();
    }

    private void LlmApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        UpdatePasswordPlaceholder(LlmApiKeyBox, LlmApiKeyPlaceholder);
        if (_isLoading) return;
        _settings.LlmApiKey = LlmApiKeyBox.Password.Trim();
        UpdateResetButtonVisibilities();
        ScheduleSave();
    }

    private void LlmField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoading) return;
        _settings.LlmEndpoint = LlmEndpointBox.Text.Trim();
        _settings.LlmModel = LlmModelBox.Text.Trim();
        _settings.LlmPrompt = LlmPromptBox.Text.Trim();
        UpdateResetButtonVisibilities();
        ScheduleSave();
    }

    private void ResetLlmButton_Click(object sender, RoutedEventArgs e)
    {
        _isLoading = true;
        try
        {
            _settings.RefineWithLLM = true;
            _settings.LlmProvider = "none";
            _settings.LlmApiKey = string.Empty;
            _settings.LlmEndpoint = string.Empty;
            _settings.LlmModel = AppConstants.DefaultLlmModel;
            _settings.LlmPrompt = string.Empty;

            LlmToggle.IsChecked = true;
            LlmDetailsPanel.Visibility = Visibility.Visible;
            SelectComboValue(LlmProviderCombo, WritingProviders, "none");
            LlmApiKeyBox.Password = string.Empty;
            UpdatePasswordPlaceholder(LlmApiKeyBox, LlmApiKeyPlaceholder);
            LlmEndpointBox.Text = string.Empty;
            LlmModelBox.Text = AppConstants.DefaultLlmModel;
            LlmPromptBox.Text = string.Empty;
            UpdateLlmProviderFields();
        }
        finally
        {
            _isLoading = false;
        }
        UpdateResetButtonVisibilities();
        ScheduleSave();
    }

    private void DictInputBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != WpfKey.Enter) return;
        e.Handled = true;
        var term = DictInputBox.Text.Trim();
        DictInputBox.Text = string.Empty;
        if (term.Length == 0) return;
        if (term.Length > 50) term = term[..50];

        if (_dictTerms.Any(t => t.Equals(term, StringComparison.OrdinalIgnoreCase))) return;

        _dictTerms.Add(term);
        _settings.Dictionary = string.Join(", ", _dictTerms);
        RenderDictTags();
        ScheduleSave();
    }

    private void RenderDictTags()
    {
        DictTagsPanel.Children.Clear();
        DictTagsPanel.Visibility = _dictTerms.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        for (var i = 0; i < _dictTerms.Count; i++)
        {
            var term = _dictTerms[i];
            var index = i;

            var chip = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 4, 6, 4),
                Margin = new Thickness(0, 0, 6, 6)
            };
            chip.SetResourceReference(Border.BackgroundProperty, "AccentLightBrush");
            chip.SetResourceReference(Border.BorderBrushProperty, "PanelBorderBrush");

            var row = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };

            var label = new TextBlock
            {
                Text = term,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

            var removeBtn = new WpfButton
            {
                Content = "×",
                FontSize = 15,
                Margin = new Thickness(6, -1, 0, 0),
                Padding = new Thickness(3, 0, 3, 0),
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = System.Windows.Input.Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                FocusVisualStyle = null,
                ToolTip = $"Remove {term}"
            };
            removeBtn.SetResourceReference(WpfButton.ForegroundProperty, "TextSecondaryBrush");
            removeBtn.MouseEnter += (_, _) => removeBtn.SetResourceReference(WpfButton.ForegroundProperty, "DangerBrush");
            removeBtn.MouseLeave += (_, _) => removeBtn.SetResourceReference(WpfButton.ForegroundProperty, "TextSecondaryBrush");
            removeBtn.Click += (_, _) =>
            {
                if (index >= 0 && index < _dictTerms.Count)
                {
                    _dictTerms.RemoveAt(index);
                    _settings.Dictionary = string.Join(", ", _dictTerms);
                    RenderDictTags();
                    ScheduleSave();
                }
            };

            row.Children.Add(label);
            row.Children.Add(removeBtn);
            chip.Child = row;
            DictTagsPanel.Children.Add(chip);
        }
    }

    // ==================== PAGE 5: LOCAL STORAGE ====================

    private void LocalLogsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;
        _settings.SaveLogsLocally = LocalLogsToggle.IsChecked == true;
        LocalLogsDetailsPanel.Visibility = _settings.SaveLogsLocally ? Visibility.Visible : Visibility.Collapsed;
        UpdateResetButtonVisibilities();
        ScheduleSave();
    }

    private void StorageOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;
        _settings.SaveAudioLog = SaveAudioLogCheck.IsChecked == true;
        _settings.SaveTextLog = SaveTextLogCheck.IsChecked == true;
        UpdateResetButtonVisibilities();
        ScheduleSave();
    }

    private void LocalLogsPathBox_Click(object sender, MouseButtonEventArgs e)
    {
        PickLocalLogsFolder();
    }

    private void BrowseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        PickLocalLogsFolder();
    }

    private void PickLocalLogsFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select folder for local dictation logs",
            Multiselect = false
        };
        if (!string.IsNullOrWhiteSpace(_settings.LocalLogsPath) && Directory.Exists(_settings.LocalLogsPath))
        {
            dialog.InitialDirectory = _settings.LocalLogsPath;
        }

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            _settings.LocalLogsPath = dialog.FolderName;
            LocalLogsPathBox.Text = dialog.FolderName;
            OpenFolderButton.Visibility = Visibility.Visible;
            UpdateResetButtonVisibilities();
            ScheduleSave();
        }
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var path = _settings.LocalLogsPath.Trim();
        if (!string.IsNullOrWhiteSpace(path))
        {
            PlatformWin32.OpenFolder(path);
        }
    }

    private void ResetLogsButton_Click(object sender, RoutedEventArgs e)
    {
        _isLoading = true;
        try
        {
            _settings.SaveLogsLocally = false;
            _settings.LocalLogsPath = string.Empty;
            _settings.SaveAudioLog = true;
            _settings.SaveTextLog = true;

            LocalLogsToggle.IsChecked = false;
            LocalLogsDetailsPanel.Visibility = Visibility.Collapsed;
            SaveAudioLogCheck.IsChecked = true;
            SaveTextLogCheck.IsChecked = true;
            LocalLogsPathBox.Text = string.Empty;
            OpenFolderButton.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _isLoading = false;
        }
        UpdateResetButtonVisibilities();
        ScheduleSave();
    }

    // ==================== PAGE 6: ACCOUNT & PROVIDERS ====================

    private void ApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        UpdatePasswordPlaceholder(ApiKeyBox, ApiKeyPlaceholder);
        if (_isLoading) return;
        _settings.ApiKey = ApiKeyBox.Password.Trim();
        UpdateAccountStatusBadge();
        ScheduleSave();
    }

    private void ApiProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateProviderFields();
        if (_isLoading) return;
        _settings.ApiProvider = (ApiProviderCombo.SelectedItem as ProviderOption)?.Value ?? "none";
        UpdateAccountStatusBadge();
        ScheduleSave();
    }

    private void CustomApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        UpdatePasswordPlaceholder(CustomApiKeyBox, CustomApiKeyPlaceholder);
        if (_isLoading) return;
        _settings.CustomApiKey = CustomApiKeyBox.Password.Trim();
        UpdateAccountStatusBadge();
        ScheduleSave();
    }

    private void ProviderField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoading) return;
        _settings.CustomEndpoint = CustomEndpointBox.Text.Trim();
        _settings.CustomModel = CustomModelBox.Text.Trim();
        ScheduleSave();
    }

    private static void UpdatePasswordPlaceholder(PasswordBox box, TextBlock placeholder)
    {
        placeholder.Visibility = string.IsNullOrEmpty(box.Password) ? Visibility.Visible : Visibility.Collapsed;
    }

    // ==================== PAGE 7: ABOUT & RESET ALL ====================

    private void ResetAllSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var confirm = WpfMessageBox.Show(
            this,
            "Reset all WavType settings to their default values?\n\nYour shortcuts, audio preferences, dictionary, and API keys will be cleared.",
            "Reset All Settings",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            _saveDebounceTimer.Stop();
            _hasPendingSave = false;
            ConfigService.ResetToDefaults();
            LoadSettingsIntoUi();
            IpcBridge.NotifyReloadSettings();
            IpcBridge.RequestVerifyLicense();
            SetSaveState("reset");
            _saveIdleTimer.Stop();
            _saveIdleTimer.Start();
        }
        catch (Exception ex)
        {
            LogService.Log($"[SETTINGS] Reset all failed: {ex.Message}");
            SetSaveState("error");
        }
    }

    // ==================== SCREENSHOT MODE & LIFECYCLE ====================

    private async void OnContentRenderedForScreenshot(object? sender, EventArgs e)
    {
        ContentRendered -= OnContentRenderedForScreenshot;
        try
        {
            await Task.Delay(160);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            RootChrome.UpdateLayout();

            if (!string.IsNullOrWhiteSpace(_screenshotPath))
            {
                CaptureRootToPng(_screenshotPath);
            }
        }
        catch (Exception ex)
        {
            LogService.Log($"[SETTINGS] Screenshot capture failed: {ex.Message}");
        }
        finally
        {
            Close();
        }
    }

    private void CaptureRootToPng(string outputPath)
    {
        var parent = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var dpi = VisualTreeHelper.GetDpi(RootChrome);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        var dpiX = dpi.PixelsPerInchX > 0 ? dpi.PixelsPerInchX : 96.0;
        var dpiY = dpi.PixelsPerInchY > 0 ? dpi.PixelsPerInchY : 96.0;

        var width = RootChrome.ActualWidth > 0 ? RootChrome.ActualWidth : Width;
        var height = RootChrome.ActualHeight > 0 ? RootChrome.ActualHeight : Height;

        var pixelWidth = Math.Max(1, (int)Math.Round(width * scaleX));
        var pixelHeight = Math.Max(1, (int)Math.Round(height * scaleY));

        var rtb = new RenderTargetBitmap(pixelWidth, pixelHeight, dpiX, dpiY, PixelFormats.Pbgra32);
        rtb.Render(RootChrome);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));

        using var fs = File.Create(outputPath);
        encoder.Save(fs);
    }

    private void ForceQuitButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            IpcBridge.RequestQuitApp();
        }
        catch
        {
            // Ignore IPC errors and proceed to force-terminate all WavType processes.
        }

        try
        {
            System.Threading.Thread.Sleep(150);
            var currentPid = System.Diagnostics.Process.GetCurrentProcess().Id;
            foreach (var proc in System.Diagnostics.Process.GetProcessesByName("WavType"))
            {
                try
                {
                    if (proc.Id != currentPid && !proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Ignore races with processes already exiting.
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // Best-effort cleanup.
        }

        Environment.Exit(0);
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (_capturingBox is not null)
        {
            EndHotkeyCapture(_capturingBox);
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _statusPollTimer.Stop();
        _saveIdleTimer.Stop();
        _keySavedConfirmTimer.Stop();

        if (!_isScreenshotMode)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        }

        ResumeHotkeysIfNeeded();

        if (_isScreenshotMode) return;

        // Flush pending settings or updated window dimensions ONCE on close (never during resize).
        var sizeChanged = WindowState == WindowState.Normal &&
                          ActualWidth >= MinWidth &&
                          ActualHeight >= MinHeight &&
                          ((int)Math.Round(ActualWidth) != _loadedWindowWidth ||
                           (int)Math.Round(ActualHeight) != _loadedWindowHeight);

        if (_hasPendingSave || sizeChanged)
        {
            FlushSave(forceEvenIfUnchanged: sizeChanged);
        }
    }
}
