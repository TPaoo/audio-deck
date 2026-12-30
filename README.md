# AUDIO-DECK

Minimal Windows 11 system tray audio switcher, multi-output router, and per-app volume mixer.

**[Download Installer (`AudioDeck-win-Setup.exe`)](https://github.com/TPaoo/audio-deck/releases/latest/download/AudioDeck-win-Setup.exe)** · **[Download Page](https://tpaoo.github.io/audio-deck/)** · **[All Releases](https://github.com/TPaoo/audio-deck/releases/latest)**

> Unsigned indie build — on first run Windows SmartScreen may appear; click **More info → Run anyway**. All source code and GitHub Actions CI builds are 100% public.

## Screenshots

<table>
  <tr>
    <td align="center">
      <img src="assets/screenshot-main.png" alt="Audio-Deck Main Flyout" width="260" /><br />
      <sub><b>Main Flyout</b> — Minimal dark grid &amp; live VU meters</sub>
    </td>
    <td align="center">
      <img src="assets/screenshot-multi.png" alt="Audio-Deck Multi-Output and Multi-Input" width="260" /><br />
      <sub><b>Multi-Out &amp; Multi-In</b> — Loopback routing &amp; 200% mic boost</sub>
    </td>
    <td align="center">
      <img src="assets/screenshot-presets.png" alt="Audio-Deck Instant Presets" width="260" /><br />
      <sub><b>Instant Presets</b> — 1-click Output/Input recall</sub>
    </td>
  </tr>
</table>

## Features

- **1-Click Switching & Auto-Sync** — Switch default Output/Input and immediately move active apps over.
- **Multi-Output & Multi-Input** — Mirror audio to extra outputs via WASAPI loopback and control multiple mics independently (with boost support).
- **Per-App Mixer & Live Meters** — Adjust individual app volumes/mutes with real-time VU meters.
- **Instant Presets** — Save and recall Output/Input pairs in one click.
- **Minimal Tray Flyout** — Compact `486px` dark flyout on left-click (`PIN` to keep on top); quick switcher & startup menu on right-click.
- **Auto-Updates** — Seamless delta updates via [Velopack](https://velopack.io) with settings preserved in `%LOCALAPPDATA%\AudioDeck\`.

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
