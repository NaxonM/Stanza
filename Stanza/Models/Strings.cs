// language: C#, file: Models/Strings.cs, runtime: .NET 9, target: Windows 10/11 x64
// Single catalog for all user-facing strings (port of the i18n() calls in the QML).
// No UI code hardcodes literals; new locales get added here first.
namespace Stanza.Models;

public static class Strings
{
    public const string AppName = "Stanza";
    public const string MediaChip = "Media Chip";
    public const string NoSongPlaying = "No song playing";
    public const string NoPlayer = "No player";
    public const string NowPlaying = "Now playing";
    public const string Playing = "playing";
    public const string Paused = "paused";

    public const string Previous = "Previous";
    public const string Next = "Next";
    public const string Play = "Play";
    public const string Pause = "Pause";
    public const string OpenPlayer = "Open player";
    public const string OpenPlayerWindow = "Open player window";
    public const string Shuffle = "Shuffle";
    public const string Repeat = "Repeat";
    public const string Mute = "Mute";
    public const string Unmute = "Unmute";

    public const string LoadingLyrics = "Loading lyrics…";
    public const string Instrumental = "Instrumental";
    public const string RateLimited = "Lyrics rate-limited, retry shortly";
    public const string Advertisement = "Advertisement";
    public const string NoLyrics = "No lyrics";
    public const string NoSyncedLyrics = "No synced lyrics";

    public const string EditYourLyrics = "Edit your lyrics";
    public const string AddLyrics = "Add lyrics for this track";
    public const string EditorTitle = "Your lyrics for this track";
    public const string EditorHint = "Paste LRC ([mm:ss.xx] line) for synced lyrics, or plain text. This overrides LRCLIB for this song and is stored on this machine.";
    public const string EditorPlaceholder = "[00:12.00]First line\n[00:16.50]Second line";
    public const string Save = "Save";
    public const string RemoveMine = "Remove mine";
    public const string Cancel = "Cancel";
    public const string NothingToSave = "Nothing to save — add some text first.";

    // Settings — Panel
    public const string SPanel = "Panel";
    public const string SChipHelp = "Click the cover to bring the player window up. Click the title, artist, or lyrics to open the popup. Ctrl+click swaps those. Middle-click plays/pauses. Drag the chip background to move it; it snaps to screen edges.";
    public const string ShowAlbumCover = "Show album cover";
    public const string CoverSize = "Cover size (0 = auto-fit):";
    public const string ShowTitle = "Show title";
    public const string Font = "Font:";
    public const string CustomTitleColor = "Custom title colour";
    public const string Colour = "Colour:";
    public const string TitleColour = "Title colour";
    public const string ShowArtist = "Show artist";
    public const string CustomArtistColor = "Custom artist colour";
    public const string ArtistColour = "Artist colour";
    public const string MaxTitleArtistWidth = "Max title/artist width:";
    public const string TitleArtistSpacing = "Title/Artist line spacing:";
    public const string ShowLyricsOnPanel = "Show lyrics on the panel";
    public const string HighlightCurrentLine = "Highlight the current line";
    public const string FadedLinesAround = "Faded lines around current:";
    public const string MaxLyricsWidth = "Max lyrics width:";
    public const string LyricsFont = "Lyrics font:";
    public const string CustomLyricsColor = "Custom lyrics colour";
    public const string LyricsColour = "Lyrics colour";
    public const string AnimationStyle = "Animation style:";
    public const string AnimationDuration = "Animation duration:";
    public const string SmoothFade = "Smooth Fade";
    public const string SlideUp = "Slide Up";
    public const string FloatSettle = "Float & Settle";
    public const string GlowPulse = "Glow & Pulse";
    public const string NoneInstant = "None (Instant)";
    public const string TrackProgress = "Track progress";
    public const string ProgressOnCover = "On the album cover";
    public const string ProgressUnderChip = "Full-width bar under the chip";
    public const string ShowSkipOnHover = "Show previous/next when hovering the chip";
    public const string VerticalChip = "Vertical chip (portrait layout)";

    // Settings — Popup
    public const string SPopup = "Popup";
    public const string BlurredBackdrop = "Blurred album backdrop";
    public const string TintFromArt = "Tint controls from album art";
    public const string PopupLyricsFontSize = "Lyrics font size:";
    public const string TransparentDesktop = "Transparent chip background";

    // Settings — Player
    public const string SPlayer = "Player";
    public const string PreferSpotify = "Prefer Spotify, otherwise the last active player";
    public const string FollowLastActive = "Always follow the last active player";
    public const string PinOnePlayer = "Pin one player";
    public const string Identity = "Name:";
    public const string IdentityPlaceholder = "Spotify, Firefox, MusicBee…";
    public const string IdentityHint = "Must match the name shown in the popup picker exactly. Pinning a browser is why a browser tab can take over.";
    public const string RaiseShortcut = "Raise-player shortcut:";
    public const string RaiseShortcutHint = "Global hotkey, e.g. Ctrl+Shift+P — click the field and press the combination.";
    public const string VolumeStep = "Wheel volume step (%):";

    // Settings — Windows
    public const string SWindows = "Windows";
    public const string Autostart = "Start with Windows";
    public const string ShowTrayIcon = "Show tray icon";
    public const string EdgeSnap = "Snap chip to screen edges";

    // Settings — Cache
    public const string SCache = "Lyrics cache";
    public const string CacheCounts = "Fetched lyrics: {0} tracks. Your lyrics: {1} tracks.";
    public const string ClearFetched = "Clear fetched cache";
    public const string ClearMine = "Clear my lyrics";
    public const string CacheHint = "No song cap. Add or edit lyrics from the pencil on the popup. Your lyrics override LRCLIB and survive fetched-cache clears.";

    // Tray
    public const string TraySettings = "Settings…";
    public const string TrayOpenPopup = "Open popup";
    public const string TrayRaisePlayer = "Raise player";
    public const string ResetPosition = "Reset position";
    public const string SomethingWentWrong = "Something went wrong, see log";
    public const string ShowAlbumArt = "Show album art";
    public const string ShowArtistName = "Show artist name";
    public const string BlendIntoTaskbar = "Blend into taskbar";
    public const string AutoFitPlacement = "Auto-fit placement";
    public const string TrayExit = "Exit";
}
