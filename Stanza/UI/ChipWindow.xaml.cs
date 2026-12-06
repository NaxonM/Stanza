// language: C#, file: UI/ChipWindow.xaml.cs, runtime: .NET 9 (WPF), target: Windows 10/11 x64
// Top-level chip window: two placement modes —
//   floating: anywhere on the desktop, OS DragMove, edge snap;
//   taskbar:  TrafficMonitor-style overlay pinned over the Windows taskbar
//             (WS_EX_TOOLWINDOW + topmost, Y locked to the bar, horizontal drag,
//             avoids the TrayNotifyWnd clock area). Win10-style SetParent embed is
//             opt-in (embedTaskbar) since Win11's XAML taskbar broke ReBarWindow32.
// All visuals live in ChipView (shared with the settings preview).
using System.ComponentModel;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Stanza.Models;
using Stanza.Services;

namespace Stanza.UI;

public partial class ChipWindow : Window
{
    private double _wheelAccum;
    private Color _accent = Colors.DodgerBlue;
    private Rect _taskbarRect;       // physical px
    private Rect _trayNotifyRect;    // physical px, clock/tray area (may be empty)
    private bool _modeApplied;
    private bool _loaded;
    private bool _closed;
    private readonly SemaphoreSlim _modeLock = new(1, 1);
    private DispatcherTimer _zorderTimer;     // 500ms: z-order reassert + fullscreen watch
    private DateTime _lastManualDrag = DateTime.MinValue;
    private bool _fsHidden;                   // auto-hidden because a fullscreen app is up

    public ChipWindow()
    {
        InitializeComponent();

        view.OwnerWindow = this;
        BuildContextMenu();

        view.ArtClicked += () =>
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                App.Instance.OpenPopup();
            else
                MediaService.Instance.Raise();
        };
        view.PopupRequested += () => App.Instance.OpenPopup();

        MouseEnter += (_, _) => view.SetHover(true);
        MouseLeave += (_, _) => { if (!IsMouseOver) view.SetHover(false); };
        view.SizeChanged += (_, _) => SyncTaskbarWidth();
        SizeChanged += (_, _) =>
        {
            if (App.Config.chipMode == "taskbar")
            {
                if (!App.Config.embedTaskbar)
                    CenterOnTaskbar();
            }
            else
            {
                var wa = ScreenHelper.GetWorkingAreaDip(this);
                if (ActualWidth > 0 && ActualHeight > 0)
                {
                    if (Left + ActualWidth > wa.Right) Left = Math.Max(wa.Left, wa.Right - ActualWidth);
                    if (Left < wa.Left) Left = wa.Left;
                    if (Top + ActualHeight > wa.Bottom) Top = Math.Max(wa.Top, wa.Bottom - ActualHeight);
                    if (Top < wa.Top) Top = wa.Top;
                }
            }
        };

        // other topmost windows (popup, taskbar itself) re-order the topmost band on
        // activation — keep the chip above the taskbar without stealing focus
        Activated += (_, _) => ReassertTopmost();
        Deactivated += (_, _) => ReassertTopmost();

        MediaService.Instance.PropertyChanged += OnMedia;
        LyricsService.Instance.PropertyChanged += OnLyrics;
        TranslationService.Instance.PropertyChanged += OnTranslation;
        if (App.Instance != null)
        {
            App.Instance.AccentChanged += OnAccent;
            App.Instance.ConfigChanged += OnConfigChanged;
        }
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        SourceInitialized += (_, _) =>
        {
            _modeApplied = true;
            ApplyWindowStyle();
            HookForeground();             // reassert z-order the instant anything (taskbar!) activates
            EnsureZorderTimer();          // fullscreen watch runs in both modes
            if (_loaded)
                _ = ApplyWindowModeAsync();   // AllowsTransparency windows can raise this AFTER Loaded
        };
        Loaded += async (_, _) =>
        {
            try
            {
                _loaded = true;
                ApplyChipContainerStyle(refreshDisplay: false);
                view.ApplyConfig();
                SyncTaskbarWidth();
                await PlaceDefaultAsync();
                Logger.Log($"chip loaded: rect=({Left},{Top}) {ActualWidth}x{ActualHeight} mode={App.Config.chipMode}");
            }
            catch (Exception ex)
            {
                Logger.Log("chip Loaded FAILED: " + ex);
            }
        };
    }

    private void BuildContextMenu()
    {
        var menu = new System.Windows.Controls.ContextMenu();
        var miPlay = MenuItem(Strings.Play, () => MediaService.Instance.TogglePlayback());
        var miPrev = MenuItem(Strings.Previous, () => MediaService.Instance.Previous());
        var miNext = MenuItem(Strings.Next, () => MediaService.Instance.Next());
        var miOpen = MenuItem(Strings.TrayOpenPopup, () => App.Instance.OpenPopup());
        var miRaise = MenuItem(Strings.TrayRaisePlayer, () => MediaService.Instance.Raise());
        var miCopy = MenuItem("Copy track info", () =>
        {
            var m = MediaService.Instance;
            var text = string.IsNullOrWhiteSpace(m.Artist)
                ? (m.Track ?? "")
                : $"{m.Artist} - {m.Track}";
            if (!string.IsNullOrWhiteSpace(text))
                Clipboard.SetText(text);
        });
        menu.Items.Add(miPlay);
        menu.Items.Add(miPrev);
        menu.Items.Add(miNext);
        menu.Items.Add(new System.Windows.Controls.Separator());
        menu.Items.Add(miOpen);
        menu.Items.Add(miRaise);
        menu.Items.Add(miCopy);
        menu.Items.Add(new System.Windows.Controls.Separator());
        var modeMenu = new System.Windows.Controls.MenuItem { Header = "Mode" };
        void ApplyQuickMode(Action<AppConfig> apply)
        {
            if (App.Config == null) return;
            apply(App.Config);
            App.Config.Save();
            App.Instance?.ConfigChangedReload();
        }
        var miModeTaskbar = new System.Windows.Controls.MenuItem { Header = "Taskbar", IsCheckable = true };
        miModeTaskbar.Click += (_, _) => ApplyQuickMode(c =>
        {
            c.chipMode = "taskbar";
            c.chipOrientation = "horizontal";
        });
        var miModeCompact = new System.Windows.Controls.MenuItem { Header = "Floating — Compact", IsCheckable = true };
        miModeCompact.Click += (_, _) => ApplyQuickMode(c =>
        {
            c.chipMode = "floating";
            c.chipOrientation = "horizontal";
            c.showAlbumCover = true;
            c.showTitle = true;
            c.showArtist = true;
            c.showLyrics = true;
            c.chipHeight = 0;
        });
        var miModeLyrics = new System.Windows.Controls.MenuItem { Header = "Floating — Lyrics", IsCheckable = true };
        miModeLyrics.Click += (_, _) => ApplyQuickMode(c =>
        {
            c.chipMode = "floating";
            c.chipOrientation = "horizontal";
            c.showAlbumCover = true;
            c.showTitle = false;
            c.showArtist = false;
            c.showLyrics = true;
            c.chipHeight = 0;
        });
        var miModeMinimal = new System.Windows.Controls.MenuItem { Header = "Floating — Minimal", IsCheckable = true };
        miModeMinimal.Click += (_, _) => ApplyQuickMode(c =>
        {
            c.chipMode = "floating";
            c.chipOrientation = "horizontal";
            c.showAlbumCover = false;
            c.showTitle = false;
            c.showArtist = false;
            c.showLyrics = true;
            c.chipHeight = 0;
        });
        var miModeKaraoke = new System.Windows.Controls.MenuItem { Header = "Floating — Karaoke (Vertical)", IsCheckable = true };
        miModeKaraoke.Click += (_, _) => ApplyQuickMode(c =>
        {
            c.chipMode = "floating";
            c.chipOrientation = "vertical";
            c.showAlbumCover = true;
            c.showTitle = true;
            c.showArtist = false;
            c.showLyrics = true;
        });
        modeMenu.Items.Add(miModeTaskbar);
        modeMenu.Items.Add(new System.Windows.Controls.Separator());
        modeMenu.Items.Add(miModeCompact);
        modeMenu.Items.Add(miModeLyrics);
        modeMenu.Items.Add(miModeMinimal);
        modeMenu.Items.Add(miModeKaraoke);
        menu.Items.Add(modeMenu);

        var miArt = ToggleItem(Strings.ShowAlbumArt, () => App.Config.showAlbumCover, v => App.Config.showAlbumCover = v);
        var miTitle = ToggleItem("Show track title", () => App.Config.showTitle, v => App.Config.showTitle = v);
        var miArtist = ToggleItem(Strings.ShowArtistName, () => App.Config.showArtist, v => App.Config.showArtist = v);
        var miTransparent = ToggleItem("Transparent chip", () => App.Config.transparentBackground, v => App.Config.transparentBackground = v);
        var miBlend = ToggleItem(Strings.BlendIntoTaskbar, () => App.Config.taskbarBlend, v => App.Config.taskbarBlend = v);
        var miAutoFit = ToggleItem(Strings.AutoFitPlacement, () => App.Config.taskbarAutoFit, v => App.Config.taskbarAutoFit = v);

        var displayMenu = new System.Windows.Controls.MenuItem { Header = "Display" };
        displayMenu.Items.Add(miArt);
        displayMenu.Items.Add(miTitle);
        displayMenu.Items.Add(miArtist);
        displayMenu.Items.Add(new System.Windows.Controls.Separator());
        displayMenu.Items.Add(miTransparent);
        displayMenu.Items.Add(miBlend);
        displayMenu.Items.Add(miAutoFit);
        menu.Items.Add(displayMenu);

        var miAlwaysOnTop = ToggleItem("Always on top", () => App.Config.alwaysOnTop, v => App.Config.alwaysOnTop = v);
        var miClickThrough = ToggleItem("Click-through", () => App.Config.clickThrough, v => App.Config.clickThrough = v);
        var miAutostart = ToggleItem(Strings.Autostart, () => App.Config.autostart, v => App.Config.autostart = v);

        var windowMenu = new System.Windows.Controls.MenuItem { Header = "Window" };
        windowMenu.Items.Add(miAlwaysOnTop);
        windowMenu.Items.Add(miClickThrough);
        windowMenu.Items.Add(miAutostart);
        windowMenu.Items.Add(new System.Windows.Controls.Separator());
        windowMenu.Items.Add(MenuItem(Strings.ResetPosition, () => ResetPosition()));
        menu.Items.Add(windowMenu);

        var chipLyricsMenu = new System.Windows.Controls.MenuItem { Header = "Chip lyrics" };
        void SetChipLyricsMode(string chipMode)
        {
            if (App.Config == null) return;
            if (chipMode != "original")
            {
                App.Config.aiTranslateEnabled = true;
                if (TranslationService.Instance.State is not ("ready" or "translating" or "skipped"))
                    _ = TranslationService.Instance.TranslateCurrentAsync(force: false);
            }
            App.Config.aiTranslateChipMode = chipMode;
            App.Config.Save();
            App.Instance?.ConfigChangedReload();
        }
        var miChipOrig = new System.Windows.Controls.MenuItem { Header = "Original only", IsCheckable = true };
        miChipOrig.Click += (_, _) => SetChipLyricsMode("original");
        var miChipBoth = new System.Windows.Controls.MenuItem { Header = "Both (Original + Translation)", IsCheckable = true };
        miChipBoth.Click += (_, _) => SetChipLyricsMode("bilingual");
        var miChipTrans = new System.Windows.Controls.MenuItem { Header = "Translated only", IsCheckable = true };
        miChipTrans.Click += (_, _) => SetChipLyricsMode("translated");
        var miChipFollow = new System.Windows.Controls.MenuItem { Header = "Follow Popup", IsCheckable = true };
        miChipFollow.Click += (_, _) => SetChipLyricsMode("follow");
        chipLyricsMenu.Items.Add(miChipOrig);
        chipLyricsMenu.Items.Add(miChipBoth);
        chipLyricsMenu.Items.Add(miChipTrans);
        chipLyricsMenu.Items.Add(new System.Windows.Controls.Separator());
        chipLyricsMenu.Items.Add(miChipFollow);
        menu.Items.Add(chipLyricsMenu);

        menu.Items.Add(new System.Windows.Controls.Separator());
        menu.Items.Add(MenuItem(Strings.TraySettings, () => App.Instance.ShowSettings()));
        menu.Items.Add(MenuItem(Strings.TrayExit, () => App.Instance.ExitApp()));
        ContextMenu = menu;
        menu.Opened += (_, _) =>
        {
            var m = MediaService.Instance;
            miPlay.Header = m.Playing ? Strings.Pause : Strings.Play;
            miPlay.IsEnabled = m.Ready;
            miPrev.IsEnabled = m.CanGoPrevious;
            miNext.IsEnabled = m.CanGoNext;
            miRaise.IsEnabled = m.CanRaise;
            miCopy.IsEnabled = m.Ready && !string.IsNullOrWhiteSpace(m.Track);

            bool isTaskbar = App.Config.chipMode == "taskbar";
            bool isVert = string.Equals(App.Config.chipOrientation, "vertical", StringComparison.OrdinalIgnoreCase);
            miModeTaskbar.IsChecked = isTaskbar;
            miModeKaraoke.IsChecked = !isTaskbar && isVert;
            miModeMinimal.IsChecked = !isTaskbar && !isVert && !App.Config.showAlbumCover && !App.Config.showTitle && !App.Config.showArtist;
            miModeLyrics.IsChecked = !isTaskbar && !isVert && App.Config.showAlbumCover && !App.Config.showTitle && !App.Config.showArtist;
            miModeCompact.IsChecked = !isTaskbar && !isVert && (App.Config.showTitle || App.Config.showArtist);

            miArt.IsChecked = App.Config.showAlbumCover;
            miTitle.IsChecked = App.Config.showTitle;
            miArtist.IsChecked = App.Config.showArtist;
            miTransparent.IsChecked = App.Config.transparentBackground;
            miTransparent.IsEnabled = !isTaskbar || !App.Config.taskbarBlend;
            miBlend.IsChecked = App.Config.taskbarBlend;
            miBlend.IsEnabled = isTaskbar;
            miBlend.Visibility = isTaskbar ? Visibility.Visible : Visibility.Collapsed;
            miAutoFit.IsChecked = App.Config.taskbarAutoFit;
            miAutoFit.IsEnabled = isTaskbar;
            miAutoFit.Visibility = isTaskbar ? Visibility.Visible : Visibility.Collapsed;

            miAlwaysOnTop.IsChecked = App.Config.alwaysOnTop;
            miAlwaysOnTop.IsEnabled = !isTaskbar;
            miClickThrough.IsChecked = App.Config.clickThrough;
            miClickThrough.IsEnabled = !isTaskbar;
            miAutostart.IsChecked = App.Config.autostart;
            string curChipMode = App.Config.aiTranslateEnabled ? (App.Config.aiTranslateChipMode ?? "original") : "original";
            miChipOrig.IsChecked = curChipMode == "original";
            miChipBoth.IsChecked = curChipMode == "bilingual";
            miChipTrans.IsChecked = curChipMode == "translated";
            miChipFollow.IsChecked = App.Config.aiTranslateEnabled && curChipMode == "follow";
        };
        // persist toggles + refresh visuals when the menu closes
        menu.Closed += (_, _) =>
        {
            if (_menuDirty)
            {
                _menuDirty = false;
                App.Config.Save();
                App.Instance.ConfigChangedReload();
            }
        };
        void HookCheckableDirty(System.Windows.Controls.ItemCollection items)
        {
            foreach (System.Windows.Controls.MenuItem mi in items.OfType<System.Windows.Controls.MenuItem>())
            {
                if (mi.IsCheckable)
                    mi.Click += (_, _) => _menuDirty = true;
                if (mi.HasItems)
                    HookCheckableDirty(mi.Items);
            }
        }
        HookCheckableDirty(menu.Items);
    }
    private bool _menuDirty;

    private static System.Windows.Controls.MenuItem MenuItem(string header, Action action)
    {
        var mi = new System.Windows.Controls.MenuItem { Header = header };
        mi.Click += (_, _) => action();
        return mi;
    }

    private static System.Windows.Controls.MenuItem ToggleItem(string header, Func<bool> get, Action<bool> set)
    {
        var mi = new System.Windows.Controls.MenuItem { Header = header, IsCheckable = true, IsChecked = get() };
        mi.Click += (_, _) => set(mi.IsChecked);
        return mi;
    }

    public void ForceClose()
    {
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _zorderTimer?.Stop();
        _zorderTimer = null;
        view.StopTimers();

        if (_winEventHook != IntPtr.Zero)
        {
            UnhookWinEvent(_winEventHook);
            _winEventHook = IntPtr.Zero;
        }
        _winEventProc = null;

        MediaService.Instance.PropertyChanged -= OnMedia;
        LyricsService.Instance.PropertyChanged -= OnLyrics;
        TranslationService.Instance.PropertyChanged -= OnTranslation;
        if (App.Instance != null)
        {
            App.Instance.AccentChanged -= OnAccent;
            App.Instance.ConfigChanged -= OnConfigChanged;
        }
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

        base.OnClosed(e);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!_modeApplied || _closed) return;
        if (App.Config.chipMode == "taskbar")
        {
            Dispatcher.InvokeAsync(async () =>
            {
                if (!_closed)
                    await ApplyWindowModeAsync();
            });
        }
        else
        {
            view.InvalidateMeasure();
        }
    }

    public void ResetPosition()
    {
        if (App.Config.chipMode == "taskbar")
        {
            App.Config.taskbarX = null;
            App.Config.taskbarAutoFit = true;
            App.Config.Save();
            _ = ApplyWindowModeAsync();
            Logger.Log("chip position reset to taskbar default");
        }
        else
        {
            var wa = ScreenHelper.GetPrimaryWorkingAreaDip(this);
            double w = ActualWidth > 10 ? ActualWidth : 200;
            Left = wa.Left + (wa.Width - w) / 2.0;
            Top = wa.Top + 6;
            SavePosition();
            Logger.Log($"chip position reset to primary center: ({Left:F0},{Top:F0})");
        }
    }

    private void OnDisplaySettingsChanged(object sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(async () =>
        {
            if (_closed) return;
            if (App.Config.chipMode == "taskbar")
            {
                await ApplyWindowModeAsync();
            }
            else
            {
                double w = ActualWidth > 10 ? ActualWidth : 200;
                double h = ActualHeight > 10 ? ActualHeight : 40;
                var rect = new Rect(Left, Top, w, h);
                if (!ScreenHelper.IntersectsAnyScreen(this, rect))
                {
                    var wa = ScreenHelper.GetPrimaryWorkingAreaDip(this);
                    Left = wa.Left + (wa.Width - w) / 2.0;
                    Top = wa.Top + 6;
                    SavePosition();
                    Logger.Log($"chip recovered after display settings change: ({Left:F0},{Top:F0})");
                }
                else
                {
                    EdgeSnap();
                    SavePosition();
                }
            }
        });
    }

    /// Jump to the top of the topmost band (above the taskbar) without activating.
    private const uint SWP_NOACTIVATE = 0x10;
    private const uint SWP_NOZORDER = 0x4;

    public static bool ShouldChipBeTopmost(AppConfig c)
        => c == null || c.chipMode == "taskbar" || c.alwaysOnTop;

    private void ApplyTopmostState(IntPtr hwnd = default)
    {
        bool wantTopmost = ShouldChipBeTopmost(App.Config);
        Topmost = wantTopmost;
        if (hwnd == IntPtr.Zero) hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetWindowPos(hwnd, wantTopmost ? HWND_TOPMOST : HWND_NOTOPMOST,
                0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    public void ReassertTopmost()
    {
        if (!ShouldChipBeTopmost(App.Config) || App.Config.chipMode != "taskbar" || App.Config.embedTaskbar || !IsVisible) return;
        var helper = new WindowInteropHelper(this);
        var hwnd = helper.Handle;
        if (hwnd == IntPtr.Zero) return;

        var shell = FindWindowW("Shell_TrayWnd", null);
        if (shell != IntPtr.Zero && helper.Owner != shell)
        {
            try { helper.Owner = shell; } catch { }
        }

        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    // ── window placement ─────────────────────────────────────────────────────
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string cls, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint flags);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr h, int idx);
    [DllImport("user32.dll")] private static extern int SetWindowLongW(IntPtr h, int idx, int val);
    [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int L, T, R, B; }

    private const int GWL_EXSTYLE = -20;
    private const int GWL_STYLE = -16;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const int WS_EX_TRANSPARENT = 0x20;
    private const int WS_CHILD = 0x40000000;
    private const uint SWP_NOMOVE = 0x2, SWP_NOSIZE = 0x1, SWP_FRAMECHANGED = 0x20;

    public static bool ShouldChipBeClickThrough(AppConfig c)
        => c != null && c.chipMode != "taskbar" && c.clickThrough;

    private void ApplyWindowStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int ex = GetWindowLongW(hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW;
        if (ShouldChipBeClickThrough(App.Config))
        {
            ex |= WS_EX_TRANSPARENT;
            view.SetHover(false);
        }
        else
        {
            ex &= ~WS_EX_TRANSPARENT;
        }
        SetWindowLongW(hwnd, GWL_EXSTYLE, ex);
    }

    private Rect TaskbarRect()
    {
        var shell = FindWindowW("Shell_TrayWnd", null);
        if (shell == IntPtr.Zero) return Rect.Empty;
        if (!GetWindowRect(shell, out var r)) return Rect.Empty;
        return new Rect(r.L, r.T, r.R - r.L, r.B - r.T);
    }

    private Rect TrayNotifyRect(IntPtr shell)
    {
        var notify = FindWindowExW(shell, IntPtr.Zero, "TrayNotifyWnd", null);
        if (notify == IntPtr.Zero) return Rect.Empty;
        if (!GetWindowRect(notify, out var r)) return Rect.Empty;
        return new Rect(r.L, r.T, r.R - r.L, r.B - r.T);
    }

    private void DetachFromTaskbar(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        SetParent(hwnd, IntPtr.Zero);
        int st = GetWindowLongW(hwnd, GWL_STYLE);
        SetWindowLongW(hwnd, GWL_STYLE, st & ~WS_CHILD);
        int ex = GetWindowLongW(hwnd, GWL_EXSTYLE);
        SetWindowLongW(hwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW);
        var helper = new WindowInteropHelper(this);
        if (helper.Owner != IntPtr.Zero)
        {
            try { helper.Owner = IntPtr.Zero; } catch { }
        }
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    public static (int xPx, int yPx, int wPx, int hPx) ComputeEmbedClientRect(
        double xDip, Rect taskbarRect, double scale, double chipDipW, double targetH)
    {
        double safeScale = scale > 0 ? scale : 1.0;
        double chipPhysW = chipDipW * safeScale;
        int xPx = (int)Math.Max(0, Math.Round(xDip * safeScale - taskbarRect.Left));
        int hPx = (int)Math.Max(1, Math.Min(Math.Max(1, taskbarRect.Height - 4), Math.Round(targetH * safeScale)));
        int yPx = (int)Math.Max(0, Math.Round((taskbarRect.Height - hPx) / 2.0));
        int wPx = (int)Math.Max(1, Math.Round(chipPhysW));
        return (xPx, yPx, wPx, hPx);
    }

    /// Switch between floating and taskbar placement (TrafficMonitor Win11 overlay,
    /// optional Win10-style embed). Called after config changes and at startup.
    private async Task ApplyWindowModeAsync()
    {
        if (!_modeApplied || _closed) return;      // wait for SourceInitialized
        await _modeLock.WaitAsync();
        try
        {
            if (!_modeApplied || _closed) return;
            await ApplyWindowModeCoreAsync();
        }
        finally
        {
            _modeLock.Release();
        }
    }

    private async Task ApplyWindowModeCoreAsync()
    {
        _lastWindowModeTuple = (App.Config.chipMode, App.Config.taskbarAlign, App.Config.taskbarAutoFit, App.Config.embedTaskbar, App.Config.taskbarBlend);
        var hwnd = new WindowInteropHelper(this).Handle;
        ApplyWindowStyle();

        if (App.Config.chipMode != "taskbar")
        {
            _taskbarRect = Rect.Empty;
            DetachFromTaskbar(hwnd);
            EnsureZorderTimer();
            ApplyTopmostState(hwnd);
            SizeToContent = SizeToContent.WidthAndHeight;
            Height = double.NaN;
            Width = double.NaN;
            ApplyChipContainerStyle();
            view.SetTaskbarConstraints(false, 48);
            await PlaceDefaultAsync();
            return;
        }

        var shell = FindWindowW("Shell_TrayWnd", null);
        if (shell == IntPtr.Zero)
        {
            Logger.Log("taskbar mode: Shell_TrayWnd not found, staying floating");
            _taskbarRect = Rect.Empty;
            DetachFromTaskbar(hwnd);
            ApplyTopmostState(hwnd);
            SizeToContent = SizeToContent.WidthAndHeight;
            Height = double.NaN;
            Width = double.NaN;
            ApplyChipContainerStyle(forceFloating: true);
            return;
        }
        _taskbarRect = TaskbarRect();
        _trayNotifyRect = TrayNotifyRect(shell);
        double scale = ScreenHelper.GetDpiScaleForPhysicalRect(_taskbarRect).sx;
        if (scale <= 0) scale = 1.0;

        double barH = _taskbarRect.Height / scale;
        double targetH = Math.Max(28, Math.Round(barH));

        if (App.Config.embedTaskbar)
        {
            // Win10-style true embed — Win11 accepts it unreliably; opt-in only.
            var helper = new WindowInteropHelper(this);
            if (helper.Owner != IntPtr.Zero)
            {
                try { helper.Owner = IntPtr.Zero; } catch { }
            }
            SizeToContent = SizeToContent.Manual;
            Height = targetH;
            view.SetTaskbarConstraints(true, targetH);
            ApplyChipContainerStyle(refreshDisplay: false);
            double embedDipW = !double.IsNaN(view.Width) && view.Width > 0 ? view.Width : (ActualWidth > 10 ? ActualWidth : 344);
            Width = embedDipW;
            SetParent(hwnd, shell);
            int style = GetWindowLongW(hwnd, GWL_STYLE);
            SetWindowLongW(hwnd, GWL_STYLE, style | WS_CHILD);
            SetWindowLongW(hwnd, GWL_EXSTYLE, GetWindowLongW(hwnd, GWL_EXSTYLE) & ~WS_EX_TOOLWINDOW);

            double chipPhysW = embedDipW * scale;
            double xDip = TaskbarXDip(_taskbarRect, scale, chipPhysW);
            var (xPx, yPx, wPx, hPx) = ComputeEmbedClientRect(xDip, _taskbarRect, scale, embedDipW, targetH);
            SetWindowPos(hwnd, IntPtr.Zero, xPx, yPx, wPx, hPx,
                SWP_FRAMECHANGED | SWP_NOZORDER | SWP_NOACTIVATE);
            Logger.Log("taskbar mode: embedded via SetParent");
            return;
        }

        // Overlay mode: topmost tool window riding on the taskbar (Win11-safe).
        SetParent(hwnd, IntPtr.Zero);
        int st = GetWindowLongW(hwnd, GWL_STYLE);
        SetWindowLongW(hwnd, GWL_STYLE, st & ~WS_CHILD);
        SetWindowLongW(hwnd, GWL_EXSTYLE, GetWindowLongW(hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW);
        if (shell != IntPtr.Zero)
        {
            try { new WindowInteropHelper(this).Owner = shell; } catch { }
        }
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);

        SizeToContent = SizeToContent.Manual;
        Topmost = true;
        Height = targetH;
        view.SetTaskbarConstraints(true, targetH);
        ApplyChipContainerStyle(refreshDisplay: false);
        double chipDipW = !double.IsNaN(view.Width) && view.Width > 0 ? view.Width : (ActualWidth > 10 ? ActualWidth : 344);
        Width = chipDipW;
        Top = _taskbarRect.Top / scale + Math.Max(0, (barH - Height) / 2.0);
        Left = (App.Config.taskbarAutoFit
            ? await AutoFitXAsync(chipDipW)
            : null) ?? TaskbarXDip(_taskbarRect, scale, chipDipW * scale);
        EnsureZorderTimer();
        CenterOnTaskbar();
        Logger.Log($"taskbar mode: overlay bar={_taskbarRect.Width:F0}x{_taskbarRect.Height:F0} " +
                   $"chip=({Left:F0},{Top:F0}) {ActualWidth:F0}x{ActualHeight:F0}");
    }

    // ── auto-fit: find the widest free gap on the taskbar ────────────────────
    // Renders the taskbar's OWN content via PrintWindow(PW_RENDERFULLCONTENT) —
    // our window is not part of that render — then scans columns for occupied
    // pixels (pinned icons, Win11 media card) and picks a gap. TrafficMonitor's
    // Win11 approach: position into free space instead of blindly overlapping.
    // scan state (built by BuildScan, consumed by ChooseX / SpanOccupied)
    private bool[] _occ;
    private int _occW;
    private Rect _occBar;
    private double _occScale;

    /// Render the taskbar's own content and build the occupied-column map.
    /// PW_RENDERFULLCONTENT on Win11 composites asynchronously — a raced frame can
    /// come back empty, so callers must treat an all-free scan as invalid.
    /// Runs PrintWindow and histogram scanning on a background thread with a 2-second timeout.
    private async Task<bool> BuildScanAsync()
    {
        try
        {
            var shell = FindWindowW("Shell_TrayWnd", null);
            if (shell == IntPtr.Zero) return false;
            var bar = TaskbarRect();
            if (bar.IsEmpty || bar.Width < 60 || bar.Height < 16) return false;
            _trayNotifyRect = TrayNotifyRect(shell);
            double scale = ScreenHelper.GetDpiScaleForPhysicalRect(bar).sx;
            if (scale <= 0) scale = 1.0;

            int bw = (int)bar.Width, bh = (int)bar.Height;
            var notifyRect = _trayNotifyRect;

            var scanTask = Task.Run(() =>
            {
                using var bmp = new System.Drawing.Bitmap(bw, bh);
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    var hdc = g.GetHdc();
                    try
                    {
                        PrintWindow(shell, hdc, 2);   // PW_RENDERFULLCONTENT: includes XAML content
                    }
                    finally
                    {
                        g.ReleaseHdc(hdc);
                    }
                }

                int usableW = notifyRect.IsEmpty ? bw : (int)(notifyRect.Left - bar.Left);
                usableW = Math.Min(usableW, bw);
                if (usableW < 20) return (false, (bool[])null, 0, bar, scale);

                var rect = new System.Drawing.Rectangle(0, 0, bw, bh);
                var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly,
                                        System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                var px = new byte[data.Stride * bh];
                Marshal.Copy(data.Scan0, px, 0, px.Length);
                bmp.UnlockBits(data);
                int stride = data.Stride;
                byte R(int x, int y) => px[y * stride + x * 3 + 2];
                byte G(int x, int y) => px[y * stride + x * 3 + 1];
                byte B(int x, int y) => px[y * stride + x * 3];

                // dominant background color (quantized histogram)
                var hist = new Dictionary<int, int>();
                for (int x = 0; x < usableW; x += 6)
                    for (int y = 4; y < bh - 4; y += 10)
                    {
                        int key = (R(x, y) >> 3 << 10) | (G(x, y) >> 3 << 5) | (B(x, y) >> 3);
                        hist[key] = hist.TryGetValue(key, out var n) ? n + 1 : 1;
                    }
                if (hist.Count == 0) return (false, (bool[])null, 0, bar, scale);
                var dom = hist.OrderByDescending(kv => kv.Value).First().Key;
                int dr = ((dom >> 10) & 31) << 3, dg = ((dom >> 5) & 31) << 3, db = (dom & 31) << 3;

                // occupied columns: any sampled pixel deviating from the background
                var occ = new bool[usableW];
                int occupied = 0;
                for (int x = 0; x < usableW; x++)
                    for (int y = 5; y < bh - 5; y += 6)
                    {
                        if (Math.Abs(R(x, y) - dr) + Math.Abs(G(x, y) - dg) + Math.Abs(B(x, y) - db) > 46)
                        {
                            occ[x] = true;
                            occupied++;
                            break;
                        }
                    }

                // raced/empty render guard: a healthy taskbar always shows icons
                if (occupied < 10) return (false, (bool[])null, 0, bar, scale);

                return (true, occ, usableW, bar, scale);
            });

            var completedTask = await Task.WhenAny(scanTask, Task.Delay(2000));
            if (completedTask != scanTask)
            {
                Logger.Log("autofit scan timed out after 2000ms");
                return false;
            }

            var (success, occResult, usableWResult, barResult, scaleResult) = await scanTask;
            if (!success) return false;

            _occ = occResult;
            _occW = usableWResult;
            _occBar = barResult;
            _occScale = scaleResult;
            return true;
        }
        catch (Exception ex)
        {
            Logger.Log($"autofit scan failed: {ex.Message}");
            return false;
        }
    }

    private double? ChooseX(double chipDipW)
    {
        if (_occ == null) return null;
        int chipWpx = (int)Math.Ceiling(chipDipW * _occScale);
        if (chipWpx <= 0 || _occW < chipWpx) return null;

        var runs = new List<(int s, int e)>();
        int start = -1;
        for (int x = 0; x < _occW; x++)
        {
            if (!_occ[x]) { if (start < 0) start = x; }
            else if (start >= 0) { runs.Add((start, x)); start = -1; }
        }
        if (start >= 0) runs.Add((start, _occW));

        var candidates = runs.Where(r => r.e - r.s >= chipWpx + 8).ToList();
        if (candidates.Count == 0) return null;

        bool alignLeft = App.Config.taskbarAlign == "left";
        var (s0, e0) = alignLeft
            ? candidates.First()
            : candidates.Last();
        int leftPx = alignLeft
            ? s0 + 4
            : Math.Max(s0 + 4, e0 - chipWpx - 4);
        return (_occBar.Left + leftPx) / _occScale;
    }

    /// Does anything occupy the chip's current span (or spill into the tray)?
    private bool SpanOccupied(double leftDip, double widthDip)
    {
        if (_occ == null) return false;
        int s = Math.Clamp((int)((leftDip - _occBar.Left) * _occScale), 0, _occW - 1);
        int e = Math.Clamp((int)((leftDip + widthDip - _occBar.Left) * _occScale), 0, _occW - 1);
        for (int x = s; x <= e; x++)
            if (_occ[x]) return true;
        if (!_trayNotifyRect.IsEmpty && (leftDip + widthDip) * _occScale > _trayNotifyRect.Left - 4)
            return true;
        return false;
    }

    private async Task<double?> AutoFitXAsync(double chipDipW)
    {
        if (!await BuildScanAsync()) return null;   // bad frame → no placement change
        return ChooseX(chipDipW);
    }

    // ── foreground-change hook: the taskbar re-orders the topmost band on every
    // activation (a single taskbar click buries the chip) — reassert instantly.
    private IntPtr _winEventHook;

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;

    private delegate void WinEventDelegate(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventDelegate proc, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    private WinEventDelegate _winEventProc;   // keep delegate alive

    private void HookForeground()
    {
        _winEventProc = OnForegroundChanged;
        _winEventHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _winEventProc, 0, 0, WINEVENT_OUTOFCONTEXT);
    }

    private void OnForegroundChanged(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (App.Config.chipMode != "taskbar") return;
        Dispatcher.BeginInvoke(ReassertTopmost, System.Windows.Threading.DispatcherPriority.Normal);
    }

    private void EnsureZorderTimer()
    {
        if (_zorderTimer == null)
        {
            _zorderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _zorderTimer.Tick += (_, _) => ZorderTick();
            _zorderTimer.Start();
        }
    }

    private void ZorderTick()
    {
        if (!_modeApplied || _closed) return;

        // taskbar mode: hold the chip above the taskbar band
        if (App.Config.chipMode == "taskbar" && !App.Config.embedTaskbar)
            ReassertTopmost();

        // fullscreen auto-hide (TrafficMonitor "hide in fullscreen" behavior)
        if (!App.Config.hideInFullscreen)
        {
            if (_fsHidden)
            {
                _fsHidden = false;
                if (!IsVisible)
                {
                    Show();
                    ReassertTopmost();
                }
                Logger.Log("hideInFullscreen disabled → chip restored");
            }
            return;
        }

        bool fs = QueryFullscreenState();
        if (fs && IsVisible)
        {
            _fsHidden = true;
            Hide();
            App.Instance?.HidePopup();
            Logger.Log("fullscreen detected → chip hidden");
        }
        else if (!fs && _fsHidden && !IsVisible)
        {
            _fsHidden = false;
            Show();
            ReassertTopmost();
            Logger.Log("fullscreen ended → chip restored");
        }
        else if (!fs && !_fsHidden && !IsVisible)
        {
            // self-heal: the chip should never be hidden outside the fullscreen path
            Show();
            ReassertTopmost();
            Logger.Log("self-heal: stray-hidden chip restored");
        }
    }

    // ── fullscreen detection (shell notification state) ──────────────────────
    private enum QUERY_USER_NOTIFICATION_STATE
    {
        QUNS_NOT_PRESENT = 1,
        QUNS_BUSY = 2,                    // full-screen app running (incl. browser F11/video)
        QUNS_RUNNING_D3D_FULL_SCREEN = 3,
        QUNS_PRESENTATION_MODE = 4,
        QUNS_ACCEPTS_NOTIFICATIONS = 5,
        QUNS_QUIET_TIME = 6,
        QUNS_APP = 7,
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out QUERY_USER_NOTIFICATION_STATE pquns);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr h, StringBuilder sb, int max);

    private static bool QueryFullscreenState()
    {
        try
        {
            if (SHQueryUserNotificationState(out var s) != 0) return false;
            switch (s)
            {
                case QUERY_USER_NOTIFICATION_STATE.QUNS_NOT_PRESENT:
                case QUERY_USER_NOTIFICATION_STATE.QUNS_ACCEPTS_NOTIFICATIONS:
                    return false;
                case QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN:
                case QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE:
                case QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY:
                default:
                    return IsForegroundRealFullscreen();
            }
        }
        catch { return false; }
    }

    private static bool IsForegroundRealFullscreen()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;

        GetWindowThreadProcessId(fg, out uint fgPid);
        if (fgPid != 0)
        {
            if (fgPid == (uint)Environment.ProcessId) return false;

            var shell = FindWindowW("Shell_TrayWnd", null);
            if (shell != IntPtr.Zero)
            {
                GetWindowThreadProcessId(shell, out uint shellPid);
                if (fgPid == shellPid) return false;
            }

            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById((int)fgPid);
                string name = proc.ProcessName;
                if (name.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("ShellHost", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            catch { }
        }

        var cls = new StringBuilder(128);
        if (GetClassNameW(fg, cls, 128) == 0) return false;
        var c = cls.ToString();
        if (c.StartsWith("Windows.UI.Core.CoreWindow") ||       // shell flyouts
            c.StartsWith("XamlExplorerHost") ||
            c.StartsWith("TopLevelWindowForOverlappedXaml") ||
            c.StartsWith("ControlCenterWindow") ||
            c.StartsWith("Xaml_WindowedPopupClass") ||
            c.StartsWith("Windows.UI.Composition") ||
            c.StartsWith("PopupHost") ||
            c == "Shell_TrayWnd" ||
            c == "Shell_SecondaryTrayWnd" ||
            c == "Progman" ||
            c == "WorkerW") return false;

        int style = GetWindowLongW(fg, GWL_STYLE);
        // Standard windows with caption/title bar are not fullscreen surfaces covering the taskbar
        if ((style & 0x00C00000 /* WS_CAPTION */) == 0x00C00000)
            return false;

        if (!GetWindowRect(fg, out RECT r)) return false;
        var bounds = System.Windows.Forms.Screen.FromHandle(fg).Bounds;
        return IsRectCoveringBounds(r.L, r.T, r.R, r.B, bounds);
    }

    public static bool IsRectCoveringBounds(int left, int top, int right, int bottom, System.Drawing.Rectangle bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return false;
        return left <= bounds.Left + 8 &&
               top <= bounds.Top + 8 &&
               right >= bounds.Right - 8 &&
               bottom >= bounds.Bottom - 8;
    }

    private double TaskbarXDip(Rect bar, double scale, double chipPhysW)
    {
        if (App.Config.taskbarX.HasValue)
            return Math.Clamp(App.Config.taskbarX.Value, bar.Left / scale + 2,
                RightLimitDip(bar, scale, chipPhysW));
        return App.Config.taskbarAlign == "left"
            ? bar.Left / scale + 8
            : RightLimitDip(bar, scale, chipPhysW);
    }

    private double RightLimitDip(Rect bar, double scale, double chipPhysW)
    {
        double maxPhys = _trayNotifyRect.IsEmpty ? bar.Right : _trayNotifyRect.Left;
        return (maxPhys - chipPhysW - 4) / scale;
    }

    private async Task PlaceDefaultAsync()
    {
        if (App.Config.chipMode == "taskbar")
        {
            await ApplyWindowModeAsync();   // positions on the bar
            return;
        }

        var wa = ScreenHelper.GetPrimaryWorkingAreaDip(this);
        double w = ActualWidth > 10 ? ActualWidth : 200;
        double h = ActualHeight > 10 ? ActualHeight : 40;

        if (!App.Config.chipX.HasValue || !App.Config.chipY.HasValue)
        {
            Left = wa.Left + (wa.Width - w) / 2.0;
            Top = wa.Top + 6;
        }
        else
        {
            var savedRect = new Rect(App.Config.chipX.Value, App.Config.chipY.Value, w, h);
            if (ScreenHelper.IntersectsAnyScreen(this, savedRect))
            {
                Left = App.Config.chipX.Value;
                Top = App.Config.chipY.Value;
            }
            else
            {
                Logger.Log($"saved chip position ({App.Config.chipX.Value:F0},{App.Config.chipY.Value:F0}) is off-screen; recentering on primary");
                Left = wa.Left + (wa.Width - w) / 2.0;
                Top = wa.Top + 6;
                SavePosition();
            }
        }
    }

    /// Background that is INVISIBLE but hit-testable: AllowsTransparency windows
    /// pass clicks through fully transparent (alpha=0) pixels at the win32 layer,
    /// so a fully transparent chip background made the chip click-through (drag
    /// broken). Alpha=1 is imperceptible yet solid to hit-testing.
    private static readonly Brush ClickThroughGuard =
        new SolidColorBrush(System.Windows.Media.Color.FromArgb(1, 0, 0, 0));

    /// Taskbar blend mode: no visible chip background — text rides directly on the
    /// bar (TrafficMonitor-style) over an alpha-1 hit-test guard.
    private Brush ResolveChipBackground()
    {
        if (App.Config.chipMode == "taskbar" && App.Config.taskbarBlend)
            return ClickThroughGuard;
        return App.Config.transparentBackground
            ? ClickThroughGuard
            : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#14151B"));
    }

    private void ApplyChipContainerStyle(bool forceFloating = false, bool refreshDisplay = true)
    {
        var bar = _taskbarRect.IsEmpty ? TaskbarRect() : _taskbarRect;
        bool isTaskbar = !forceFloating && App.Config.chipMode == "taskbar" && !bar.IsEmpty;
        bool blend = (isTaskbar && App.Config.taskbarBlend) || App.Config.transparentBackground;
        chipBg.Background = ResolveChipBackground();
        chipBg.BorderBrush = blend ? Brushes.Transparent : new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
        chipBg.BorderThickness = blend ? new Thickness(0) : new Thickness(1);
        chipBg.CornerRadius = new CornerRadius(12);
        chipBg.ClipToBounds = true;

        if (isTaskbar)
        {
            double scale = ScreenHelper.GetDpiScaleForPhysicalRect(bar).sx;
            if (scale <= 0) scale = 1.0;
            double barH = bar.Height / scale;
            double targetH = Math.Clamp(barH - 4, 28, 40);

            view.Height = targetH;
            view.SetTaskbarConstraints(true, targetH, refreshDisplay);
            double chipW = !double.IsNaN(view.Width) && view.Width > 0 ? view.Width : 344;
            chipBg.Width = chipW;
            chipBg.Height = targetH;
            chipBg.HorizontalAlignment = HorizontalAlignment.Left;
            chipBg.VerticalAlignment = VerticalAlignment.Center;
            Width = chipW;
            Height = targetH;
        }
        else
        {
            chipBg.Width = double.NaN;
            chipBg.Height = double.NaN;
            chipBg.HorizontalAlignment = HorizontalAlignment.Stretch;
            chipBg.VerticalAlignment = VerticalAlignment.Center;
            view.SetTaskbarConstraints(false, 48, refreshDisplay);
        }
    }

    private void SyncTaskbarWidth()
    {
        if (App.Config.chipMode == "taskbar" && !_taskbarRect.IsEmpty && !double.IsNaN(view.Width) && view.Width > 0)
        {
            if (Math.Abs(chipBg.Width - view.Width) > 0.5)
                chipBg.Width = view.Width;
            if (Math.Abs(Width - view.Width) > 0.5)
                Width = view.Width;
        }
    }

    private void SavePosition()
    {
        if (App.Config.chipMode == "taskbar")
        {
            App.Config.taskbarX = Left;
        }
        else
        {
            App.Config.chipX = Left;
            App.Config.chipY = Top;
        }
        App.Config.Save();
    }

    /// Vertical anchoring: centered within the taskbar band (constant height so
    /// the chip and album art never jump down or clip off the screen).
    /// Clamps horizontal position so the chip never bleeds over the screen edges.
    private void CenterOnTaskbar()
    {
        if (App.Config.chipMode != "taskbar" || App.Config.embedTaskbar || _taskbarRect.IsEmpty) return;
        double scale = ScreenHelper.GetDpiScaleForPhysicalRect(_taskbarRect).sx;
        if (scale <= 0) scale = 1.0;
        double barH = _taskbarRect.Height / scale;
        if (double.IsNaN(Height))
            Height = Math.Clamp(barH - 4, 28, 40);
        Top = _taskbarRect.Top / scale + Math.Max(0, (barH - Height) / 2.0);

        double barLeft = _taskbarRect.Left / scale;
        double barRight = _taskbarRect.Right / scale;
        if (ActualWidth > 0 && barRight > barLeft)
        {
            if (Left + ActualWidth > barRight - 4)
                Left = Math.Max(barLeft + 4, barRight - ActualWidth - 4);
            if (Left < barLeft + 4)
                Left = barLeft + 4;
        }
    }

    private void EdgeSnap()
    {
        if (!App.Config.chipEdgeSnap) return;
        var wa = ScreenHelper.GetWorkingAreaDip(this);
        var (snapLeft, snapTop) = ScreenHelper.SnapToEdges(wa, Left, Top, ActualWidth, ActualHeight);
        Left = snapLeft;
        Top = snapTop;
    }

    // ── service events ───────────────────────────────────────────────────────
    private void OnMedia(object sender, PropertyChangedEventArgs e) =>
        Dispatcher.Invoke(() => { if (!_closed) view.OnMediaPropertyChanged(e.PropertyName); });

    private void OnLyrics(object sender, PropertyChangedEventArgs e) =>
        Dispatcher.Invoke(() => { if (!_closed) view.OnLyricsPropertyChanged(e.PropertyName); });

    private void OnTranslation(object sender, PropertyChangedEventArgs e) =>
        Dispatcher.Invoke(() => { if (!_closed) view.OnTranslationPropertyChanged(e.PropertyName); });

    private void OnAccent() =>
        Dispatcher.Invoke(() =>
        {
            if (_closed) return;
            _accent = App.Instance.Accent;
            view.OnAccentChanged(_accent);
        });

    private (string mode, string align, bool autoFit, bool embed, bool blend)? _lastWindowModeTuple;

    private void OnConfigChanged() =>
        Dispatcher.InvokeAsync(async () =>
        {
            if (_closed) return;
            ApplyChipContainerStyle(refreshDisplay: false);
            ApplyWindowStyle();
            ApplyTopmostState();
            view.ApplyConfig();
            SyncTaskbarWidth();
            var tuple = (App.Config.chipMode, App.Config.taskbarAlign, App.Config.taskbarAutoFit, App.Config.embedTaskbar, App.Config.taskbarBlend);
            if (_lastWindowModeTuple == null || _lastWindowModeTuple.Value != tuple)
            {
                _lastWindowModeTuple = tuple;
                await ApplyWindowModeAsync();
            }
            CenterOnTaskbar();
        });

    // ── mouse semantics (CompactChip onClicked/onWheel port) ─────────────────
    private const double ResizeEdgeDip = 7.0;
    private bool _isResizing;
    private int _resizeDx; // -1 = left, 1 = right
    private int _resizeDy; // -1 = top, 1 = bottom
    private double _resizeStartScreenDipX;
    private double _resizeStartScreenDipY;
    private double _resizeStartLeft;
    private double _resizeStartTop;
    private double _resizeStartWidth;
    private double _resizeStartHeight;
    private double _resizeStartPanelW;
    private double _resizeStartLyricsW;
    private bool _resizeHasTrackInfo;
    private bool _resizeShowLyrics;

    private bool CanHoverResize() =>
        App.Config != null && App.Config.chipMode != "taskbar" && ActualWidth > 20 && ActualHeight > 20;

    private (int dx, int dy) HitTestResizeEdges(Point localPt)
    {
        if (!CanHoverResize()) return (0, 0);
        int dx = localPt.X <= ResizeEdgeDip ? -1 : (localPt.X >= ActualWidth - ResizeEdgeDip ? 1 : 0);
        int dy = localPt.Y <= ResizeEdgeDip ? -1 : (localPt.Y >= ActualHeight - ResizeEdgeDip ? 1 : 0);
        return (dx, dy);
    }

    private static Cursor CursorForEdges(int dx, int dy) => (dx, dy) switch
    {
        (-1, -1) or (1, 1) => Cursors.SizeNWSE,
        (1, -1) or (-1, 1) => Cursors.SizeNESW,
        (not 0, 0) => Cursors.SizeWE,
        (0, not 0) => Cursors.SizeNS,
        _ => Cursors.Arrow,
    };

    private (double sx, double sy) GetDpiScale()
    {
        var src = PresentationSource.FromVisual(this);
        double sx = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double sy = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
        return (sx > 0 ? sx : 1.0, sy > 0 ? sy : 1.0);
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        if (_isResizing && App.Config != null)
        {
            var (sx, sy) = GetDpiScale();
            var screenPt = PointToScreen(e.GetPosition(this));
            double curScreenDipX = screenPt.X / sx;
            double curScreenDipY = screenPt.Y / sy;

            bool changed = false;
            if (_resizeDx != 0)
            {
                double deltaW = _resizeDx == 1
                    ? (curScreenDipX - _resizeStartScreenDipX)
                    : (_resizeStartScreenDipX - curScreenDipX);
                var (newPanel, newLyrics) = ChipView.ComputeResizedCaps(
                    App.Config, _resizeHasTrackInfo, _resizeShowLyrics,
                    _resizeStartPanelW, _resizeStartLyricsW, deltaW);
                if (App.Config.floatingPanelWidth != newPanel || App.Config.floatingLyricsWidth != newLyrics)
                {
                    App.Config.floatingPanelWidth = newPanel;
                    App.Config.floatingLyricsWidth = newLyrics;
                    changed = true;
                }
            }

            if (_resizeDy != 0)
            {
                double deltaH = _resizeDy == 1
                    ? (curScreenDipY - _resizeStartScreenDipY)
                    : (_resizeStartScreenDipY - curScreenDipY);
                int newH = ChipView.ComputeResizedHeight(App.Config, _resizeStartHeight, deltaH);
                if (App.Config.chipHeight != newH)
                {
                    App.Config.chipHeight = newH;
                    changed = true;
                }
            }

            if (changed)
            {
                view.ApplyConfig();
                view.UpdateLayout();
                if (_resizeDx == -1)
                {
                    double newW = ChipView.ComputeLayoutGeometry(
                        App.Config, false, 48, _resizeHasTrackInfo, _resizeShowLyrics).Width;
                    Left = _resizeStartLeft + (_resizeStartWidth - newW);
                }
                if (_resizeDy == -1)
                {
                    double newH = !double.IsNaN(view.Height) && view.Height > 0 ? view.Height : view.ActualHeight;
                    if (newH > 0)
                        Top = _resizeStartTop + (_resizeStartHeight - newH);
                }
            }

            e.Handled = true;
            return;
        }

        var (hx, hy) = HitTestResizeEdges(e.GetPosition(this));
        Cursor = CursorForEdges(hx, hy);
        base.OnPreviewMouseMove(e);
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!_isResizing && App.Config != null)
        {
            var localPt = e.GetPosition(this);
            var (dx, dy) = HitTestResizeEdges(localPt);
            if (dx != 0 || dy != 0)
            {
                var (sx, sy) = GetDpiScale();
                var screenPt = PointToScreen(localPt);
                _isResizing = true;
                _resizeDx = dx;
                _resizeDy = dy;
                _resizeStartScreenDipX = screenPt.X / sx;
                _resizeStartScreenDipY = screenPt.Y / sy;
                _resizeStartLeft = Left;
                _resizeStartTop = Top;
                _resizeStartWidth = ActualWidth;
                _resizeStartHeight = ActualHeight;
                _resizeStartPanelW = App.Config.floatingPanelWidth ?? App.Config.maxPanelWidth;
                _resizeStartLyricsW = App.Config.floatingLyricsWidth ?? App.Config.maxLyricsWidth;
                (_resizeHasTrackInfo, _resizeShowLyrics) = view.GetVisibleSectionFlags();
                CaptureMouse();
                Cursor = CursorForEdges(dx, dy);
                e.Handled = true;
                return;
            }
        }
        base.OnPreviewMouseLeftButtonDown(e);
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_isResizing)
        {
            FinishHoverResize();
            e.Handled = true;
            return;
        }
        base.OnPreviewMouseLeftButtonUp(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_isResizing)
            FinishHoverResize();
        base.OnLostMouseCapture(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (!_isResizing)
            Cursor = Cursors.Arrow;
        base.OnMouseLeave(e);
    }

    private void FinishHoverResize()
    {
        _isResizing = false;
        _resizeDx = 0;
        _resizeDy = 0;
        if (IsMouseCaptured) ReleaseMouseCapture();
        var (hx, hy) = HitTestResizeEdges(Mouse.GetPosition(this));
        Cursor = CursorForEdges(hx, hy);
        EdgeSnap();
        SavePosition();
        App.Config?.Save();
        App.Instance?.NotifyConfigChanged();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.Handled) { base.OnMouseLeftButtonDown(e); return; }

        e.Handled = true;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            MediaService.Instance.Raise();
            return;
        }

        var before = new Point(Left, Top);
        bool taskbar = App.Config.chipMode == "taskbar" && !_taskbarRect.IsEmpty;
        Logger.LogVerbose($"chip drag attempt: before=({before.X:F0},{before.Y:F0}) taskbar={taskbar}");
        try { DragMove(); }
        catch (InvalidOperationException ex)
        {
            Logger.Log($"DragMove threw: {ex.Message}");
            return;
        }
        var after = new Point(Left, Top);
        Logger.LogVerbose($"DragMove returned: after=({after.X:F0},{after.Y:F0})");

        if (Math.Abs(after.X - before.X) < 4 && Math.Abs(after.Y - before.Y) < 4)
        {
            App.Instance.OpenPopup();       // default branch: toggle popup
            return;
        }

        if (taskbar)
        {
            // vertical stays centered on the band; horizontal is UNLOCKED — the chip
            // can cross the tray/clock, widgets and other taskbar content freely
            CenterOnTaskbar();
            double scale = ScreenHelper.GetDpiScaleForPhysicalRect(_taskbarRect).sx;
            if (scale <= 0) scale = 1.0;
            double barLeft = _taskbarRect.Left / scale;
            double barRight = _taskbarRect.Right / scale;
            Left = Math.Clamp(Left, barLeft + 4, Math.Max(barLeft + 4, barRight - 4 - ActualWidth));
            // manual placement wins: stop auto-fit from re-flowing over the user
            _lastManualDrag = DateTime.UtcNow;
            if (App.Config.taskbarAutoFit)
            {
                App.Config.taskbarAutoFit = false;
                Logger.Log("taskbar autofit disabled by manual drag");
            }
        }
        else
        {
            EdgeSnap();
        }
        SavePosition();
        base.OnMouseLeftButtonDown(e);
    }

    // middle = play/pause, back = previous, forward = next (acceptedButtons port)
    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        switch (e.ChangedButton)
        {
            case MouseButton.Middle:
                e.Handled = true;
                MediaService.Instance.TogglePlayback();
                return;
            case MouseButton.XButton1:
                e.Handled = true;
                MediaService.Instance.Previous();
                return;
            case MouseButton.XButton2:
                e.Handled = true;
                MediaService.Instance.Next();
                return;
        }
        base.OnPreviewMouseDown(e);
    }

    // wheel = volume (or Ctrl+wheel = chip lyric font size)
    private System.Windows.Threading.DispatcherTimer _wheelFontSaveDebounce;

    private void AdjustChipLyricFontSize(int newSize)
    {
        if (App.Config == null) return;
        int clamped = Math.Clamp(newSize, 8, 72);
        if (App.Config.lyricsFontSize == clamped) return;
        App.Config.lyricsFontSize = clamped;
        view.ApplyConfig();
        _wheelFontSaveDebounce ??= CreateFontSaveDebounce();
        _wheelFontSaveDebounce.Stop();
        _wheelFontSaveDebounce.Start();
    }

    private System.Windows.Threading.DispatcherTimer CreateFontSaveDebounce()
    {
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            App.Config?.Save();
            App.Instance?.NotifyConfigChanged();
        };
        return t;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && App.Config != null)
        {
            if (e.Key is Key.OemPlus or Key.Add)
            {
                AdjustChipLyricFontSize(App.Config.lyricsFontSize + 1);
                e.Handled = true;
                return;
            }
            if (e.Key is Key.OemMinus or Key.Subtract)
            {
                AdjustChipLyricFontSize(App.Config.lyricsFontSize - 1);
                e.Handled = true;
                return;
            }
            if (e.Key is Key.D0 or Key.NumPad0)
            {
                AdjustChipLyricFontSize(12);
                e.Handled = true;
                return;
            }
        }
        base.OnPreviewKeyDown(e);
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && App.Config != null)
        {
            int stepDir = e.Delta > 0 ? 1 : -1;
            AdjustChipLyricFontSize(App.Config.lyricsFontSize + stepDir);
            e.Handled = true;
            return;
        }

        double delta = e.Delta;
        _wheelAccum += delta;
        double step = Math.Max(0.5, App.Config.volumeStep) / 100.0;
        if (step <= 0) step = 0.05;
        while (_wheelAccum >= 120)
        {
            _wheelAccum -= 120;
            MediaService.Instance.ChangeVolume(step);
        }
        while (_wheelAccum <= -120)
        {
            _wheelAccum += 120;
            MediaService.Instance.ChangeVolume(-step);
        }
        view.ShowVolumeHud(MediaService.Instance.Volume);
        e.Handled = true;
        base.OnPreviewMouseWheel(e);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        e.Handled = true;
        base.OnMouseWheel(e);
    }
}
