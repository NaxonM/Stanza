<p align="center">
  <img src="assets/stanza-icon.png" alt="Stanza icon" width="96" />
</p>

# Stanza

<p align="center">
  <a href="https://github.com/NaxonM/Stanza/releases/latest"><img src="https://img.shields.io/github/v/release/NaxonM/Stanza?label=release&color=2B66E6" alt="Latest Release" /></a>
  <a href="https://github.com/NaxonM/Stanza/actions/workflows/ci.yml"><img src="https://github.com/NaxonM/Stanza/actions/workflows/ci.yml/badge.svg" alt="CI" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPL--2.0--or--later-blue.svg" alt="License" /></a>
  <img src="https://img.shields.io/badge/platform-Windows%2010%2F11%20(x64)-0078D4" alt="Platform" />
</p>

A lightweight, always-on-top **Now Playing** chip for Windows 10/11 that follows your active media session (SMTC) — with synced [LRCLIB](https://lrclib.net/) lyrics, optional BYOK AI lyrics translation, per-player WASAPI volume, and a full transport & lyrics popup.

> **Not affiliated with Spotify AB.** Works with any app that exposes Windows System Media Transport Controls (SMTC): Spotify, Firefox, Chrome, Edge, MusicBee, foobar2000, VLC, AIMP, Windows Media Player, and more.

**Download:** Grab the latest build from [Releases](https://github.com/NaxonM/Stanza/releases/latest) — see [Which Release Should I Download?](#which-release-should-i-download) below.

---

## Which Release Should I Download?

Each release provides two Windows x64 single-file builds (plus `SHA256SUMS.txt` for verification):

| Archive | Size | Requirements | Best for |
|---|---|---|---|
| `Stanza-win-x64-framework-dependent.zip` | ~7.4 MB | [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/9.0) (x64) | Lightest download if .NET 9 Desktop Runtime is already installed |
| `Stanza-win-x64-self-contained.zip` | ~66 MB (~72 MB exe) | None (runtime bundled) | Plug-and-play on any Windows 10/11 PC with zero prerequisites |

> Extract `Stanza.exe` anywhere and run it — no installer needed. All settings and caches are stored in `%APPDATA%\Stanza\`.

---

## Screenshots

<p align="center">
  <img src="assets/screenshots/chip-compact.png" alt="Stanza Compact Chip" width="520" />
</p>

<p align="center">
  <img src="assets/screenshots/popup-bilingual.png" alt="Stanza Bilingual Lyrics Popup" width="320" />
  &nbsp;&nbsp;
  <img src="assets/screenshots/settings-appearance.png" alt="Stanza Settings Window" width="500" />
</p>

> Regenerate screenshots offline anytime with `.\tools\Capture-Screenshots.ps1` (`tools/ScreenshotHarness`).

---

## Features

- **Taskbar & Floating Chip Modes** — Dock directly onto the Windows 10/11 taskbar (with automatic gap detection) or float anywhere on screen with edge snapping.
- **Synced & Plain Lyrics** — Fetches synced (LRC) and plain lyrics from LRCLIB with local LRU caching, custom user overrides, RTL/Persian layout & marquee support, and adaptive-tempo scrolling.
- **BYOK AI Lyrics Translation** — Optional on-demand translation using your own API key (OpenAI, OpenRouter, Groq, Gemini, DeepSeek, Ollama/local, or custom OpenAI-compatible endpoints) with multi-key rotation, backup provider failover, and DPAPI-encrypted local key storage.
- **Full Transport & Volume Control** — Play/pause, skip, seek, shuffle, repeat, per-player WASAPI session volume, player switcher, and global raise-player hotkey.
- **Customizable Appearance** — Presets (`Compact`, `Lyrics`, `Minimal`, `Karaoke`), artwork-derived accent colors, custom fonts, and a live-preview Settings window.

---

## Build & Publish

Requires the **.NET 9 SDK** (or .NET 10 SDK) on Windows 10/11.

```powershell
dotnet build Stanza.sln -c Release
dotnet test Stanza.sln -c Release
```

Publish a distributable executable with [`publish.ps1`](publish.ps1):

```powershell
.\publish.ps1                 # framework-dependent (~7.4 MB zip, requires .NET 9/10 Desktop Runtime)
.\publish.ps1 -SelfContained  # self-contained (~72 MB exe / ~66 MB zip, no runtime required)
.\publish.ps1 -Zip            # also creates publish\Stanza.zip (single-file Stanza.exe)
.\publish.ps1 -Run            # publish and launch
```

---

## Quick Controls

- **Chip**
  - **Left-click** (background / title / lyrics): toggle popup
  - **Click album art** (or `Ctrl+Click` chip): raise the active media player window
  - **Middle-click**: play / pause
  - **Mouse Back / Forward**: previous / next track
  - **Mouse wheel**: adjust active player volume
  - **Right-click**: quick menu (translation toggle, layout options, settings, exit)
  - **Drag**: move chip (clamped to taskbar or screen edges)
- **Popup**
  - **Seek slider** & clickable synced lyric lines to jump to timestamp
  - **`Orig` / `Both` / `<Lang>`** pill: switch original, bilingual, or translated lyrics
  - **`Aa` popover**: adjust lyrics & translation font sizes (`Ctrl+-` / `Ctrl++` / `Ctrl+0`)
  - **Edit (pencil)**: override track lyrics locally with custom LRC or plain text

---

## Data & Privacy

Everything is stored locally under `%APPDATA%\Stanza\`:

| File | Content |
|---|---|
| `config.json` | All settings |
| `lyrics-cache.json` | Fetched LRCLIB lyrics (LRU under 8 MB) |
| `user-lyrics.json` | Custom user lyrics (never auto-deleted) |
| `translations-cache.json` | Cached AI lyric translations |
| `ai-key.bin` / `ai-failover-key.bin` | DPAPI-encrypted BYOK API keys (per Windows user) |
| `log.txt` | Short startup/diagnostic log |

- **Online Lyrics (LRCLIB)**: When enabled (default), sends only track title, artist, album, and duration to `lrclib.net`. Disable **Fetch lyrics online** for offline-only mode.
- **AI Translation (Optional, BYOK)**: Disabled by default. When enabled, sends lyric lines and track metadata only to your configured OpenAI-compatible endpoint.
- **Update Checker (Optional)**: When enabled, sends a single `GET` to `https://api.github.com/repos/NaxonM/Stanza/releases/latest` to check for newer releases.
- No telemetry, analytics, or user accounts are collected.
