# AUDIO-DECK

Minimal Windows 11 system tray audio switcher, multi-output router, and per-app volume mixer.

**[Download Installer (`AudioDeck-win-Setup.exe`)](https://github.com/TPaoo/audio-deck/releases/latest/download/AudioDeck-win-Setup.exe)** · **[Download Page](https://tpaoo.github.io/audio-deck/)** · **[All Releases](https://github.com/TPaoo/audio-deck/releases/latest)**

> Unsigned indie build — on first run Windows SmartScreen may appear; click **More info → Run anyway**. All source code and GitHub Actions CI builds are 100% public.

## Features

- **1-Click Output & Input Switching + Auto-Sync Apps** — Switch default playback/recording endpoints and force stranded apps to follow immediately via Windows Core Audio & PolicyConfig.
- **Multi-Output & Multi-Input Patching** — Mirror audio to extra output devices via WASAPI loopback or monitor/adjust multiple microphones independently, with unity-gain boost support.
- **Per-App Mixer & Live VU Meters** — Adjust individual app volumes and mutes with real-time segmented peak meters streamed over SSE.
- **Instant Presets** — Save and recall Output/Input pairs in one click from the flyout or the tray right-click menu.
- **Zero-Clutter Tray Flyout** — Left-click the adaptive taskbar waveform icon to open the compact `486px` WebView2 flyout (`Esc` or click outside hides; toggle `PIN` to keep on top). Right-click for instant device/preset switching, mutes, startup toggle, and updates.
- **Automatic Delta Updates** — Powered by [Velopack](https://velopack.io) and GitHub Releases; user presets and settings persist safely in `%LOCALAPPDATA%\AudioDeck\`.

## Requirements

- Windows 10 / 11 (x64)
- Microsoft Edge WebView2 Runtime (pre-installed on Windows 11)

## Build from Source

Requires [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
dotnet build server/AudioDeck.csproj -c Release
.\START_AUDIO_DECK.bat
```

To publish a self-contained Windows x64 binary:

```powershell
dotnet publish server/AudioDeck.csproj -c Release -r win-x64 --self-contained true -o publish
```

## License

[MIT](LICENSE) © 2026 TPaoo
