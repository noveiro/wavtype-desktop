# WavType

Voice typing for Windows. Press Ctrl+Shift+V, speak, then press it again to paste. Ctrl+Shift+X cancels a recording. You can change both shortcuts in Settings.

## Install with your AI agent

1. Open [wavtype.com](https://wavtype.com/) and click **Copy prompt**.
2. Paste it into a coding agent on your Windows PC. The agent checks your setup, builds the pinned source and shows you where the app is.
3. In **Settings → Account & providers**, select a transcription provider and enter its API key. WavType is free. Your provider may charge for usage.

Dictation works without a WavType account. For optional history sync, add your desktop key from [Account](https://wavtype.com/account) and enable history. For AI refinement and spoken edits, configure a writing provider in Settings.

Windows x64 builds require Git and the [.NET 9 SDK and Windows Desktop runtime](https://dotnet.microsoft.com/en-us/download/dotnet/9.0). Keep the WavType folder together.

## Instructions for coding agents

Read the [current build prompt](https://wavtype.com/install.txt) and [release manifest](https://wavtype.com/api/version). Use the exact repository and commit in the manifest. Never fall back to an old installer, cached prompt or arbitrary tag. If the sources disagree or verification fails, stop and explain.

Build in a separate folder. Verify the full commit with `git rev-parse HEAD`, then check the published `WavType.dll` product version and commit against the manifest. After launch, confirm the running executable path and the version at the bottom of Settings. A running older copy can receive the hotkey even when the new build succeeded.

When updating, preserve existing settings and local edits. Ask before stopping a running copy, changing shortcuts or enabling startup. Never request a user's API key in chat.

## Development

From a verified checkout in PowerShell, run the tests and publish to a new folder.

```powershell
$env:CI = "true"
dotnet test WavType.sln -c Release
dotnet publish WavType/WavType.csproj -c Release -r win-x64 --no-self-contained -o ../WavType-build
```

Include [LICENSE](LICENSE) and [the Allo font license](WavType/Assets/Allo-OFL.txt) when distributing a build.

## License

[MIT](LICENSE)
