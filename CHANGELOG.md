# Changelog

## 1.0.0 — Initial public Windows release (Stanza)
- **Windows 10/11 native WPF port** (`Stanza/`, .NET 9):
  - SMTC (`Windows.Media.Control`) session tracking with follow modes (`Prefer Spotify`, `Last active`, `Pin player`).
  - Taskbar overlay mode (Win10/11 band-anchored with automatic gap detection) and floating mode with edge snapping.
  - Per-player WASAPI session volume control (`ISimpleAudioVolume`) and mouse-wheel volume HUD.
  - Global raise-player hotkey, system tray icon, single-instance signaling, and dark-themed Settings window with live preview.
- **Redesigned Popup (`380x560` Lyrics-first + collapsible `380x250` Compact mode)**:
  - Resizable window, blurred artwork backdrop, artwork-derived accent colors, seekable synced lyrics, and integrated LRC/plain lyrics editor.
  - Inline translation toolbar (`Orig | Both | <TargetLang>`), `Aa` font size popover, and `Ctrl+-`/`Ctrl++`/`Ctrl+0` shortcuts.
- **BYOK AI Lyrics Translation**:
  - Supports OpenAI, OpenRouter, Groq, Gemini, DeepSeek, Ollama (local), and custom OpenAI-compatible endpoints.
  - Multi-key rotation, optional backup failover provider, DPAPI-encrypted local key storage, and persistent translation cache.
- **Reliability & Polish**:
  - RTL/Persian text alignment and marquee support, adaptive-tempo lyric scrolling, fullscreen auto-hide, and cross-track cache race guards.
