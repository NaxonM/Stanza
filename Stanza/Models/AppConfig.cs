// language: C#, file: Models/AppConfig.cs, runtime: .NET 9, target: Windows 10/11 x64
// Port of src/contents/config/main.xml (KConfig "General" group). Key names are kept
// identical so the two builds share one mental schema. Windows-specific additions are
// appended at the end. Persisted as JSON under %APPDATA%\Stanza\config.json.
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Stanza.Services;

namespace Stanza.Models;

public class AppConfig
{
    // ── Player (PlayerModel.qml) ─────────────────────────────────────────────
    public string playerIdentity { get; set; } = "Spotify";
    public string playerFollowMode { get; set; } = "preferSpotify"; // pin | preferSpotify | any

    // ── Panel chip (CompactChip.qml) ─────────────────────────────────────────
    public string progressPlacement { get; set; } = "cover"; // cover | bar
    public string raisePlayerShortcut { get; set; } = "";
    public bool showCompactSkipButtons { get; set; } = false;
    public string compactSkipMode { get; set; } = "hover"; // hover | always | off
    public bool transparentBackground { get; set; } = false;
    public bool showAlbumCover { get; set; } = true;
    public int albumCoverSize { get; set; } = 0;      // 0 = auto-fit
    public int maxPanelWidth { get; set; } = 180;
    public int? floatingPanelWidth { get; set; } = null;     // hover-resized width override in floating mode
    public int? floatingLyricsWidth { get; set; } = null;    // hover-resized lyrics width override in floating mode
    public int chipHeight { get; set; } = 0;                 // 0 = auto-fit height in floating mode
    public int titleArtistSpacing { get; set; } = 2;
    public bool showTitle { get; set; } = true;
    public int titleFontSize { get; set; } = 14;
    public string titleFontFamily { get; set; } = "";
    public bool useCustomTitleColor { get; set; } = false;
    public string titleTextColor { get; set; } = "#ffffff";
    public bool showArtist { get; set; } = true;
    public int artistFontSize { get; set; } = 12;
    public string artistFontFamily { get; set; } = "";
    public bool useCustomArtistColor { get; set; } = false;
    public string artistTextColor { get; set; } = "#ffffff";

    // ── Lyrics (LyricsRenderer / LyricsView) ─────────────────────────────────
    public bool showLyrics { get; set; } = true;
    public bool fetchLyricsOnline { get; set; } = true;
    public bool highlightCurrentLine { get; set; } = true;
    public int compactLyricsContextLines { get; set; } = 1; // 0..2
    public int lyricsFontSize { get; set; } = 12;
    public string lyricsFontFamily { get; set; } = "";
    public bool useCustomLyricsColor { get; set; } = false;
    public string lyricsTextColor { get; set; } = "#ffffff";
    public string lyricsAnimationStyle { get; set; } = "fade"; // fade|slide|float|glow|none
    public int lyricsAnimationDuration { get; set; } = 250;    // ms, 50..1500
    public int maxLyricsWidth { get; set; } = 200;

    // ── Popup (FullView.qml) ─────────────────────────────────────────────────
    public bool popupBlurredBackdrop { get; set; } = true;
    public bool popupArtworkAccent { get; set; } = true;
    public int popupLyricsFontSize { get; set; } = 14;
    public int popupTranslationFontSize { get; set; } = 14;
    public int? popupWidth { get; set; }
    public int? popupHeight { get; set; }
    public bool popupLyricsCollapsed { get; set; } = false;

    // ── Windows-specific ─────────────────────────────────────────────────────
    public double volumeStep { get; set; } = 2;          // % per wheel notch (main.qml volumeStep)
    public double? chipX { get; set; } = null;          // last chip position; null = first run
    public double? chipY { get; set; } = null;
    public string chipOrientation { get; set; } = "horizontal"; // horizontal | vertical
    public string chipLyricsSide { get; set; } = "left";       // lyrics left of info (default) or right
    public bool chipEdgeSnap { get; set; } = true;
    public bool autostart { get; set; } = false;
    public bool showTrayIcon { get; set; } = true;
    public string chipMode { get; set; } = "floating";   // floating | taskbar (TrafficMonitor-style overlay)
    public string taskbarAlign { get; set; } = "right";  // left | right
    public bool embedTaskbar { get; set; } = false;      // Win10-style SetParent into Shell_TrayWnd
    public bool taskbarAutoFit { get; set; } = true;     // fit into the widest free gap at placement
    public bool taskbarBlend { get; set; } = true;       // no chip background on the taskbar (native look)
    public bool hideInFullscreen { get; set; } = true;   // hide chip+popup while a fullscreen app runs
    public bool alwaysOnTop { get; set; } = true;        // keep floating chip above other windows
    public bool clickThrough { get; set; } = false;      // pass mouse input through floating chip (WS_EX_TRANSPARENT)
    public double? taskbarX { get; set; } = null;        // horizontal position along the bar
    public double? taskbarY { get; set; } = null;        // unused for anchoring (vertical is band-locked); null-safe for old configs
    public bool verboseLogging { get; set; } = false;
    public bool checkUpdatesOnStartup { get; set; } = true;

    // ── AI Lyrics Translation (BYOK OpenAI-compatible) ───────────────────────
    public bool aiTranslateEnabled { get; set; } = false;
    public bool aiTranslateAuto { get; set; } = true;
    public string aiTranslateProvider { get; set; } = "openai"; // openai|openrouter|groq|gemini|deepseek|ollama|custom
    public string aiTranslateEndpoint { get; set; } = "https://api.openai.com/v1";
    public string aiTranslateModel { get; set; } = "gpt-4.1-mini";
    public string aiTranslateTargetLang { get; set; } = "English";
    public string aiTranslateDisplayMode { get; set; } = "bilingual"; // original|bilingual|translated
    public string aiTranslateChipMode { get; set; } = "original";     // original|bilingual|translated|follow
    public bool aiFailoverEnabled { get; set; } = false;
    public string aiFailoverProvider { get; set; } = "openrouter";
    public string aiFailoverEndpoint { get; set; } = "https://openrouter.ai/api/v1";
    public string aiFailoverModel { get; set; } = "openrouter/free";

    [JsonIgnore]
    public static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Stanza");

    public static void MigrateLegacyDataDir(string legacyDir, string dataDir, string configFilePath)
    {
        try
        {
            if (!Directory.Exists(legacyDir) || File.Exists(configFilePath)) return;

            Directory.CreateDirectory(dataDir);
            foreach (var file in Directory.GetFiles(legacyDir))
            {
                var dest = Path.Combine(dataDir, Path.GetFileName(file));
                if (!File.Exists(dest))
                    File.Copy(file, dest, overwrite: false);
            }
        }
        catch { }
    }

    [JsonIgnore]
    public static string FilePath => Path.Combine(DataDir, "config.json");
    [JsonIgnore]
    public static string FetchedCachePath => Path.Combine(DataDir, "lyrics-cache.json");
    [JsonIgnore]
    public static string UserLyricsPath => Path.Combine(DataDir, "user-lyrics.json");
    [JsonIgnore]
    public static string TranslationsCachePath => Path.Combine(DataDir, "translations-cache.json");
    [JsonIgnore]
    public static string AiKeyPath => Path.Combine(DataDir, "ai-key.bin");
    [JsonIgnore]
    public static string AiFailoverKeyPath => Path.Combine(DataDir, "ai-failover-key.bin");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
    };

    public static AppConfig Load()
    {
        if (!File.Exists(FilePath))
            return new AppConfig();

        try
        {
            var text = File.ReadAllText(FilePath);
            return JsonSerializer.Deserialize<AppConfig>(text) ?? new AppConfig();
        }
        catch (Exception ex)
        {
            Logger.Log($"Config.Load failed to parse: {ex.Message}");
            try
            {
                var badPath = FilePath + ".bad";
                if (File.Exists(badPath))
                    badPath = $"{FilePath}.bad-{DateTime.Now:yyyyMMddHHmmss}";
                File.Move(FilePath, badPath, overwrite: false);
            }
            catch (Exception moveEx)
            {
                Logger.Log($"Config.Load failed to rename corrupt file: {moveEx.Message}");
            }
            return new AppConfig();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var json = JsonSerializer.Serialize(this, JsonOpts);
            AtomicFile.WriteAllTextAtomic(FilePath, json);
        }
        catch (Exception ex)
        {
            Logger.Log($"Config.Save failed: {ex.Message}");
        }
    }
}
