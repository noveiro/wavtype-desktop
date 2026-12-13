# WavType

Fast, lightweight, open-source voice typing for Windows. Press a hotkey, speak, press again — your words are transcribed and copied (or auto-pasted) straight into whatever app you're using.

**Free forever with your own API keys** (OpenAI, xAI, Gemini, ElevenLabs, OpenRouter, Azure, or any OpenAI-compatible endpoint). Optional hosted **WavType Pro** is also available at [wavtype.com](https://wavtype.com) if you don't want to manage API keys.

## Features
- **100% Native Windows (.NET 9 / Win32 / WPF)** — no Electron, no Chromium, ~15 MB idle RAM, <200 ms cold startup.
- **Global Hotkeys** — start/stop recording and cancel from any app.
- **Hold-to-Edit** — hold `Shift` (configurable) mid-recording to speak editing instructions before output.
- **Clipboard First, Safe Auto-Paste** — always copies to clipboard; optionally auto-pastes only if your cursor hasn't moved.
- **Bring Your Own Key (Free)** — plug in your own STT and optional LLM refinement keys directly. Your keys stay locally in `%APPDATA%\WavType\settings.json`.
- **Transparent & Open Source** — zero telemetry; every release is built directly from this repository via GitHub Actions.

## Download
Grab the latest `WavType-win-x64.zip` from the [Releases](../../releases) page, extract it, and run `WavType.exe`.

> **Requires:** [.NET 9 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/9.0) on Windows 10/11.

## Build from Source
```powershell
dotnet test WavType.sln -c Release
dotnet run --project WavType/WavType.csproj -c Release
```

## License
[MIT](LICENSE)
