// language: C#, file: App.xaml.cs, runtime: .NET 9 (WPF), target: Windows 10/11 x64
// Port of main.qml: wires MediaService + LyricsService, owns the lyrics debounce (150ms),
// the artwork-accent pipeline (popupArtworkAccent), tray, global raise hotkey, and the
// chip/popup/settings window lifecycle.
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Stanza.Models;
using Stanza.Services;
using Stanza.UI;
using Forms = System.Windows.Forms;
using SD = System.Drawing;
using SD2D = System.Drawing.Drawing2D;

namespace Stanza;

public partial class App : Application
{
    public static App Instance { get; private set; }
    public static AppConfig Config { get; set; } = new();

    public static string VersionString => _versionString ??= ResolveVersionString();
    private static string _versionString;

    private static string ResolveVersionString()
    {
        var attr = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        string v = attr?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(v))
        {
            int plus = v.IndexOf('+');
            return plus >= 0 ? v[..plus] : v;
        }
        return typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static Mutex _singleInstanceMutex;
    private static EventWaitHandle _signalPopupEvent;
    private static EventWaitHandle _signalSettingsEvent;
    private static RegisteredWaitHandle _registeredPopupWait;
    private static RegisteredWaitHandle _registeredSettingsWait;

    private IntPtr _trayIconHandle = IntPtr.Zero;
    private Forms.NotifyIcon _tray;
    private Forms.ToolStripMenuItem _miArt;
    private Forms.ToolStripMenuItem _miArtist;
    private Forms.ToolStripMenuItem _miAlwaysOnTop;
    private Forms.ToolStripMenuItem _miTransparent;
    private Forms.ToolStripMenuItem _miClickThrough;
    private Forms.ToolStripMenuItem _miAutostart;
    private Forms.ToolStripMenuItem _miTrayPlay;
    private ChipWindow _chip;
    private PopupWindow _popup;
    private SettingsWindow _settings;
    private HotkeyService _hotkey = new();
    private DispatcherTimer _lyricsDebounce;
    private Color _accent = Colors.DodgerBlue;
    private Color _accentText = Colors.White;
    private static bool _trayErrorBalloonShown;

    public Color Accent => _accent;
    public Color AccentText => _accentText;

    public event Action AccentChanged;
    public event Action ConfigChanged;

    protected override void OnStartup(StartupEventArgs e)
    {
        bool createdNew;
        try
        {
            _singleInstanceMutex = new Mutex(true, @"Local\Stanza-single-instance", out createdNew);
        }
        catch (AbandonedMutexException)
        {
            createdNew = true;
        }

        if (!createdNew)
        {
            try { _singleInstanceMutex?.Dispose(); } catch { }
            _singleInstanceMutex = null;

            bool showSettings = e.Args.Any(a => string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase));
            try
            {
                string eventName = showSettings
                    ? @"Local\Stanza-signal-settings"
                    : @"Local\Stanza-signal-popup";
                using var signal = EventWaitHandle.OpenExisting(eventName);
                signal.Set();
            }
            catch (Exception ex)
            {
                Logger.Log($"Could not signal primary instance: {ex.Message}");
            }
            Shutdown();
            return;
        }

        Instance = this;
        base.OnStartup(e);

        try
        {
            System.Windows.Media.Animation.Timeline.DesiredFrameRateProperty.OverrideMetadata(
                typeof(System.Windows.Media.Animation.Timeline),
                new FrameworkPropertyMetadata(30));
        }
        catch (Exception ex)
        {
            Logger.Log($"Timeline metadata override: {ex.Message}");
        }

        Logger.Init();
        InitSingleInstanceSignals();
        DispatcherUnhandledException += (_, args) =>
        {
            Logger.Log($"DISPATCHER EXCEPTION: {args.Exception}");
            if (!_trayErrorBalloonShown && _tray != null)
            {
                _trayErrorBalloonShown = true;
                try
                {
                    _tray.ShowBalloonTip(3000, Strings.AppName, Strings.SomethingWentWrong, Forms.ToolTipIcon.Warning);
                }
                catch (Exception ex)
                {
                    Logger.Log($"Tray balloon failed: {ex.Message}");
                }
            }
            args.Handled = !IsFatalException(args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Logger.Log("APPDOMAIN EXCEPTION: " + args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Logger.Log("UNOBSERVED TASK EXCEPTION: " + args.Exception);
            args.SetObserved();
        };

        Config = AppConfig.Load();
        EnforceClickThroughTrayGuard(Config);
        _lastAppliedAutostart = Config.autostart;
        if (Config.autostart || HasAutostartEntry())
            UpdateAutostart();
        Directory.CreateDirectory(AppConfig.DataDir);

        LyricsService.Instance.LoadPersistentCache();
        LyricsService.Instance.LoadUserLyrics();
        TranslationService.Instance.LoadPersistentCache();
        TranslationService.Instance.Attach();

        _accent = ReadSystemAccent();

        MediaService.Instance.Start();
        MediaService.Instance.PropertyChanged += OnMediaPropertyChanged;

        _lyricsDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _lyricsDebounce.Tick += (_, _) =>
        {
            _lyricsDebounce.Stop();
            UpdateLyrics();
        };

        CreateChip();
        CreateTray();
        RegisterHotkey();
        UpdateLyrics();          // Component.onCompleted: updateLyrics()
        UpdateTrayTooltip();

        if (Config.checkUpdatesOnStartup)
            _ = CheckUpdatesOnStartupAsync();

        if (e.Args.Any(a => string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase)))
            ShowSettings();
    }

    private async Task CheckUpdatesOnStartupAsync()
    {
        try
        {
            await Task.Delay(3500);
            var res = await UpdateService.Instance.CheckForUpdatesAsync();
            if (res is { Success: true, UpdateAvailable: true })
            {
                Logger.Log($"Update available: v{res.LatestVersion}");
                _tray?.ShowBalloonTip(4000, Strings.AppName,
                    $"Stanza v{res.LatestVersion} is available on GitHub.", Forms.ToolTipIcon.Info);
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"Startup update check failed: {ex.Message}");
        }
    }

    private void InitSingleInstanceSignals()
    {
        try
        {
            _signalPopupEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Stanza-signal-popup");
            _registeredPopupWait = ThreadPool.RegisterWaitForSingleObject(
                _signalPopupEvent,
                (_, _) => Dispatcher.BeginInvoke(OpenPopup),
                null,
                -1,
                false);

            _signalSettingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Stanza-signal-settings");
            _registeredSettingsWait = ThreadPool.RegisterWaitForSingleObject(
                _signalSettingsEvent,
                (_, _) => Dispatcher.BeginInvoke(ShowSettings),
                null,
                -1,
                false);
        }
        catch (Exception ex)
        {
            Logger.Log($"InitSingleInstanceSignals failed: {ex.Message}");
        }
    }

    private static void CleanupSingleInstance()
    {
        try { _registeredPopupWait?.Unregister(null); } catch { }
        try { _registeredSettingsWait?.Unregister(null); } catch { }
        try { _signalPopupEvent?.Dispose(); } catch { }
        try { _signalSettingsEvent?.Dispose(); } catch { }
        _registeredPopupWait = null;
        _registeredSettingsWait = null;
        _signalPopupEvent = null;
        _signalSettingsEvent = null;

        if (_singleInstanceMutex != null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            try { _singleInstanceMutex.Dispose(); } catch { }
            _singleInstanceMutex = null;
        }
    }

    public static bool IsFatalException(Exception ex)
    {
        if (ex is AggregateException agg)
        {
            return agg.Flatten().InnerExceptions.Any(IsFatalException);
        }
        while (ex != null)
        {
            if (ex is OutOfMemoryException
                or StackOverflowException
                or AccessViolationException
                or AppDomainUnloadedException
                or BadImageFormatException
                or TypeInitializationException)
            {
                return true;
            }
            ex = ex.InnerException;
        }
        return false;
    }

    public static Color AbgrToColor(uint v)
    {
        byte r = (byte)(v & 0xFF);
        byte g = (byte)((v >> 8) & 0xFF);
        byte b = (byte)((v >> 16) & 0xFF);
        return Color.FromRgb(r, g, b);
    }

    public static Color AbgrToColor(int v) => AbgrToColor((uint)v);

    private static Color ReadSystemAccent()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (key?.GetValue("AccentColorMenu") is int abgr)
            {
                return AbgrToColor(abgr);
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"ReadSystemAccent failed: {ex.Message}");
        }
        return Color.FromRgb(0x00, 0x78, 0xD4);
    }

    private void CreateChip()
    {
        _chip = new ChipWindow();
        _chip.Show();
        _hotkey.Attach(_chip);
    }

    public void HidePopup() => _popup?.Hide();

    public void OpenPopup()
    {
        try
        {
            Logger.Log("OpenPopup called");
            if (_popup == null) _popup = new PopupWindow();   // on demand (plasmoid full-representation semantics)
            _popup.ToggleNear(_chip);
        }
        catch (Exception ex)
        {
            Logger.Log("OpenPopup FAILED: " + ex);
        }
    }

    public void ResetChipPosition()
    {
        _chip?.ResetPosition();
    }

    public void ShowSettings(string tab = null)
    {
        if (_settings != null)
        {
            if (_settings.WindowState == WindowState.Minimized)
                _settings.WindowState = WindowState.Normal;
            if (!string.IsNullOrWhiteSpace(tab))
                _settings.SelectTab(tab);
            _settings.Show();
            _settings.Activate();
            return;
        }
        _settings = new SettingsWindow();
        _settings.Closed += (_, _) => _settings = null;
        if (!string.IsNullOrWhiteSpace(tab))
            _settings.SelectTab(tab);
        _settings.Show();
    }

    // ── media → lyrics + accent wiring (main.qml Connections port) ──────────
    private string _lastLyricsKey = "";

    private void OnMediaPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case "Track":
            case "Artist":
            case "Album":
            case "Length":
            case "Ready":
                UpdateTrayTooltip();
                if (e.PropertyName == "Ready" && !MediaService.Instance.Ready)
                {
                    _lastLyricsKey = "";
                    _lyricsDebounce?.Stop();
                    LyricsService.Instance.Reset();
                    return;
                }
                RequestLyricsDebounced();
                break;
            case "Artwork":
                UpdateAccent();
                break;
        }
    }

    public static string BuildLyricsDebounceKey(string track, string artist, string album, bool ready, double lengthSec) =>
        $"{track}|{artist}|{album}|{ready}|{LyricsService.DurationSeconds(lengthSec)}";

    // SMTC sources re-raise metadata for the same song; only restart the pipeline
    // when the lookup tuple actually changed, or in-flight fetches get orphaned.
    private void RequestLyricsDebounced()
    {
        var m = MediaService.Instance;
        var key = BuildLyricsDebounceKey(m.Track, m.Artist, m.Album, m.Ready, m.Length);
        if (key == _lastLyricsKey) return;
        _lastLyricsKey = key;
        _lyricsDebounce.Stop();
        _lyricsDebounce.Start();
    }

    private void UpdateLyrics()
    {
        var m = MediaService.Instance;
        Logger.LogVerbose($"lyrics tick: ready={m.Ready} track='{m.Track}' artist='{m.Artist}' album='{m.Album}' len={m.Length}");
        if (!(m.Ready && !string.IsNullOrEmpty(m.Track) && !string.IsNullOrEmpty(m.Artist)))
        {
            LyricsService.Instance.Reset();
            return;
        }
        LyricsService.Instance.Request(m.Track, m.Artist, m.Album, m.Length);
    }

    private void UpdateAccent()
    {
        var art = MediaService.Instance.Artwork as BitmapSource;
        Color accent;
        if (Config.popupArtworkAccent && MediaService.Instance.Ready && art != null)
        {
            var c = ArtworkPalette.ExtractAccent(art);
            accent = c == default ? _accent : c;
        }
        else
        {
            accent = ReadSystemAccent();
        }
        _accent = accent;
        _accentText = ArtworkPalette.ContrastOn(accent);
        AccentChanged?.Invoke();
    }

    private void UpdateTrayTooltip()
    {
        if (_tray == null) return;
        var m = MediaService.Instance;
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(m.Artist)) parts.Add(m.Artist);
        if (!string.IsNullOrEmpty(m.Album)) parts.Add(m.Album);
        _tray.Text = Truncate(string.IsNullOrEmpty(m.Track)
            ? Strings.AppName
            : m.Track + (parts.Count > 0 ? " — " + string.Join(" — ", parts) : ""), 63);
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max];

    public static void EnforceClickThroughTrayGuard(AppConfig cfg)
    {
        if (cfg != null && cfg.clickThrough && cfg.chipMode != "taskbar")
            cfg.showTrayIcon = true;
    }

    // ── tray ─────────────────────────────────────────────────────────────────
    private void CreateTray()
    {
        EnforceClickThroughTrayGuard(Config);
        if (!Config.showTrayIcon) return;
        _tray = new Forms.NotifyIcon
        {
            Icon = MakeIcon(),
            Text = Strings.AppName,
            Visible = true,
        };
        var menu = new Forms.ContextMenuStrip
        {
            Renderer = new DarkTrayRenderer(),
            ShowImageMargin = true,
            ShowCheckMargin = false,
            BackColor = SD.Color.FromArgb(0x16, 0x18, 0x21),
            ForeColor = SD.Color.FromArgb(0xE9, 0xEA, 0xF0),
            Font = new SD.Font("Segoe UI", 9.5f),
            Padding = new Forms.Padding(4),
        };
        _miTrayPlay = new Forms.ToolStripMenuItem(Strings.Play, null, (_, _) => MediaService.Instance.TogglePlayback());
        var miOpen = new Forms.ToolStripMenuItem(Strings.TrayOpenPopup, null, (_, _) => OpenPopup());
        var miRaise = new Forms.ToolStripMenuItem(Strings.TrayRaisePlayer, null, (_, _) => MediaService.Instance.Raise());
        menu.Items.Add(_miTrayPlay);
        menu.Items.Add(miOpen);
        menu.Items.Add(miRaise);
        menu.Items.Add(new Forms.ToolStripSeparator());
        _miArt = new Forms.ToolStripMenuItem(Strings.ShowAlbumArt) { Checked = Config.showAlbumCover };
        _miArt.Click += (_, _) =>
        {
            Config.showAlbumCover = _miArt.Checked = !Config.showAlbumCover;
            Config.Save();
            ConfigChangedReload();
        };
        _miArtist = new Forms.ToolStripMenuItem(Strings.ShowArtistName) { Checked = Config.showArtist };
        _miArtist.Click += (_, _) =>
        {
            Config.showArtist = _miArtist.Checked = !Config.showArtist;
            Config.Save();
            ConfigChangedReload();
        };
        _miTransparent = new Forms.ToolStripMenuItem("Transparent chip") { Checked = Config.transparentBackground };
        _miTransparent.Click += (_, _) =>
        {
            Config.transparentBackground = _miTransparent.Checked = !Config.transparentBackground;
            Config.Save();
            ConfigChangedReload();
        };
        _miAlwaysOnTop = new Forms.ToolStripMenuItem("Always on top") { Checked = Config.alwaysOnTop };
        _miAlwaysOnTop.Click += (_, _) =>
        {
            Config.alwaysOnTop = _miAlwaysOnTop.Checked = !Config.alwaysOnTop;
            Config.Save();
            ConfigChangedReload();
        };
        _miClickThrough = new Forms.ToolStripMenuItem("Click-through") { Checked = Config.clickThrough };
        _miClickThrough.Click += (_, _) =>
        {
            Config.clickThrough = _miClickThrough.Checked = !Config.clickThrough;
            EnforceClickThroughTrayGuard(Config);
            Config.Save();
            ConfigChangedReload();
        };
        _miAutostart = new Forms.ToolStripMenuItem(Strings.Autostart) { Checked = Config.autostart };
        _miAutostart.Click += (_, _) =>
        {
            Config.autostart = _miAutostart.Checked = !Config.autostart;
            Config.Save();
            ConfigChangedReload();
        };
        menu.Items.Add(_miArt);
        menu.Items.Add(_miArtist);
        menu.Items.Add(_miTransparent);
        menu.Items.Add(_miAlwaysOnTop);
        menu.Items.Add(_miClickThrough);
        menu.Items.Add(_miAutostart);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(Strings.ResetPosition, null, (_, _) => ResetChipPosition());
        menu.Items.Add(Strings.TraySettings, null, (_, _) => ShowSettings());
        menu.Items.Add(Strings.TrayExit, null, (_, _) => ExitApp());
        foreach (Forms.ToolStripItem item in menu.Items)
        {
            if (item is Forms.ToolStripMenuItem mi)
                mi.Padding = new Forms.Padding(4, 5, 12, 5);
        }
        menu.Opening += (_, _) =>
        {
            var m = MediaService.Instance;
            _miTrayPlay.Text = m.Playing ? Strings.Pause : Strings.Play;
            _miTrayPlay.Enabled = m.Ready;
            miRaise.Enabled = m.CanRaise;
            _miArt.Checked = Config.showAlbumCover;
            _miArtist.Checked = Config.showArtist;
            _miTransparent.Checked = Config.transparentBackground;
            _miAlwaysOnTop.Checked = Config.alwaysOnTop;
            _miAlwaysOnTop.Enabled = Config.chipMode != "taskbar";
            _miClickThrough.Checked = Config.clickThrough;
            _miClickThrough.Enabled = Config.chipMode != "taskbar";
            _miAutostart.Checked = Config.autostart;
        };
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => OpenPopup();
    }

    private sealed class DarkTrayColorTable : Forms.ProfessionalColorTable
    {
        private static readonly SD.Color Bg = SD.Color.FromArgb(0x16, 0x18, 0x21);
        private static readonly SD.Color Hover = SD.Color.FromArgb(0x28, 0x2C, 0x3A);
        private static readonly SD.Color BorderCol = SD.Color.FromArgb(0x2E, 0x32, 0x42);
        private static readonly SD.Color Sep = SD.Color.FromArgb(0x24, 0x28, 0x36);

        public override SD.Color ToolStripDropDownBackground => Bg;
        public override SD.Color ImageMarginGradientBegin => Bg;
        public override SD.Color ImageMarginGradientMiddle => Bg;
        public override SD.Color ImageMarginGradientEnd => Bg;
        public override SD.Color MenuBorder => BorderCol;
        public override SD.Color MenuItemBorder => Hover;
        public override SD.Color MenuItemSelected => Hover;
        public override SD.Color SeparatorDark => Sep;
        public override SD.Color SeparatorLight => Sep;
    }

    private sealed class DarkTrayRenderer : Forms.ToolStripProfessionalRenderer
    {
        public DarkTrayRenderer() : base(new DarkTrayColorTable()) => RoundedEdges = true;

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled
                ? SD.Color.FromArgb(0xE9, 0xEA, 0xF0)
                : SD.Color.FromArgb(0x6E, 0x74, 0x88);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(Forms.ToolStripItemImageRenderEventArgs e)
        {
            e.Graphics.SmoothingMode = SD2D.SmoothingMode.AntiAlias;
            var r = e.ImageRectangle;
            using var pen = new SD.Pen(SD.Color.FromArgb(0x4C, 0x8D, 0xFF), 1.9f)
            {
                StartCap = SD2D.LineCap.Round,
                EndCap = SD2D.LineCap.Round,
                LineJoin = SD2D.LineJoin.Round,
            };
            float cx = r.Left + r.Width * 0.25f;
            float cy = r.Top + r.Height * 0.52f;
            e.Graphics.DrawLines(pen, new[]
            {
                new SD.PointF(cx, cy),
                new SD.PointF(cx + 3.5f, cy + 3.5f),
                new SD.PointF(cx + 9.5f, cy - 4.0f),
            });
        }
    }

    // Loads the embedded Stanza tray icon (32x32 from app.ico), falling back to a simple glyph.
    private SD.Icon MakeIcon()
    {
        try
        {
            var sri = GetResourceStream(new Uri("pack://application:,,,/Stanza;component/app.ico"));
            if (sri != null)
            {
                using var stream = sri.Stream;
                return new SD.Icon(stream, new SD.Size(32, 32));
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"MakeIcon resource load failed: {ex.Message}");
        }

        using var bmp = new SD.Bitmap(32, 32);
        using (var g = SD.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SD2D.SmoothingMode.AntiAlias;
            using var bg = new SD.SolidBrush(SD.Color.FromArgb(0x20, 0x1F, 0x28));
            using var fgPen = new SD.Pen(SD.Color.White, 2.4f)
            {
                StartCap = SD2D.LineCap.Round,
                EndCap = SD2D.LineCap.Round,
            };
            g.FillEllipse(bg, 1, 1, 30, 30);
            g.DrawEllipse(fgPen, 7, 20, 7, 7);
            g.DrawEllipse(fgPen, 20, 16, 7, 7);
            g.DrawLine(fgPen, 14, 23, 14, 9);
            g.DrawLine(fgPen, 27, 19, 27, 5);
            g.DrawLine(fgPen, 14, 9, 27, 5);
        }
        if (_trayIconHandle != IntPtr.Zero)
        {
            DestroyIcon(_trayIconHandle);
            _trayIconHandle = IntPtr.Zero;
        }
        _trayIconHandle = bmp.GetHicon();
        return SD.Icon.FromHandle(_trayIconHandle);
    }

    // ── global hotkey (raisePlayerShortcut) ──────────────────────────────────
    public HotkeyResult LastHotkeyResult { get; private set; } = HotkeyResult.Ok;
    private string _lastAppliedShortcut = null;
    private bool? _lastAppliedAutostart = null;

    public HotkeyResult RegisterHotkey()
    {
        _lastAppliedShortcut = Config?.raisePlayerShortcut;
        _hotkey.Activated -= OnHotkey;
        _hotkey.Activated += OnHotkey;
        LastHotkeyResult = _hotkey.Register(Config?.raisePlayerShortcut);
        return LastHotkeyResult;
    }

    private void OnHotkey() => MediaService.Instance.Raise();

    public void ConfigChangedReload()
    {
        if (Config != null)
        {
            EnforceClickThroughTrayGuard(Config);
            if (_lastAppliedShortcut != Config.raisePlayerShortcut)
            {
                RegisterHotkey();
            }
            if (_lastAppliedAutostart != Config.autostart)
            {
                UpdateAutostart();
            }
            if (Config.showTrayIcon)
            {
                if (_tray == null) CreateTray();
                else _tray.Visible = true;
                UpdateTrayTooltip();
                if (_miArt != null) _miArt.Checked = Config.showAlbumCover;
                if (_miArtist != null) _miArtist.Checked = Config.showArtist;
                if (_miTransparent != null) _miTransparent.Checked = Config.transparentBackground;
                if (_miAlwaysOnTop != null) _miAlwaysOnTop.Checked = Config.alwaysOnTop;
            }
            else if (_tray != null)
            {
                _tray.Visible = false;
            }
        }
        UpdateAccent();
        ConfigChanged?.Invoke();
    }

    public void NotifyConfigChanged() => ConfigChanged?.Invoke();

    private static bool HasAutostartEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: false);
            return key?.GetValueNames().Contains("Stanza", StringComparer.OrdinalIgnoreCase) == true;
        }
        catch
        {
            return false;
        }
    }

    private void UpdateAutostart()
    {
        _lastAppliedAutostart = Config?.autostart;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            var exe = Environment.ProcessPath;
            if (key == null || string.IsNullOrEmpty(exe)) return;
            if (Config?.autostart == true)
                key.SetValue("Stanza", $"\"{exe}\"");
            else if (key.GetValueNames().Contains("Stanza", StringComparer.OrdinalIgnoreCase))
                key.DeleteValue("Stanza", false);
        }
        catch (Exception ex)
        {
            Logger.Log($"UpdateAutostart failed: {ex.Message}");
        }
    }

    private void DisposeTray()
    {
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
            _tray = null;
        }
        if (_trayIconHandle != IntPtr.Zero)
        {
            DestroyIcon(_trayIconHandle);
            _trayIconHandle = IntPtr.Zero;
        }
    }

    public void ExitApp()
    {
        LyricsService.Instance.FlushCache();
        TranslationService.Instance.FlushCache();
        _hotkey.Dispose();
        DisposeTray();
        _popup?.ForceClose();
        _chip?.ForceClose();
        _settings?.Close();
        CleanupSingleInstance();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (Instance != this)
        {
            base.OnExit(e);
            return;
        }
        LyricsService.Instance.FlushCache();
        TranslationService.Instance.FlushCache();
        _hotkey.Dispose();
        DisposeTray();
        CleanupSingleInstance();
        base.OnExit(e);
    }
}
