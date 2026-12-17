// language: C#, file: UI/SettingsWindow.xaml.cs, runtime: .NET 9 (WPF), target: Windows 10/11 x64
// Redesigned settings shell according to the Music Widget Redesign mockup specs:
// 1. Dimensions: 960x800, #131419 background, 12px corner radius, Inter / Segoe UI.
// 2. Sidebar: 200px width, #101116 background, 26x26 rounded square icon (#2B66E6) + "Stanza",
//    nav items (Appearance, Lyrics, Player, Data, 40px height, 8px radius, active #1F2130 with #fff text),
//    bottom footer "v2.4.13" dim text (#9AA0B4).
// 3. Main content area (Appearance tab):
//    - Header (22px bold) + subtitle.
//    - Live Preview Card (#1B1C24, radius 12px, padding 16px) with embedded live preview chip (344x48px).
//    - Layout Picker: 4 visual card buttons (Compact, Lyrics, Minimal, Karaoke).
//    - Section Cards: SHOW ON CHIP and CONTROLS AND PLACEMENT.
//    - Fonts, sizes and colours expandable card button.
// Every change saves immediately (Plasmoid cfg_* semantics) and notifies App.ConfigChangedReload.
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Stanza.Models;
using Stanza.Services;

namespace Stanza.UI;

public partial class SettingsWindow : Window
{
    private const int WmNcHitTest = 0x0084;
    private const int ResizeBorderDip = 7;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    private bool _loading = true;
    private bool _syncing = false;
    private bool _dirty = false;
    private bool _primaryKeyDirty = false;
    private bool _failoverKeyDirty = false;
    private bool _closed = false;
    private bool _confirmClearMine = false;
    private bool _confirmClearTranslations = false;
    private int _trueVal = 1;
    private readonly DispatcherTimer _saveDebounce = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _clearMineResetTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _clearTranslationsResetTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private DispatcherTimer _resetPlacementTimer;
    private readonly List<NumericField> _numericFields = new();
    private readonly Dictionary<TextBox, NumericField> _numericByBox = new();
    private readonly Dictionary<Slider, NumericField> _numericBySlider = new();

    private sealed record NumericField(
        TextBox Box,
        Slider Slider,
        double Default,
        double Min,
        double Max,
        bool IsDouble,
        Func<AppConfig, double> GetConfig,
        TextBox SiblingBox = null,
        Slider SiblingSlider = null);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public SettingsWindow()
    {
        InitializeComponent();
        Resources["AccentBrush"] = new SolidColorBrush(App.Instance?.Accent ?? (Color)ColorConverter.ConvertFromString("#FF2B66E6"));
        versionText.Text = "v" + App.VersionString;
        pathsText.Text = string.Join("\n",
            AppConfig.FilePath, AppConfig.FetchedCachePath, AppConfig.UserLyricsPath,
            AppConfig.TranslationsCachePath, AppConfig.AiKeyPath, Logger.Path);

        var fonts = System.Windows.Media.Fonts.SystemFontFamilies
            .Select(f => f.Source).OrderBy(s => s).ToList();
        foreach (var cb in new[] { titleFont, artistFont, lyricsFont })
        {
            cb.ItemsSource = fonts;
            cb.IsEditable = true;
            cb.AddHandler(System.Windows.Controls.TextBox.TextChangedEvent,
                new TextChangedEventHandler((_, _) => ChangedCore()), true);
            cb.LostKeyboardFocus += (_, _) => ChangedCore();
        }

        aiTargetLang.AddHandler(System.Windows.Controls.TextBox.TextChangedEvent,
            new TextChangedEventHandler((_, _) => ChangedCore()), true);
        aiTargetLang.LostKeyboardFocus += (_, _) => ChangedCore();

        aiModel.AddHandler(System.Windows.Controls.TextBox.TextChangedEvent,
            new TextChangedEventHandler((_, _) => ChangedCore()), true);
        aiModel.LostKeyboardFocus += (_, _) => ChangedCore();

        aiFailoverModel.AddHandler(System.Windows.Controls.TextBox.TextChangedEvent,
            new TextChangedEventHandler((_, _) => ChangedCore()), true);
        aiFailoverModel.LostKeyboardFocus += (_, _) => ChangedCore();

        preview.DemoMode = true;
        if (App.Instance != null)
        {
            App.Instance.ConfigChanged += OnConfigChangedLive;
            App.Instance.AccentChanged += OnAccentLive;
        }
        MediaService.Instance.PropertyChanged += OnMediaPropertyChanged;

        SourceInitialized += (_, _) =>
        {
            var src = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            src?.AddHook(WndProc);
        };

        Loaded += (_, _) =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                DwmSetWindowAttribute(hwnd, 20, ref _trueVal, sizeof(int));
            }
            catch { }
        };

        _saveDebounce.Tick += (_, _) => FlushSave();
        _clearMineResetTimer.Tick += (_, _) =>
        {
            _clearMineResetTimer.Stop();
            _confirmClearMine = false;
            if (btnClearMine != null) btnClearMine.Content = "Clear my lyrics";
        };
        _clearTranslationsResetTimer.Tick += (_, _) =>
        {
            _clearTranslationsResetTimer.Stop();
            _confirmClearTranslations = false;
            if (btnClearTranslations != null) btnClearTranslations.Content = "Clear AI translations";
        };
        StateChanged += (_, _) => UpdateMaximizeVisuals();

        InitNumericFields();
        LoadFromConfig();
        _loading = false;
        preview.ApplyConfig();
        preview.OnAccentChanged(App.Instance?.Accent ?? (Color)ColorConverter.ConvertFromString("#FF2B66E6"));
        FillLivePlayers();
        UpdateLayoutPickerState();
        UpdateFontsColorsSummary();
        UpdateLyricsAdvancedSummary();
        UpdateConditionalStates();
        UpdateMaximizeVisuals();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmNcHitTest && GetWindowRect(hwnd, out RECT r))
        {
            long lp = lParam.ToInt64();
            int x = unchecked((short)(lp & 0xFFFF));
            int y = unchecked((short)((lp >> 16) & 0xFFFF));
            double scale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            int borderPx = Math.Max(5, (int)Math.Ceiling(ResizeBorderDip * scale));
            int hit = PopupWindow.HitTestBorder(x, y, r.Left, r.Top, r.Right, r.Bottom, borderPx);
            if (hit != 1)
            {
                handled = true;
                return new IntPtr(hit);
            }
        }
        return IntPtr.Zero;
    }

    // ── Window Chrome & Drag ─────────────────────────────────────────────────
    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        DragMove();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void UpdateMaximizeVisuals()
    {
        bool max = WindowState == WindowState.Maximized;
        if (windowFrame != null)
        {
            windowFrame.CornerRadius = max ? new CornerRadius(0) : new CornerRadius(12);
            windowFrame.BorderThickness = max ? new Thickness(0) : new Thickness(1);
        }
        if (sidebarBorder != null)
            sidebarBorder.CornerRadius = max ? new CornerRadius(0) : new CornerRadius(12, 0, 0, 12);
        if (maximizeGlyph != null)
            maximizeGlyph.Text = max ? "\u2752" : "\u25A1";
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !raiseShortcut.IsKeyboardFocusWithin)
            Close();
    }

    // ── Navigation ───────────────────────────────────────────────────────────
    public void SelectTab(string tab)
    {
        var t = (tab ?? "").Trim().ToLowerInvariant();
        switch (t)
        {
            case "widget":
            case "appearance": navWidget.IsChecked = true; break;
            case "lyrics": navLyrics.IsChecked = true; break;
            case "translation": navTranslation.IsChecked = true; break;
            case "system":
            case "behavior":
            case "player":
            case "data":
            case "about": navSystem.IsChecked = true; break;
        }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        pageWidget.Visibility = navWidget.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        pageLyrics.Visibility = navLyrics.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        pageTranslation.Visibility = navTranslation.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        pageSystem.Visibility = navSystem.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── Quick Search ─────────────────────────────────────────────────────────
    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        settingsSearch.Text = "";
        settingsSearch.Focus();
    }

    private void SettingsSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        string q = (settingsSearch.Text ?? "").Trim();
        bool hasQuery = q.Length > 0;
        if (searchPlaceholder != null)
            searchPlaceholder.Visibility = hasQuery ? Visibility.Collapsed : Visibility.Visible;
        if (btnClearSearch != null)
            btnClearSearch.Visibility = hasQuery ? Visibility.Visible : Visibility.Collapsed;

        int wMatches = FilterPage(pageWidget, q);
        int lMatches = FilterPage(pageLyrics, q);
        int tMatches = FilterPage(pageTranslation, q);
        int sMatches = FilterPage(pageSystem, q);

        SetBadge(badgeWidget, hasQuery ? wMatches : 0);
        SetBadge(badgeLyrics, hasQuery ? lMatches : 0);
        SetBadge(badgeTranslation, hasQuery ? tMatches : 0);
        SetBadge(badgeSystem, hasQuery ? sMatches : 0);

        if (!hasQuery)
        {
            if (fontsColorsPanel != null) fontsColorsPanel.Visibility = Visibility.Collapsed;
            if (lyricsAdvancedPanel != null) lyricsAdvancedPanel.Visibility = Visibility.Collapsed;
            if (aiAdvancedPanel != null) aiAdvancedPanel.Visibility = Visibility.Collapsed;
            UpdateConditionalStates();
            return;
        }

        int activeMatches = navWidget.IsChecked == true ? wMatches
            : navLyrics.IsChecked == true ? lMatches
            : navTranslation.IsChecked == true ? tMatches
            : sMatches;

        if (activeMatches == 0)
        {
            if (wMatches > 0) navWidget.IsChecked = true;
            else if (lMatches > 0) navLyrics.IsChecked = true;
            else if (tMatches > 0) navTranslation.IsChecked = true;
            else if (sMatches > 0) navSystem.IsChecked = true;
        }
    }

    private static void SetBadge(TextBlock badge, int count)
    {
        if (badge == null) return;
        badge.Text = count > 0 ? $"({count})" : "";
        badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static int FilterPage(DependencyObject pageRoot, string query)
    {
        if (pageRoot == null) return 0;
        bool hasQuery = !string.IsNullOrEmpty(query);
        int matches = 0;

        foreach (var card in FindVisualChildren<Border>(pageRoot))
        {
            if (card.Style == Application.Current?.Resources["SettingsCard"] as Style ||
                card.Name is "fontsColorsPanel" or "lyricsAdvancedPanel" or "aiAdvancedPanel" or "rowAiConfig")
            {
                int cardMatches = 0;
                foreach (var row in FindVisualChildren<Grid>(card))
                {
                    if (row.Style != Application.Current?.Resources["SettingsRow"] as Style) continue;
                    bool hit = !hasQuery || ContainsText(row, query);
                    row.Visibility = hit ? Visibility.Visible : Visibility.Collapsed;
                    if (hit && hasQuery) cardMatches++;
                }
                if (cardMatches > 0)
                {
                    card.Visibility = Visibility.Visible;
                    matches += cardMatches;
                }
                else if (hasQuery && card.Name is not ("fontsColorsPanel" or "lyricsAdvancedPanel" or "aiAdvancedPanel"))
                {
                    bool wholeCardHit = ContainsText(card, query);
                    card.Visibility = wholeCardHit ? Visibility.Visible : Visibility.Collapsed;
                    if (wholeCardHit) matches++;
                }
                else if (hasQuery)
                {
                    card.Visibility = Visibility.Collapsed;
                }
                else
                {
                    card.Visibility = Visibility.Visible;
                }
            }
        }

        if (hasQuery && matches > 0 && pageRoot is FrameworkElement fe)
        {
            var aiBody = fe.FindName("aiBodyPanel") as UIElement;
            if (aiBody != null) aiBody.Visibility = Visibility.Visible;
        }
        return matches;
    }

    private static bool ContainsText(DependencyObject root, string query)
    {
        foreach (var tb in FindVisualChildren<TextBlock>(root))
        {
            if (!string.IsNullOrWhiteSpace(tb.Text) &&
                tb.Text.Contains(query, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        if (root == null) yield break;
        if (root is Panel p)
        {
            foreach (UIElement child in p.Children)
            {
                if (child is T match) yield return match;
                foreach (var sub in FindVisualChildren<T>(child)) yield return sub;
            }
        }
        else if (root is Border b && b.Child != null)
        {
            if (b.Child is T match) yield return match;
            foreach (var sub in FindVisualChildren<T>(b.Child)) yield return sub;
        }
        else if (root is ContentControl cc && cc.Content is DependencyObject contentDep)
        {
            if (contentDep is T match) yield return match;
            foreach (var sub in FindVisualChildren<T>(contentDep)) yield return sub;
        }
        else if (root is ScrollViewer sv && sv.Content is DependencyObject svDep)
        {
            if (svDep is T match) yield return match;
            foreach (var sub in FindVisualChildren<T>(svDep)) yield return sub;
        }
    }

    private void OnMediaPropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "Identities" or "Playing" or "Track")
            Dispatcher.Invoke(FillLivePlayers);
    }

    internal void UnsubscribeEvents()
    {
        if (App.Instance != null)
        {
            App.Instance.ConfigChanged -= OnConfigChangedLive;
            App.Instance.AccentChanged -= OnAccentLive;
        }
        MediaService.Instance.PropertyChanged -= OnMediaPropertyChanged;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        UnsubscribeEvents();
        preview.StopTimers();
        _clearMineResetTimer.Stop();
        _clearTranslationsResetTimer.Stop();
        _resetPlacementTimer?.Stop();
        NormalizeAllNumericBoxes();
        if (_dirty || _primaryKeyDirty || _failoverKeyDirty || _saveDebounce.IsEnabled)
            FlushSave();
        base.OnClosed(e);
    }

    // ── Live Preview ─────────────────────────────────────────────────────────
    private void OnConfigChangedLive() => Dispatcher.Invoke(() =>
    {
        if (_closed) return;
        if (App.Config != null)
        {
            _syncing = true;
            try
            {
                if (showAlbumCover != null) showAlbumCover.IsChecked = App.Config.showAlbumCover;
                if (showTitle != null) showTitle.IsChecked = App.Config.showTitle;
                if (showArtist != null) showArtist.IsChecked = App.Config.showArtist;
                if (showLyrics != null) showLyrics.IsChecked = App.Config.showLyrics;
                if (fetchLyricsOnline != null) fetchLyricsOnline.IsChecked = App.Config.fetchLyricsOnline;
                if (highlightCurrentLine != null) highlightCurrentLine.IsChecked = App.Config.highlightCurrentLine;
                if (ctxLines0 != null)
                {
                    ctxLines0.IsChecked = App.Config.compactLyricsContextLines == 0;
                    ctxLines1.IsChecked = App.Config.compactLyricsContextLines == 1;
                    ctxLines2.IsChecked = App.Config.compactLyricsContextLines >= 2;
                }
                if (popupBlurredBackdrop != null) popupBlurredBackdrop.IsChecked = App.Config.popupBlurredBackdrop;
                if (popupArtworkAccent != null) popupArtworkAccent.IsChecked = App.Config.popupArtworkAccent;
                if (transparentBg != null) transparentBg.IsChecked = App.Config.transparentBackground;
                if (taskbarBlend != null) taskbarBlend.IsChecked = App.Config.taskbarBlend;
                if (taskbarAutoFit != null) taskbarAutoFit.IsChecked = App.Config.taskbarAutoFit;
                if (embedTaskbar != null) embedTaskbar.IsChecked = App.Config.embedTaskbar;
                if (hideFullscreen != null) hideFullscreen.IsChecked = App.Config.hideInFullscreen;
                if (alwaysOnTop != null) alwaysOnTop.IsChecked = App.Config.alwaysOnTop;
                if (clickThrough != null) clickThrough.IsChecked = App.Config.clickThrough;
                if (modeFloating != null) modeFloating.IsChecked = App.Config.chipMode != "taskbar";
                if (modeTaskbar != null) modeTaskbar.IsChecked = App.Config.chipMode == "taskbar";
                if (taskbarLeft != null) taskbarLeft.IsChecked = App.Config.taskbarAlign != "right";
                if (taskbarRight != null) taskbarRight.IsChecked = App.Config.taskbarAlign == "right";
                if (orientHorizontal != null) orientHorizontal.IsChecked = App.Config.chipOrientation != "vertical";
                if (orientVertical != null) orientVertical.IsChecked = App.Config.chipOrientation == "vertical";
                if (autostart != null) autostart.IsChecked = App.Config.autostart;
                if (showTrayIcon != null) showTrayIcon.IsChecked = App.Config.showTrayIcon;
                if (verboseLogging != null) verboseLogging.IsChecked = App.Config.verboseLogging;
                if (checkUpdatesOnStartup != null) checkUpdatesOnStartup.IsChecked = App.Config.checkUpdatesOnStartup;
                if (aiTranslateAuto != null) aiTranslateAuto.IsChecked = App.Config.aiTranslateAuto;
                if (aiFailoverEnabled != null) aiFailoverEnabled.IsChecked = App.Config.aiFailoverEnabled;
                if (aiChipOriginal != null)
                {
                    aiChipOriginal.IsChecked = App.Config.aiTranslateChipMode == "original";
                    aiChipBoth.IsChecked = App.Config.aiTranslateChipMode == "bilingual";
                    aiChipFollow.IsChecked = App.Config.aiTranslateChipMode == "follow";
                    aiChipTranslated.IsChecked = App.Config.aiTranslateChipMode == "translated";
                }
                SetSlider(lyricsFontSizeSlider, lyricsFontSize, App.Config.lyricsFontSize);
                SetSlider(popupLyricsFontSizeSlider, popupLyricsFontSize, App.Config.popupLyricsFontSize);
                SetSlider(popupTranslationFontSizeSlider, popupTranslationFontSize, App.Config.popupTranslationFontSize);
                if (aiTranslateEnabled != null) aiTranslateEnabled.IsChecked = App.Config.aiTranslateEnabled;
                if (aiDisplayOriginal != null)
                {
                    aiDisplayOriginal.IsChecked = App.Config.aiTranslateDisplayMode == "original";
                    aiDisplayBilingual.IsChecked = App.Config.aiTranslateDisplayMode != "original" && App.Config.aiTranslateDisplayMode != "translated";
                    aiDisplayTranslated.IsChecked = App.Config.aiTranslateDisplayMode == "translated";
                }
                if (aiTargetLang != null && !aiTargetLang.IsKeyboardFocusWithin)
                {
                    aiTargetLang.Text = string.IsNullOrWhiteSpace(App.Config.aiTranslateTargetLang)
                        ? "English"
                        : App.Config.aiTranslateTargetLang;
                }
            }
            finally
            {
                _syncing = false;
            }
            UpdateLayoutPickerState();
            UpdateConditionalStates();
        }
        preview.ApplyConfig();
        bool transparent = App.Config?.transparentBackground == true;
        previewShell.Background = transparent
            ? Brushes.Transparent
            : new SolidColorBrush(Color.FromRgb(0x14, 0x15, 0x1B));
        previewShell.BorderThickness = transparent ? new Thickness(0) : new Thickness(1);
    });

    private void OnAccentLive() => Dispatcher.Invoke(() =>
    {
        Resources["AccentBrush"] = new SolidColorBrush(App.Instance.Accent);
        preview.OnAccentChanged(App.Instance.Accent);
    });

    private void FillLivePlayers()
    {
        var ids = MediaService.Instance.Identities ?? new List<string>();
        if (ids.Count == 0 || (MediaService.Instance.Ready == false && ids.Count == 0))
        {
            livePlayersLabel.Visibility = Visibility.Collapsed;
            livePlayers.Children.Clear();
            return;
        }
        livePlayersLabel.Visibility = Visibility.Visible;
        livePlayers.Children.Clear();
        foreach (var id in ids)
        {
            var b = new Button
            {
                Content = id,
                Style = (Style)Application.Current.Resources["FlatButton"],
                Margin = new Thickness(0, 0, 8, 0),
                FontSize = 11.5,
                Padding = new Thickness(9, 3, 9, 3),
            };
            b.Click += (_, _) => { playerIdentity.Text = id; ChangedCore(); };
            livePlayers.Children.Add(b);
        }
    }

    // ── Load / Apply ─────────────────────────────────────────────────────────
    private void LoadFromConfig()
    {
        var c = App.Config;

        showAlbumCover.IsChecked = c.showAlbumCover;
        SetSlider(albumCoverSizeSlider, albumCoverSize, c.albumCoverSize);
        showTitle.IsChecked = c.showTitle;
        SelectFont(titleFont, c.titleFontFamily);
        SetSlider(titleFontSizeSlider, titleFontSize, c.titleFontSize);
        customTitleColor.IsChecked = c.useCustomTitleColor;
        showArtist.IsChecked = c.showArtist;
        SelectFont(artistFont, c.artistFontFamily);
        SetSlider(artistFontSizeSlider, artistFontSize, c.artistFontSize);
        customArtistColor.IsChecked = c.useCustomArtistColor;
        SetSlider(maxPanelWidthSlider, maxPanelWidth, c.maxPanelWidth);
        SetSlider(titleArtistSpacingSlider, titleArtistSpacing, c.titleArtistSpacing);

        showLyrics.IsChecked = c.showLyrics;
        fetchLyricsOnline.IsChecked = c.fetchLyricsOnline;
        highlightCurrentLine.IsChecked = c.highlightCurrentLine;
        ctxLines0.IsChecked = c.compactLyricsContextLines == 0;
        ctxLines1.IsChecked = c.compactLyricsContextLines == 1;
        ctxLines2.IsChecked = c.compactLyricsContextLines >= 2;
        popupBlurredBackdrop.IsChecked = c.popupBlurredBackdrop;
        popupArtworkAccent.IsChecked = c.popupArtworkAccent;
        SetSlider(maxLyricsWidthSlider, maxLyricsWidth, c.maxLyricsWidth);
        SelectFont(lyricsFont, c.lyricsFontFamily);
        SetSlider(lyricsFontSizeSlider, lyricsFontSize, c.lyricsFontSize);
        SetSlider(popupLyricsFontSizeSlider, popupLyricsFontSize, c.popupLyricsFontSize);
        SetSlider(popupTranslationFontSizeSlider, popupTranslationFontSize, c.popupTranslationFontSize);
        customLyricsColor.IsChecked = c.useCustomLyricsColor;
        SelectAnim(c.lyricsAnimationStyle);
        SetSlider(animDurationSlider, animDuration, c.lyricsAnimationDuration);

        // Progress placement
        if (c.progressPlacement == "bar")
            progressBar.IsChecked = true;
        else if (c.progressPlacement == "off")
            progressOff.IsChecked = true;
        else
            progressCover.IsChecked = true;

        // Skip buttons
        var skipMode = c.compactSkipMode is "always" or "off" or "hover"
            ? c.compactSkipMode
            : "hover";
        if (skipMode == "always")
            skipAlways.IsChecked = true;
        else if (skipMode == "off")
            skipOff.IsChecked = true;
        else
            skipHover.IsChecked = true;

        // Volume step
        SetSlider(volumeStepSlider, volumeStep, c.volumeStep);
        SetSlider(volumeStepSlider2, volumeStep2, c.volumeStep);

        // Placement & alignment
        modeFloating.IsChecked = c.chipMode != "taskbar";
        modeTaskbar.IsChecked = c.chipMode == "taskbar";
        taskbarLeft.IsChecked = c.taskbarAlign != "right";
        taskbarRight.IsChecked = c.taskbarAlign == "right";
        taskbarBlend.IsChecked = c.taskbarBlend;
        hideFullscreen.IsChecked = c.hideInFullscreen;
        alwaysOnTop.IsChecked = c.alwaysOnTop;
        clickThrough.IsChecked = c.clickThrough;
        embedTaskbar.IsChecked = c.embedTaskbar;
        taskbarAutoFit.IsChecked = c.taskbarAutoFit;

        // Visual orientation, transparent, snap
        orientHorizontal.IsChecked = c.chipOrientation != "vertical";
        orientVertical.IsChecked = c.chipOrientation == "vertical";
        transparentBg.IsChecked = c.transparentBackground;
        edgeSnap.IsChecked = c.chipEdgeSnap;

        // Player follow
        followPrefer.IsChecked = c.playerFollowMode == "preferSpotify";
        followAny.IsChecked = c.playerFollowMode == "any";
        followPin.IsChecked = c.playerFollowMode == "pin";
        pinRow.Visibility = followPin.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        playerIdentity.Text = c.playerIdentity;
        raiseShortcut.Text = c.raisePlayerShortcut;
        UpdateShortcutStatus();

        autostart.IsChecked = c.autostart;
        showTrayIcon.IsChecked = c.showTrayIcon;
        verboseLogging.IsChecked = c.verboseLogging;
        checkUpdatesOnStartup.IsChecked = c.checkUpdatesOnStartup;
        aboutVersionText.Text = "Version " + App.VersionString;
        ApplyUpdateResult(UpdateService.Instance.LastResult);

        // AI translation (BYOK)
        aiTranslateEnabled.IsChecked = c.aiTranslateEnabled;
        aiTranslateAuto.IsChecked = c.aiTranslateAuto;
        aiDisplayOriginal.IsChecked = c.aiTranslateDisplayMode == "original";
        aiDisplayTranslated.IsChecked = c.aiTranslateDisplayMode == "translated";
        aiDisplayBilingual.IsChecked = !aiDisplayOriginal.IsChecked.Value && !aiDisplayTranslated.IsChecked.Value;
        aiChipBoth.IsChecked = c.aiTranslateChipMode == "bilingual";
        aiChipFollow.IsChecked = c.aiTranslateChipMode == "follow";
        aiChipTranslated.IsChecked = c.aiTranslateChipMode == "translated";
        aiChipOriginal.IsChecked = !aiChipBoth.IsChecked.Value && !aiChipFollow.IsChecked.Value && !aiChipTranslated.IsChecked.Value;
        SelectProviderCombo(aiProvider, aiModel, c.aiTranslateProvider);
        aiEndpoint.Text = c.aiTranslateEndpoint ?? "";
        aiModel.Text = c.aiTranslateModel ?? "";
        aiTargetLang.Text = string.IsNullOrWhiteSpace(c.aiTranslateTargetLang) ? "English" : c.aiTranslateTargetLang;
        string rawPrimaryKeys = SecretStore.LoadApiKey(AppConfig.AiKeyPath);
        aiMultiKeysBox.Text = rawPrimaryKeys;
        aiApiKey.Password = rawPrimaryKeys.Replace("\r\n", ", ").Replace('\n', ',');
        UpdateMultiKeyBadge(rawPrimaryKeys);

        aiFailoverEnabled.IsChecked = c.aiFailoverEnabled;
        SelectProviderCombo(aiFailoverProvider, aiFailoverModel, c.aiFailoverProvider);
        aiFailoverEndpoint.Text = c.aiFailoverEndpoint ?? "";
        aiFailoverModel.Text = c.aiFailoverModel ?? "";
        aiFailoverApiKey.Password = SecretStore.LoadApiKey(AppConfig.AiFailoverKeyPath);

        RefreshSwatches();
        RefreshCacheCounts();
        UpdateLayoutPickerState();
        UpdateFontsColorsSummary();
    }

    private void SelectFont(ComboBox cb, string family)
    {
        if (string.IsNullOrEmpty(family))
        {
            cb.Text = "Segoe UI";
            return;
        }
        if (cb.ItemsSource is List<string> list && list.Contains(family))
            cb.SelectedItem = family;
        else
            cb.Text = family;
    }

    private void SelectAnim(string style)
    {
        foreach (ComboBoxItem it in animStyle.Items)
            if ((string)it.Tag == style) { animStyle.SelectedItem = it; return; }
    }

    private static void SelectProviderCombo(ComboBox providerBox, ComboBox modelBox, string providerId)
    {
        foreach (ComboBoxItem it in providerBox.Items)
        {
            if (string.Equals((string)it.Tag, providerId, StringComparison.OrdinalIgnoreCase))
            {
                providerBox.SelectedItem = it;
                break;
            }
        }
        if (providerBox.SelectedIndex < 0 && providerBox.Items.Count > 0)
            providerBox.SelectedIndex = 0;

        var preset = TranslationService.FindPreset(providerId);
        modelBox.ItemsSource = preset?.SuggestedModels ?? Array.Empty<string>();
    }

    private void SetSlider(Slider slider, TextBox box, double value)
    {
        bool prevSync = _syncing;
        _syncing = true;
        try
        {
            if (slider != null)
                slider.Value = Math.Clamp(value, slider.Minimum, slider.Maximum);
            if (box != null)
                box.Text = value.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            _syncing = prevSync;
        }
    }

    private void RefreshSwatches()
    {
        titleColorSwatch.Background = Parse(App.Config.titleTextColor);
        artistColorSwatch.Background = Parse(App.Config.artistTextColor);
        lyricsColorSwatch.Background = Parse(App.Config.lyricsTextColor);
    }

    private SolidColorBrush Parse(string hex)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
        catch { return new SolidColorBrush(Colors.White); }
    }

    private void RefreshCacheCounts()
    {
        int trCount = TranslationService.Instance.CachedCount;
        cacheCounts.Text = string.Format(Strings.CacheCounts,
            LyricsService.Instance.FetchedCount, LyricsService.Instance.UserCount)
            + $" AI translations: {trCount} cached.";
        btnClearFetched.IsEnabled = LyricsService.Instance.FetchedCount > 0;
        btnClearMine.IsEnabled = LyricsService.Instance.UserCount > 0;
        if (btnClearTranslations != null)
            btnClearTranslations.IsEnabled = trCount > 0;
    }

    // ── Layout Picker ────────────────────────────────────────────────────────
    private void LayoutPicker_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || _syncing) return;
        _syncing = true;

        if (layoutCompact.IsChecked == true)
        {
            showAlbumCover.IsChecked = true;
            showTitle.IsChecked = true;
            showArtist.IsChecked = true;
            showLyrics.IsChecked = true;
            orientHorizontal.IsChecked = true;
        }
        else if (layoutLyrics.IsChecked == true)
        {
            showAlbumCover.IsChecked = true;
            showTitle.IsChecked = false;
            showArtist.IsChecked = false;
            showLyrics.IsChecked = true;
            orientHorizontal.IsChecked = true;
        }
        else if (layoutMinimal.IsChecked == true)
        {
            showAlbumCover.IsChecked = false;
            showTitle.IsChecked = false;
            showArtist.IsChecked = false;
            showLyrics.IsChecked = true;
            orientHorizontal.IsChecked = true;
        }
        else if (layoutKaraoke.IsChecked == true)
        {
            orientVertical.IsChecked = true;
            modeFloating.IsChecked = true;
            showAlbumCover.IsChecked = true;
            showTitle.IsChecked = true;
            showArtist.IsChecked = false;
            showLyrics.IsChecked = true;
        }

        _syncing = false;
        ChangedCore();
    }

    private void UpdateLayoutPickerState()
    {
        if (_syncing) return;
        bool prevSync = _syncing;
        _syncing = true;
        try
        {
            bool isVertical = orientVertical.IsChecked == true;
            bool hasCover = showAlbumCover.IsChecked == true;
            bool hasTitle = showTitle.IsChecked == true;
            bool hasArtist = showArtist.IsChecked == true;
            bool hasLyrics = showLyrics.IsChecked == true;

            if (isVertical)
                layoutKaraoke.IsChecked = true;
            else if (!hasCover && !hasTitle && !hasArtist && hasLyrics)
                layoutMinimal.IsChecked = true;
            else if (hasCover && !hasTitle && !hasArtist && hasLyrics)
                layoutLyrics.IsChecked = true;
            else
                layoutCompact.IsChecked = true;
        }
        finally
        {
            _syncing = prevSync;
        }
    }

    // ── Fonts & Colors / Lyrics Advanced drawers ────────────────────────────
    private void ToggleFontsColors_Click(object sender, RoutedEventArgs e)
    {
        fontsColorsPanel.Visibility = fontsColorsPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void ToggleLyricsAdvanced_Click(object sender, RoutedEventArgs e)
    {
        lyricsAdvancedPanel.Visibility = lyricsAdvancedPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        UpdateLyricsAdvancedSummary();
    }

    private void ToggleAiAdvanced_Click(object sender, RoutedEventArgs e)
    {
        aiAdvancedPanel.Visibility = aiAdvancedPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        aiAdvancedChevron.Text = aiAdvancedPanel.Visibility == Visibility.Visible ? "Hide ▾" : "Configure ›";
    }

    private void UpdateFontsColorsSummary()
    {
        if (fontsColorsSummary == null) return;
        string font = string.IsNullOrWhiteSpace(titleFont?.Text) ? "Segoe UI" : titleFont.Text.Trim();
        string tSize = string.IsNullOrWhiteSpace(titleFontSize?.Text) ? "14" : titleFontSize.Text.Trim();
        string aSize = string.IsNullOrWhiteSpace(artistFontSize?.Text) ? "12" : artistFontSize.Text.Trim();
        fontsColorsSummary.Text = $"{font} · {tSize} / {aSize} ›";
    }

    private void UpdateLyricsAdvancedSummary()
    {
        if (lyricsAdvancedSummary == null) return;
        string font = string.IsNullOrWhiteSpace(lyricsFont?.Text) ? "Segoe UI" : lyricsFont.Text.Trim();
        string cSize = string.IsNullOrWhiteSpace(lyricsFontSize?.Text) ? "12" : lyricsFontSize.Text.Trim();
        string pSize = string.IsNullOrWhiteSpace(popupLyricsFontSize?.Text) ? "14" : popupLyricsFontSize.Text.Trim();
        string arrow = lyricsAdvancedPanel?.Visibility == Visibility.Visible ? "▾" : "›";
        lyricsAdvancedSummary.Text = $"{font} · {cSize} / {pSize} pt {arrow}";
    }

    private void InitNumericFields()
    {
        _numericFields.Clear();
        _numericFields.AddRange(new NumericField[]
        {
            new(albumCoverSize, albumCoverSizeSlider, 0, 0, 128, false, c => c.albumCoverSize),
            new(titleFontSize, titleFontSizeSlider, 14, 8, 72, false, c => c.titleFontSize),
            new(artistFontSize, artistFontSizeSlider, 12, 8, 72, false, c => c.artistFontSize),
            new(maxPanelWidth, maxPanelWidthSlider, 180, 80, 600, false, c => c.maxPanelWidth),
            new(titleArtistSpacing, titleArtistSpacingSlider, 2, 0, 20, false, c => c.titleArtistSpacing),
            new(maxLyricsWidth, maxLyricsWidthSlider, 200, 60, 600, false, c => c.maxLyricsWidth),
            new(lyricsFontSize, lyricsFontSizeSlider, 12, 8, 72, false, c => c.lyricsFontSize),
            new(popupLyricsFontSize, popupLyricsFontSizeSlider, 14, 8, 72, false, c => c.popupLyricsFontSize),
            new(popupTranslationFontSize, popupTranslationFontSizeSlider, 14, 8, 48, false, c => c.popupTranslationFontSize),
            new(animDuration, animDurationSlider, 250, 50, 1500, false, c => c.lyricsAnimationDuration),
            new(volumeStep, volumeStepSlider, 2.0, 1.0, 25.0, true, c => c.volumeStep, volumeStep2, volumeStepSlider2),
            new(volumeStep2, volumeStepSlider2, 2.0, 1.0, 25.0, true, c => c.volumeStep, volumeStep, volumeStepSlider),
        });

        _numericByBox.Clear();
        _numericBySlider.Clear();
        foreach (var f in _numericFields)
        {
            if (f.Box != null)
            {
                _numericByBox[f.Box] = f;
                f.Box.LostKeyboardFocus += (_, _) => NormalizeNumericBox(f);
                f.Box.PreviewKeyDown += (_, e) =>
                {
                    if (e.Key == Key.Space) e.Handled = true;
                };
                f.Box.PreviewTextInput += (_, e) =>
                {
                    string next = BuildCandidateText(f.Box, e.Text);
                    if (!IsAllowedNumericText(next, f.IsDouble))
                        e.Handled = true;
                };
                DataObject.AddPastingHandler(f.Box, (_, e) =>
                {
                    if (!e.DataObject.GetDataPresent(DataFormats.Text))
                    {
                        e.CancelCommand();
                        return;
                    }
                    string pasted = e.DataObject.GetData(DataFormats.Text) as string ?? "";
                    string next = BuildCandidateText(f.Box, pasted);
                    if (!IsAllowedNumericText(next, f.IsDouble))
                        e.CancelCommand();
                });
            }
            if (f.Slider != null)
                _numericBySlider[f.Slider] = f;
        }
    }

    private static string BuildCandidateText(TextBox box, string insert)
    {
        string text = box.Text ?? "";
        int start = Math.Clamp(box.SelectionStart, 0, text.Length);
        int len = Math.Clamp(box.SelectionLength, 0, text.Length - start);
        return string.Concat(text.AsSpan(0, start), insert ?? "", text.AsSpan(start + len));
    }

    public static bool IsAllowedNumericText(string text, bool isDouble)
    {
        if (string.IsNullOrEmpty(text)) return true;
        bool seenDot = false;
        foreach (char ch in text)
        {
            if (ch >= '0' && ch <= '9') continue;
            if (isDouble && ch == '.' && !seenDot)
            {
                seenDot = true;
                continue;
            }
            return false;
        }
        return true;
    }

    private static bool TryParseNumeric(string raw, bool isDouble, out double value)
    {
        value = 0;
        var s = raw?.Trim();
        if (string.IsNullOrEmpty(s)) return false;
        if (!isDouble)
        {
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
            {
                value = iv;
                return true;
            }
            return false;
        }
        const NumberStyles floatStyle = NumberStyles.AllowDecimalPoint;
        if (double.TryParse(s, floatStyle, CultureInfo.InvariantCulture, out double dv) && double.IsFinite(dv))
        {
            value = dv;
            return true;
        }
        return false;
    }

    private void NormalizeNumericBox(NumericField field)
    {
        if (_loading || _syncing || App.Config == null) return;
        bool prevSync = _syncing;
        _syncing = true;
        try
        {
            double val = TryParseNumeric(field.Box.Text, field.IsDouble, out double parsed)
                ? Math.Clamp(parsed, field.Min, field.Max)
                : Math.Clamp(field.GetConfig(App.Config), field.Min, field.Max);

            string formatted = field.IsDouble
                ? val.ToString(CultureInfo.InvariantCulture)
                : ((int)Math.Round(val)).ToString(CultureInfo.InvariantCulture);

            if (field.Box.Text != formatted)
                field.Box.Text = formatted;
            if (field.SiblingBox != null && field.SiblingBox.Text != formatted)
                field.SiblingBox.Text = formatted;
            if (field.Slider != null)
                field.Slider.Value = val;
            if (field.SiblingSlider != null)
                field.SiblingSlider.Value = val;
        }
        finally
        {
            _syncing = prevSync;
        }
        if (!_closed)
            ChangedCore();
    }

    private void NormalizeAllNumericBoxes()
    {
        foreach (var f in _numericFields)
        {
            if (f.Box != null)
                NormalizeNumericBox(f);
        }
    }

    // ── Live-Apply ───────────────────────────────────────────────────────────
    private void Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _syncing) return;
        ChangedCore();
    }

    private void Changed(object sender, SelectionChangedEventArgs e) => ChangedCore();
    private void Changed(object sender, TextChangedEventArgs e)
    {
        if (_loading || _syncing) return;
        if (sender is TextBox tb && _numericByBox.TryGetValue(tb, out var field))
        {
            bool prevSync = _syncing;
            _syncing = true;
            try
            {
                if (field.SiblingBox != null && field.SiblingBox.Text != tb.Text)
                    field.SiblingBox.Text = tb.Text;

                if (TryParseNumeric(tb.Text, field.IsDouble, out double val))
                {
                    double clamped = Math.Clamp(val, field.Min, field.Max);
                    if (field.Slider != null) field.Slider.Value = clamped;
                    if (field.SiblingSlider != null) field.SiblingSlider.Value = clamped;
                }
            }
            finally
            {
                _syncing = prevSync;
            }
        }
        ChangedCore();
    }

    private void NumSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || _syncing) return;
        if (sender is Slider slider && _numericBySlider.TryGetValue(slider, out var field))
        {
            bool prevSync = _syncing;
            _syncing = true;
            try
            {
                string text = ((int)Math.Round(slider.Value)).ToString(CultureInfo.InvariantCulture);
                if (field.Box != null && field.Box.Text != text) field.Box.Text = text;
                if (field.SiblingBox != null && field.SiblingBox.Text != text) field.SiblingBox.Text = text;
                if (field.SiblingSlider != null) field.SiblingSlider.Value = slider.Value;
            }
            finally
            {
                _syncing = prevSync;
            }
        }
        ChangedCore();
    }

    private void ChangedCore()
    {
        if (_loading || _syncing || App.Config == null) return;
        var c = App.Config;

        int Int(TextBox box, int current, int min, int max)
        {
            if (TryParseNumeric(box.Text, isDouble: false, out double v))
                return Math.Clamp((int)Math.Round(v), min, max);
            return Math.Clamp(current, min, max);
        }

        double Double(TextBox box, double current, double min, double max)
        {
            if (TryParseNumeric(box.Text, isDouble: true, out double v))
                return Math.Clamp(v, min, max);
            return Math.Clamp(current, min, max);
        }

        c.showAlbumCover = showAlbumCover.IsChecked == true;
        c.albumCoverSize = Int(albumCoverSize, c.albumCoverSize, 0, 128);
        c.showTitle = showTitle.IsChecked == true;
        c.titleFontFamily = titleFont.Text?.Trim() ?? "";
        c.titleFontSize = Int(titleFontSize, c.titleFontSize, 8, 72);
        c.useCustomTitleColor = customTitleColor.IsChecked == true;
        c.showArtist = showArtist.IsChecked == true;
        c.artistFontFamily = artistFont.Text?.Trim() ?? "";
        c.artistFontSize = Int(artistFontSize, c.artistFontSize, 8, 72);
        c.useCustomArtistColor = customArtistColor.IsChecked == true;
        int nextPanelW = Int(maxPanelWidth, c.maxPanelWidth, 80, 600);
        if (nextPanelW != c.maxPanelWidth)
            c.floatingPanelWidth = null;
        c.maxPanelWidth = nextPanelW;
        c.titleArtistSpacing = Int(titleArtistSpacing, c.titleArtistSpacing, 0, 20);

        c.showLyrics = showLyrics.IsChecked == true;
        c.fetchLyricsOnline = fetchLyricsOnline.IsChecked == true;
        c.highlightCurrentLine = highlightCurrentLine.IsChecked == true;
        c.compactLyricsContextLines = ctxLines2.IsChecked == true ? 2
            : ctxLines0.IsChecked == true ? 0 : 1;
        c.popupBlurredBackdrop = popupBlurredBackdrop.IsChecked == true;
        c.popupArtworkAccent = popupArtworkAccent.IsChecked == true;
        int nextLyricsW = Int(maxLyricsWidth, c.maxLyricsWidth, 60, 600);
        if (nextLyricsW != c.maxLyricsWidth)
            c.floatingLyricsWidth = null;
        c.maxLyricsWidth = nextLyricsW;
        c.lyricsFontFamily = lyricsFont.Text?.Trim() ?? "";
        c.lyricsFontSize = Int(lyricsFontSize, c.lyricsFontSize, 8, 72);
        c.popupLyricsFontSize = Int(popupLyricsFontSize, c.popupLyricsFontSize, 8, 72);
        c.popupTranslationFontSize = Int(popupTranslationFontSize, c.popupTranslationFontSize, 8, 48);
        c.useCustomLyricsColor = customLyricsColor.IsChecked == true;
        c.lyricsAnimationStyle = (animStyle.SelectedItem as ComboBoxItem)?.Tag as string ?? "fade";
        c.lyricsAnimationDuration = Int(animDuration, c.lyricsAnimationDuration, 50, 1500);

        // Progress
        if (progressBar.IsChecked == true)
            c.progressPlacement = "bar";
        else if (progressOff.IsChecked == true)
            c.progressPlacement = "off";
        else
            c.progressPlacement = "cover";

        // Playback buttons
        c.compactSkipMode = skipAlways.IsChecked == true ? "always"
            : skipOff.IsChecked == true ? "off"
            : "hover";

        // Scroll wheel volume step
        c.volumeStep = Double(volumeStep, c.volumeStep, 1.0, 25.0);

        // Placement & alignment
        c.chipMode = modeTaskbar.IsChecked == true ? "taskbar" : "floating";
        string newAlign = taskbarRight.IsChecked == true ? "right" : "left";
        if (!string.Equals(c.taskbarAlign, newAlign, StringComparison.OrdinalIgnoreCase))
            c.taskbarX = null;
        c.taskbarAlign = newAlign;
        c.taskbarBlend = taskbarBlend.IsChecked == true;
        c.hideInFullscreen = hideFullscreen.IsChecked == true;
        c.alwaysOnTop = alwaysOnTop.IsChecked == true;
        c.clickThrough = clickThrough.IsChecked == true;
        if (c.clickThrough && c.chipMode != "taskbar")
        {
            _syncing = true;
            showTrayIcon.IsChecked = true;
            _syncing = false;
        }
        c.embedTaskbar = embedTaskbar.IsChecked == true;
        c.taskbarAutoFit = taskbarAutoFit.IsChecked == true;

        // Orientation & visual options
        c.chipOrientation = orientVertical.IsChecked == true ? "vertical" : "horizontal";
        c.transparentBackground = transparentBg.IsChecked == true;
        c.chipEdgeSnap = edgeSnap.IsChecked == true;

        // Player follow mode
        c.playerFollowMode =
            followPin.IsChecked == true ? "pin" :
            followAny.IsChecked == true ? "any" : "preferSpotify";
        c.playerIdentity = playerIdentity.Text?.Trim() ?? "";
        c.raisePlayerShortcut = raiseShortcut.Text?.Trim() ?? "";
        c.autostart = autostart.IsChecked == true;
        c.showTrayIcon = showTrayIcon.IsChecked == true;
        c.verboseLogging = verboseLogging.IsChecked == true;
        c.checkUpdatesOnStartup = checkUpdatesOnStartup.IsChecked == true;

        // AI translation (BYOK)
        c.aiTranslateEnabled = aiTranslateEnabled.IsChecked == true;
        c.aiTranslateAuto = aiTranslateAuto.IsChecked == true;
        c.aiTranslateDisplayMode = aiDisplayOriginal.IsChecked == true ? "original"
            : aiDisplayTranslated.IsChecked == true ? "translated" : "bilingual";
        c.aiTranslateChipMode = aiChipTranslated.IsChecked == true ? "translated"
            : aiChipBoth.IsChecked == true ? "bilingual"
            : aiChipFollow.IsChecked == true ? "follow" : "original";
        c.aiTranslateProvider = (aiProvider.SelectedItem as ComboBoxItem)?.Tag as string ?? "openai";
        c.aiTranslateEndpoint = aiEndpoint.Text?.Trim() ?? "";
        c.aiTranslateModel = aiModel.Text?.Trim() ?? "";
        c.aiTranslateTargetLang = string.IsNullOrWhiteSpace(aiTargetLang.Text) ? "English" : aiTargetLang.Text.Trim();

        c.aiFailoverEnabled = aiFailoverEnabled.IsChecked == true;
        c.aiFailoverProvider = (aiFailoverProvider.SelectedItem as ComboBoxItem)?.Tag as string ?? "openrouter";
        c.aiFailoverEndpoint = aiFailoverEndpoint.Text?.Trim() ?? "";
        c.aiFailoverModel = aiFailoverModel.Text?.Trim() ?? "";

        pinRow.Visibility = followPin.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        UpdateLayoutPickerState();
        UpdateFontsColorsSummary();
        UpdateLyricsAdvancedSummary();
        UpdateConditionalStates();
        preview.ApplyConfig();

        _dirty = true;
        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    private void UpdateConditionalStates()
    {
        bool coverOn = showAlbumCover?.IsChecked == true;
        if (albumCoverSize != null)
        {
            albumCoverSize.IsEnabled = coverOn;
            albumCoverSize.Opacity = coverOn ? 1.0 : 0.45;
        }
        if (albumCoverSizeSlider != null)
        {
            albumCoverSizeSlider.IsEnabled = coverOn;
            albumCoverSizeSlider.Opacity = coverOn ? 1.0 : 0.45;
        }

        bool isTaskbar = modeTaskbar?.IsChecked == true;
        if (taskbarOptionsPanel != null)
            taskbarOptionsPanel.Visibility = isTaskbar ? Visibility.Visible : Visibility.Collapsed;
        if (floatingOptionsPanel != null)
            floatingOptionsPanel.Visibility = !isTaskbar ? Visibility.Visible : Visibility.Collapsed;

        bool trayLocked = !isTaskbar && clickThrough?.IsChecked == true;
        if (showTrayIcon != null)
        {
            showTrayIcon.IsEnabled = !trayLocked;
            showTrayIcon.Opacity = trayLocked ? 0.6 : 1.0;
        }
        if (trayIconDesc != null)
        {
            trayIconDesc.Text = trayLocked
                ? "Required while Click-through is enabled so you can still access settings"
                : "Show Stanza icon in the Windows notification area";
        }

        if (titleColorSwatch != null && customTitleColor != null)
            titleColorSwatch.Opacity = customTitleColor.IsChecked == true ? 1.0 : 0.45;
        if (artistColorSwatch != null && customArtistColor != null)
            artistColorSwatch.Opacity = customArtistColor.IsChecked == true ? 1.0 : 0.45;
        if (lyricsColorSwatch != null && customLyricsColor != null)
            lyricsColorSwatch.Opacity = customLyricsColor.IsChecked == true ? 1.0 : 0.45;

        bool aiOn = aiTranslateEnabled?.IsChecked == true;
        if (aiDisabledHint != null)
            aiDisabledHint.Visibility = aiOn ? Visibility.Collapsed : Visibility.Visible;
        if (aiBodyPanel != null)
            aiBodyPanel.Visibility = aiOn ? Visibility.Visible : Visibility.Collapsed;
        if (aiFailoverPanel != null && aiFailoverEnabled != null)
            aiFailoverPanel.Visibility = aiFailoverEnabled.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateMultiKeyBadge(string rawKeys)
    {
        if (btnMultiKeys == null) return;
        int n = SecretStore.ParseKeys(rawKeys).Count;
        btnMultiKeys.Content = n > 1 ? $"Multi ({n})" : "Multi";
    }

    private void ApplyProviderPresetSelection(ComboBox providerBox, TextBox endpointBox, ComboBox modelBox)
    {
        string tag = (providerBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "custom";
        var preset = TranslationService.FindPreset(tag);
        _syncing = true;
        modelBox.ItemsSource = preset?.SuggestedModels ?? Array.Empty<string>();
        if (preset != null && preset.Id != "custom")
        {
            endpointBox.Text = preset.Endpoint;
            modelBox.Text = preset.DefaultModel;
        }
        _syncing = false;
        ChangedCore();
    }

    private void AiProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _syncing) return;
        ApplyProviderPresetSelection(aiProvider, aiEndpoint, aiModel);
    }

    private void AiFailoverProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _syncing) return;
        ApplyProviderPresetSelection(aiFailoverProvider, aiFailoverEndpoint, aiFailoverModel);
    }

    private void MultiKeys_Click(object sender, RoutedEventArgs e)
    {
        if (multiKeysPanel == null) return;
        multiKeysPanel.Visibility = multiKeysPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void AiApiKey_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _syncing) return;
        string raw = aiApiKey.Password ?? "";
        _syncing = true;
        aiMultiKeysBox.Text = raw;
        _syncing = false;
        UpdateMultiKeyBadge(raw);
        _primaryKeyDirty = true;
        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    private void AiMultiKeysBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || _syncing) return;
        string raw = aiMultiKeysBox.Text ?? "";
        _syncing = true;
        aiApiKey.Password = raw.Replace("\r\n", ", ").Replace('\n', ',');
        _syncing = false;
        UpdateMultiKeyBadge(raw);
        _primaryKeyDirty = true;
        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    private void ClearAiKey_Click(object sender, RoutedEventArgs e)
    {
        _syncing = true;
        aiApiKey.Password = "";
        aiMultiKeysBox.Text = "";
        _syncing = false;
        _primaryKeyDirty = false;
        SecretStore.ClearApiKey(AppConfig.AiKeyPath);
        UpdateMultiKeyBadge("");
        App.Instance?.ConfigChangedReload();
        if (aiTestStatus != null)
        {
            aiTestStatus.Text = "Primary API key(s) cleared.";
            aiTestStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB4));
            aiTestStatus.Visibility = Visibility.Visible;
        }
    }

    private void AiFailoverApiKey_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _syncing) return;
        _failoverKeyDirty = true;
        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    private void ClearFailoverKey_Click(object sender, RoutedEventArgs e)
    {
        _syncing = true;
        aiFailoverApiKey.Password = "";
        _syncing = false;
        _failoverKeyDirty = false;
        SecretStore.ClearApiKey(AppConfig.AiFailoverKeyPath);
        App.Instance?.ConfigChangedReload();
        if (aiFailoverStatus != null)
        {
            aiFailoverStatus.Text = "Backup API key(s) cleared.";
            aiFailoverStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB4));
            aiFailoverStatus.Visibility = Visibility.Visible;
        }
    }

    private async Task RunConnectionTestAsync(Button btn, TextBlock statusBlock, string endpoint, string model, string rawKeys)
    {
        if (btn == null || statusBlock == null || _closed) return;
        btn.IsEnabled = false;
        statusBlock.Text = "Testing connection…";
        statusBlock.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB4));
        statusBlock.Visibility = Visibility.Visible;
        string targetLang = aiTargetLang?.Text;

        try
        {
            var (ok, msg) = await TranslationService.TestConnectionAsync(endpoint, model, rawKeys, targetLang);
            if (_closed) return;
            statusBlock.Text = msg;
            statusBlock.Foreground = ok
                ? new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99))
                : new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
        }
        catch (Exception ex)
        {
            if (_closed) return;
            statusBlock.Text = ex.Message;
            statusBlock.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
        }
        finally
        {
            if (!_closed && btn != null)
                btn.IsEnabled = true;
        }
    }

    private async void TestAi_Click(object sender, RoutedEventArgs e)
    {
        string raw = !string.IsNullOrWhiteSpace(aiMultiKeysBox?.Text)
            ? aiMultiKeysBox.Text
            : (!string.IsNullOrWhiteSpace(aiApiKey.Password) ? aiApiKey.Password : SecretStore.LoadApiKey(AppConfig.AiKeyPath));
        await RunConnectionTestAsync(btnTestAi, aiTestStatus, aiEndpoint.Text, aiModel.Text, raw);
    }

    private async void TestFailover_Click(object sender, RoutedEventArgs e)
    {
        string raw = !string.IsNullOrWhiteSpace(aiFailoverApiKey.Password)
            ? aiFailoverApiKey.Password
            : SecretStore.LoadApiKey(AppConfig.AiFailoverKeyPath);
        await RunConnectionTestAsync(btnTestFailover, aiFailoverStatus, aiFailoverEndpoint.Text, aiFailoverModel.Text, raw);
    }

    private void ClearTranslations_Click(object sender, RoutedEventArgs e)
    {
        if (!_confirmClearTranslations)
        {
            _confirmClearTranslations = true;
            btnClearTranslations.Content = "Click again to confirm";
            _clearTranslationsResetTimer.Stop();
            _clearTranslationsResetTimer.Start();
            return;
        }
        _clearTranslationsResetTimer.Stop();
        _confirmClearTranslations = false;
        TranslationService.Instance.ClearCache();
        RefreshCacheCounts();
        btnClearTranslations.Content = "Cleared";
        _clearTranslationsResetTimer.Start();
    }

    private void FlushSave()
    {
        if (_saveDebounce.IsEnabled)
            _saveDebounce.Stop();
        _dirty = false;
        if (_primaryKeyDirty)
        {
            _primaryKeyDirty = false;
            SecretStore.SaveApiKey(aiMultiKeysBox?.Text ?? aiApiKey?.Password ?? "", AppConfig.AiKeyPath);
        }
        if (_failoverKeyDirty)
        {
            _failoverKeyDirty = false;
            SecretStore.SaveApiKey(aiFailoverApiKey?.Password ?? "", AppConfig.AiFailoverKeyPath);
        }
        App.Config?.Save();
        App.Instance?.ConfigChangedReload();
        UpdateShortcutStatus();
    }

    // ── Color Pickers ────────────────────────────────────────────────────────
    private void TitleColor_Click(object sender, RoutedEventArgs e)
        => PickColor(App.Config.titleTextColor, hex => { App.Config.titleTextColor = hex; RefreshSwatches(); ChangedCore(); });

    private void ArtistColor_Click(object sender, RoutedEventArgs e)
        => PickColor(App.Config.artistTextColor, hex => { App.Config.artistTextColor = hex; RefreshSwatches(); ChangedCore(); });

    private void LyricsColor_Click(object sender, RoutedEventArgs e)
        => PickColor(App.Config.lyricsTextColor, hex => { App.Config.lyricsTextColor = hex; RefreshSwatches(); ChangedCore(); });

    private void PickColor(string current, Action<string> apply)
    {
        if (DarkColorDialog.TryPick(this, current, out var hex))
            apply(hex);
    }

    private void UpdateShortcutStatus()
    {
        if (raiseShortcutStatus == null) return;
        if (string.IsNullOrWhiteSpace(raiseShortcut.Text))
        {
            raiseShortcutStatus.Visibility = Visibility.Collapsed;
            raiseShortcutStatus.Text = "";
            return;
        }

        switch (App.Instance?.LastHotkeyResult ?? HotkeyResult.Ok)
        {
            case HotkeyResult.InUse:
                raiseShortcutStatus.Text = "Shortcut in use";
                raiseShortcutStatus.Visibility = Visibility.Visible;
                break;
            case HotkeyResult.Invalid:
                raiseShortcutStatus.Text = "Invalid shortcut";
                raiseShortcutStatus.Visibility = Visibility.Visible;
                break;
            case HotkeyResult.Ok:
            default:
                raiseShortcutStatus.Text = "";
                raiseShortcutStatus.Visibility = Visibility.Collapsed;
                break;
        }
    }

    // ── Hotkey Capture ───────────────────────────────────────────────────────
    public static bool TryFormatCapturedShortcut(
        Key rawKey, Key systemKey, ModifierKeys modifiers,
        out string combo, out bool isClear, out bool isIgnored)
    {
        combo = "";
        isClear = false;
        isIgnored = false;

        if (rawKey is Key.Back or Key.Delete && modifiers == ModifierKeys.None)
        {
            isClear = true;
            return true;
        }

        var key = rawKey == Key.System ? systemKey : rawKey;
        if (key is Key.Escape
            || (key == Key.Tab && (modifiers & ~ModifierKeys.Shift) == ModifierKeys.None)
            || key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin
            or Key.None or Key.ImeProcessed or Key.DeadCharProcessed)
        {
            isIgnored = true;
            return false;
        }

        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        if (parts.Count == 0) return false;

        parts.Add(key.ToString());
        string candidate = string.Join("+", parts);
        if (!HotkeyService.TryParse(candidate, out _, out _))
            return false;

        combo = candidate;
        return true;
    }

    private void RaiseShortcut_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Tab && (Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.None)
        {
            if (raiseShortcutStatus != null)
            {
                raiseShortcutStatus.Text = "";
                raiseShortcutStatus.Visibility = Visibility.Collapsed;
            }
            return;
        }

        e.Handled = true;
        if (e.Key == Key.Escape)
        {
            if (raiseShortcutStatus != null)
            {
                raiseShortcutStatus.Text = "";
                raiseShortcutStatus.Visibility = Visibility.Collapsed;
            }
            if (!raiseShortcut.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.Next)))
                Keyboard.ClearFocus();
            return;
        }

        if (!TryFormatCapturedShortcut(e.Key, e.SystemKey, Keyboard.Modifiers,
            out string combo, out bool isClear, out bool isIgnored))
        {
            if (isIgnored) return;
            if (raiseShortcutStatus != null)
            {
                raiseShortcutStatus.Text = "Invalid shortcut";
                raiseShortcutStatus.Visibility = Visibility.Visible;
            }
            return;
        }

        if (raiseShortcutStatus != null)
        {
            raiseShortcutStatus.Text = "";
            raiseShortcutStatus.Visibility = Visibility.Collapsed;
        }

        if (isClear)
        {
            raiseShortcut.Text = "";
            ChangedCore();
            return;
        }

        raiseShortcut.Text = combo;
        ChangedCore();
    }

    private void ClearFetched_Click(object sender, RoutedEventArgs e)
    {
        LyricsService.Instance.ClearFetchedCache();
        RefreshCacheCounts();
    }

    private void ClearMine_Click(object sender, RoutedEventArgs e)
    {
        if (!_confirmClearMine)
        {
            _confirmClearMine = true;
            btnClearMine.Content = "Click again to confirm";
            _clearMineResetTimer.Stop();
            _clearMineResetTimer.Start();
            return;
        }
        _clearMineResetTimer.Stop();
        _confirmClearMine = false;
        LyricsService.Instance.ClearUserLyrics();
        RefreshCacheCounts();
        btnClearMine.Content = "Cleared";
        _clearMineResetTimer.Start();
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.GetDirectoryName(AppConfig.FilePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private string _latestReleaseUrl = UpdateService.ReleasesUrl;

    private void ApplyUpdateResult(UpdateCheckResult res)
    {
        if (res == null)
        {
            updateStatusText.Text = "Click Check for updates to query GitHub Releases.";
            btnOpenUpdate.Visibility = Visibility.Collapsed;
            return;
        }
        _latestReleaseUrl = string.IsNullOrWhiteSpace(res.ReleaseUrl) ? UpdateService.ReleasesUrl : res.ReleaseUrl;
        if (!res.Success)
        {
            updateStatusText.Text = $"Update check failed: {res.Error}";
            btnOpenUpdate.Visibility = Visibility.Collapsed;
        }
        else if (res.UpdateAvailable)
        {
            updateStatusText.Text = $"Update available: v{res.LatestVersion} (you are on v{App.VersionString}).";
            btnOpenUpdate.Content = $"Download v{res.LatestVersion}";
            btnOpenUpdate.Visibility = Visibility.Visible;
        }
        else
        {
            updateStatusText.Text = $"You are up to date (v{App.VersionString}).";
            btnOpenUpdate.Visibility = Visibility.Collapsed;
        }
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        btnCheckUpdates.IsEnabled = false;
        updateStatusText.Text = "Checking GitHub Releases…";
        try
        {
            var res = await UpdateService.Instance.CheckForUpdatesAsync();
            ApplyUpdateResult(res);
        }
        finally
        {
            if (btnCheckUpdates != null) btnCheckUpdates.IsEnabled = true;
        }
    }

    private void OpenUpdateUrl_Click(object sender, RoutedEventArgs e) => OpenExternalUrl(_latestReleaseUrl);
    private void OpenGitHub_Click(object sender, RoutedEventArgs e) => OpenExternalUrl(UpdateService.RepoUrl);
    private void OpenReleases_Click(object sender, RoutedEventArgs e) => OpenExternalUrl(UpdateService.ReleasesUrl);

    private static void OpenExternalUrl(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return;
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
    }

    private void OpenLogFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(Logger.Path))
                Process.Start(new ProcessStartInfo(Logger.Path) { UseShellExecute = true });
        }
        catch { }
    }

    private void ResetPlacement_Click(object sender, RoutedEventArgs e)
    {
        if (App.Config != null)
        {
            App.Config.floatingPanelWidth = null;
            App.Config.floatingLyricsWidth = null;
            App.Config.chipHeight = 0;
            App.Config.popupWidth = null;
            App.Config.popupHeight = null;
            App.Config.popupLyricsCollapsed = false;
            App.Config.Save();
        }
        App.Instance?.ResetChipPosition();
        btnResetPlacement.Content = "Reset!";
        _resetPlacementTimer?.Stop();
        _resetPlacementTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.8) };
        _resetPlacementTimer.Tick += (_, _) =>
        {
            _resetPlacementTimer?.Stop();
            if (!_closed && btnResetPlacement != null)
                btnResetPlacement.Content = "Reset";
        };
        _resetPlacementTimer.Start();
    }
}
