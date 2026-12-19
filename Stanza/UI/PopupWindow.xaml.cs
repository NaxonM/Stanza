// language: C#, file: UI/PopupWindow.xaml.cs, runtime: .NET 9 (WPF), target: Windows 10/11 x64
// Redesigned PopupWindow: Lyrics-first (380x560) with top-right frosted pill toolbar
// (Orig | Both | Trans · Lang · Aa · Edit), Volume/Pin/More header popovers, and
// collapsible Compact mode (380x250) with bottom "Show lyrics" teaser bar.
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Stanza.Models;
using Stanza.Services;

namespace Stanza.UI;

public partial class PopupWindow : Window
{
    public const double DefaultPopupWidth = 380;
    public const double DefaultPopupHeight = 560;
    public const double CompactPopupHeight = 250;
    public const double MinPopupWidth = 320;
    public const double MinPopupHeight = 380;
    private const int WmNcHitTest = 0x0084;
    private const int ResizeBorderDip = 7;

    private static readonly string[] QuickLanguages =
    [
        "English", "Persian", "Turkish", "Arabic", "Spanish",
        "French", "German", "Japanese", "Korean", "Russian", "Chinese"
    ];

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    private Color _accent = (Color)ColorConverter.ConvertFromString("#4C8DFF");
    private Color _accentText = Colors.White;
    private bool _seekDragging;
    private bool _volumeDragging;
    private readonly List<TextBlock> _lyricBlocks = new();
    private readonly List<TextBlock> _lyricSubBlocks = new();
    private readonly List<Border> _lyricRows = new();
    private int _currentIndexInSong = -1;
    private double _lastPositionSec = -1;
    private readonly DispatcherTimer _tick;
    private readonly DispatcherTimer _wheelSaveDebounce;
    private readonly DispatcherTimer _resizeSaveDebounce;
    private bool _allowResizePersist;
    private bool _pinned;
    private bool _manuallyPositioned;
    private bool _lyricsCollapsed;
    private bool _userScrolledAway;
    private bool _suppressVolumeSync;
    private bool _suppressSelfConfigRefresh;
    private long _lastDeactivatedHideMs;
    private long _seekGuardUntilMs;
    private double _seekTargetSec;

    public PopupWindow()
    {
        InitializeComponent();
        _lyricsCollapsed = App.Config?.popupLyricsCollapsed ?? false;

        SourceInitialized += (_, _) =>
        {
            var src = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            src?.AddHook(WndProc);
        };

        popupBg.SizeChanged += (_, _) =>
        {
            double bw = popupBg.ActualWidth;
            double bh = popupBg.ActualHeight;
            if (bw > 0 && bh > 0)
                popupBg.Clip = new RectangleGeometry(new Rect(0, 0, bw, bh), 12, 12);
        };
        backdropLayer.SizeChanged += (_, _) =>
        {
            double w = backdropLayer.ActualWidth;
            double h = backdropLayer.ActualHeight;
            if (w > 0 && h > 0)
                backdropLayer.Clip = new RectangleGeometry(new Rect(0, 0, w, h), 11, 11);
        };
        bigArtClipHost.SizeChanged += (_, _) =>
        {
            double w = bigArtClipHost.ActualWidth;
            double h = bigArtClipHost.ActualHeight;
            if (w > 0 && h > 0)
                bigArtClipHost.Clip = new RectangleGeometry(new Rect(0, 0, w, h), 7, 7);
        };

        seekSlider.KeyUp += SeekSlider_KeyUp;
        seekSlider.LostMouseCapture += (_, _) => _seekDragging = false;
        volumeSlider.LostMouseCapture += (_, _) =>
        {
            if (_volumeDragging)
            {
                _volumeDragging = false;
                RefreshVolumeUi();
            }
        };
        if (App.Instance != null)
        {
            App.Instance.AccentChanged += OnAccent;
            App.Instance.ConfigChanged += OnConfigChanged;
        }
        MediaService.Instance.PropertyChanged += OnMedia;
        LyricsService.Instance.PropertyChanged += OnLyrics;
        TranslationService.Instance.PropertyChanged += OnTranslation;

        _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _tick.Tick += (_, _) => TickRefresh();

        _wheelSaveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _wheelSaveDebounce.Tick += (_, _) =>
        {
            _wheelSaveDebounce.Stop();
            App.Config.Save();
            NotifyConfigWithoutSelfRebuild();
        };

        _resizeSaveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _resizeSaveDebounce.Tick += (_, _) =>
        {
            _resizeSaveDebounce.Stop();
            App.Config.Save();
        };

        SizeChanged += (_, _) =>
        {
            if (!IsVisible) return;
            ApplyResponsiveLayout(ActualHeight > 0 ? ActualHeight : Height);
            if (ActualWidth > 0 && ActualHeight > 0 && _allowResizePersist)
            {
                int w = (int)Math.Round(ActualWidth);
                int h = (int)Math.Round(ActualHeight);
                bool changed = false;
                if (w >= MinPopupWidth && App.Config.popupWidth != w)
                {
                    App.Config.popupWidth = w;
                    changed = true;
                }
                if (!_lyricsCollapsed && h >= MinPopupHeight && App.Config.popupHeight != h)
                {
                    App.Config.popupHeight = h;
                    changed = true;
                }
                if (changed)
                {
                    _resizeSaveDebounce.Stop();
                    _resizeSaveDebounce.Start();
                }
            }
            if (!_userScrolledAway && !_lyricsCollapsed)
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () => ScrollCurrentLine(animate: false));
        };

        Deactivated += (_, _) =>
        {
            _seekDragging = false;
            if (_volumeDragging)
            {
                _volumeDragging = false;
                RefreshVolumeUi();
            }
            CloseAllPopovers();
            if (_wheelSaveDebounce.IsEnabled)
            {
                _wheelSaveDebounce.Stop();
                App.Config.Save();
            }
            if (_resizeSaveDebounce.IsEnabled)
            {
                _resizeSaveDebounce.Stop();
                App.Config.Save();
            }
            if (!editor.IsVisible && !_pinned)
            {
                _lastDeactivatedHideMs = Environment.TickCount64;
                _tick.Stop();
                Hide();
            }
            ReassertChip(Owner);
        };

        IsVisibleChanged += (_, e) =>
        {
            if (!(bool)e.NewValue)
            {
                CloseAllPopovers();
                if (editor.IsVisible) EditorClose();
                _allowResizePersist = false;
                _manuallyPositioned = false;
                _seekDragging = false;
                _volumeDragging = false;
                ResetManualScroll();
            }
        };

        lyricsScroll.PreviewMouseWheel += (_, _) =>
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
            if (lyricsScroll.Visibility != Visibility.Visible || lyricsScroll.ScrollableHeight <= 4 || _currentIndexInSong < 0)
                return;
            // Cancel any in-flight smooth-scroll clock so manual wheel scrolling isn't overridden
            lyricsScroll.BeginAnimation(SmoothScroll.OffsetProperty, null);
            SmoothScroll.SetOffset(lyricsScroll, lyricsScroll.VerticalOffset);
            _userScrolledAway = true;
            btnFollowLyric.Visibility = Visibility.Visible;
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (HasOpenPopover()) { CloseAllPopovers(); e.Handled = true; }
                else if (editor.IsVisible) { EditorClose(); e.Handled = true; }
                else Hide();
            }
            else if (e.Key == Key.Space && !editor.IsVisible && Keyboard.FocusedElement is not (TextBox or PasswordBox or Button))
            {
                MediaService.Instance.TogglePlayback();
                e.Handled = true;
            }
            else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                if (e.Key is Key.OemMinus or Key.Subtract)
                {
                    LyricsFontDecrease();
                    e.Handled = true;
                }
                else if (e.Key is Key.OemPlus or Key.Add)
                {
                    LyricsFontIncrease();
                    e.Handled = true;
                }
                else if (e.Key is Key.D0 or Key.NumPad0)
                {
                    LyricsFontReset();
                    e.Handled = true;
                }
            }
        };

        PreviewMouseWheel += OnWheel;
        Loaded += (_, _) =>
        {
            OnAccent();
            ApplyCollapseLayout(_lyricsCollapsed);
            RefreshAll();
        };
        Closed += (_, _) =>
        {
            _tick?.Stop();
            bool savePending = false;
            if (_wheelSaveDebounce?.IsEnabled == true)
            {
                _wheelSaveDebounce.Stop();
                savePending = true;
            }
            if (_resizeSaveDebounce?.IsEnabled == true)
            {
                _resizeSaveDebounce.Stop();
                savePending = true;
            }
            if (savePending)
                App.Config?.Save();
            if (App.Instance != null)
            {
                App.Instance.AccentChanged -= OnAccent;
                App.Instance.ConfigChanged -= OnConfigChanged;
            }
            MediaService.Instance.PropertyChanged -= OnMedia;
            LyricsService.Instance.PropertyChanged -= OnLyrics;
            TranslationService.Instance.PropertyChanged -= OnTranslation;
        };
    }

    public void ToggleNear(Window anchor)
    {
        Logger.Log($"popup ToggleNear: visible={IsVisible}");
        if (IsVisible) { _tick.Stop(); Hide(); ReassertChip(anchor); return; }
        if (Environment.TickCount64 - _lastDeactivatedHideMs < 250) return;

        if (Owner != anchor) Owner = anchor;

        _allowResizePersist = false;
        _lyricsCollapsed = App.Config?.popupLyricsCollapsed ?? false;
        CloseAllPopovers();
        ResetManualScroll();
        RefreshAll();
        ApplyCollapseLayout(_lyricsCollapsed);
        ApplySavedSize(anchor);
        ApplyResponsiveLayout(Height);
        PositionNear(anchor);
        Show();
        Activate();
        Focus();
        _tick.Start();
        ReassertChip(anchor);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _allowResizePersist = true;
            if (!_lyricsCollapsed)
                ScrollCurrentLine(animate: false);
        });
        Logger.Log($"popup shown at ({Left:F0},{Top:F0}) {Width:F0}x{Height:F0} collapsed={_lyricsCollapsed}");
    }

    public bool IsPinned => _pinned;
    public bool IsManuallyPositioned => _manuallyPositioned;
    public bool IsLyricsCollapsed => _lyricsCollapsed;

    public void SetPinned(bool pinned)
    {
        _pinned = pinned;
        if (!pinned) _manuallyPositioned = false;
        RefreshPinVisual();
    }

    public static bool ShouldAllowHeaderDrag(DependencyObject originalSource, DependencyObject bigArtElement)
    {
        var cur = originalSource;
        while (cur != null)
        {
            if (ReferenceEquals(cur, bigArtElement) || cur is Button)
                return false;
            DependencyObject next = null;
            try { next = VisualTreeHelper.GetParent(cur); } catch { }
            cur = next ?? LogicalTreeHelper.GetParent(cur);
        }
        return true;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (!ShouldAllowHeaderDrag(e.OriginalSource as DependencyObject, bigArt)) return;
        try
        {
            DragMove();
            if (_pinned) _manuallyPositioned = true;
        }
        catch { }
    }

    private void PinPopup_Click(object sender, RoutedEventArgs e)
    {
        SetPinned(!_pinned);
        if (morePopover.Visibility == Visibility.Visible)
            CloseAllPopovers();
    }

    private void RefreshPinVisual()
    {
        var readable = EnsureReadableOnDark(_accent, 0.50);
        if (pinIcon != null && btnPinPopup != null)
        {
            pinIcon.Stroke = _pinned
                ? new SolidColorBrush(readable)
                : new SolidColorBrush(Color.FromArgb(0xBF, 0xFF, 0xFF, 0xFF));
            btnPinPopup.Background = _pinned
                ? new SolidColorBrush(Color.FromArgb(0x28, _accent.R, _accent.G, _accent.B))
                : Brushes.Transparent;
            btnPinPopup.ToolTip = _pinned ? "Pinned open (click to unpin)" : "Pin on top";
        }
        if (miPinCheck != null)
        {
            miPinCheck.Visibility = _pinned ? Visibility.Visible : Visibility.Collapsed;
            miPinCheck.Stroke = new SolidColorBrush(readable);
        }
    }

    public void SetLyricsCollapsed(bool collapsed, bool persist = true)
    {
        if (_lyricsCollapsed == collapsed) return;
        _lyricsCollapsed = collapsed;

        if (persist && App.Config != null)
        {
            App.Config.popupLyricsCollapsed = collapsed;
            App.Config.Save();
            NotifyConfigWithoutSelfRebuild();
        }

        double prevBottom = Top + (ActualHeight > 0 ? ActualHeight : Height);
        bool suppressPersist = _allowResizePersist;
        _allowResizePersist = false;
        try
        {
            ApplyCollapseLayout(collapsed);
            ApplySavedSize(Owner ?? this);
            ApplyResponsiveLayout(Height);

            if (IsVisible)
            {
                var wa = ScreenHelper.GetWorkingAreaDip(Owner ?? this);
                double newH = Height;
                Top = Math.Clamp(prevBottom - newH, wa.Top + 4, Math.Max(wa.Top + 4, wa.Bottom - newH - 4));
            }
        }
        finally
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                _allowResizePersist = suppressPersist;
                if (!collapsed && !_userScrolledAway)
                    ScrollCurrentLine(animate: false);
            });
        }
    }

    private void ApplyCollapseLayout(bool collapsed)
    {
        if (collapsed && editor != null && editor.IsVisible)
            EditorClose();
        if (rootPad?.RowDefinitions.Count >= 5)
        {
            rootPad.RowDefinitions[1].Height = collapsed
                ? new GridLength(0)
                : new GridLength(1, GridUnitType.Star);
        }

        if (lyricsCard != null)
            lyricsCard.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        if (btnExpandLyrics != null)
            btnExpandLyrics.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
        if (btnPinPopup != null)
            btnPinPopup.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        if (rootPad != null)
            rootPad.Margin = collapsed ? new Thickness(18, 16, 18, 14) : new Thickness(18, 16, 18, 18);
        if (headerGrid != null && collapsed)
            headerGrid.Margin = new Thickness(0, 0, 0, 12);
        if (seekGrid != null)
            seekGrid.Margin = collapsed ? new Thickness(0, 0, 0, 10) : new Thickness(0, 0, 0, 12);
        if (miToggleCollapseText != null)
            miToggleCollapseText.Text = collapsed ? "Show lyrics" : "Collapse lyrics";

        UpdatePlayButtonSize(collapsed, collapsed ? CompactPopupHeight : Height);
        UpdateCompactLyricPreview();
    }

    private void ExpandLyrics_Click(object sender, RoutedEventArgs e) => SetLyricsCollapsed(false);

    private void MoreToggleCollapse_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        SetLyricsCollapsed(!_lyricsCollapsed);
    }

    public static bool IsCompactHeightMode(double height) => height > 0 && height < 430;

    private void UpdatePlayButtonSize(bool collapsed, double height)
    {
        if (btnPlay == null) return;
        double playDim = collapsed ? 56 : (IsCompactHeightMode(height) ? 52 : 60);
        btnPlay.Width = playDim;
        btnPlay.Height = playDim;
    }

    private void ApplyResponsiveLayout(double height)
    {
        if (_lyricsCollapsed)
        {
            UpdatePlayButtonSize(true, CompactPopupHeight);
            return;
        }
        bool compact = IsCompactHeightMode(height);
        if (rootPad != null)
            rootPad.Margin = compact ? new Thickness(14, 12, 14, 12) : new Thickness(18, 16, 18, 18);
        if (headerGrid != null)
            headerGrid.Margin = compact ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 0, 12);
        if (lyricsCard != null)
            lyricsCard.Margin = compact ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 0, 12);
        if (seekGrid != null)
            seekGrid.Margin = compact ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 0, 12);
        UpdatePlayButtonSize(false, height);
    }

    private static void ReassertChip(Window anchor) => (anchor as ChipWindow)?.ReassertTopmost();

    public void ForceClose() => Close();

    private void ApplySavedSize(Window anchor)
    {
        var wa = ScreenHelper.GetWorkingAreaDip(anchor);
        double maxW = Math.Max(MinPopupWidth, wa.Width - 16);
        double maxH = Math.Max(MinPopupHeight, wa.Height - 16);
        var (w, h) = ClampPopupSize(App.Config?.popupWidth, App.Config?.popupHeight, maxW, maxH);
        Width = w;
        if (_lyricsCollapsed)
        {
            MinHeight = CompactPopupHeight;
            MaxHeight = CompactPopupHeight;
            Height = CompactPopupHeight;
        }
        else
        {
            MinHeight = MinPopupHeight;
            MaxHeight = double.PositiveInfinity;
            Height = h;
        }
    }

    public static (double Width, double Height) ClampPopupSize(int? savedW, int? savedH, double maxW, double maxH)
    {
        bool isLegacyDefault = (savedW == 400 && savedH == 640) || (savedW == 360 && savedH == 500);
        double targetW = !isLegacyDefault && savedW is > 0 ? savedW.Value : DefaultPopupWidth;
        double targetH = !isLegacyDefault && savedH is > 0 ? savedH.Value : DefaultPopupHeight;
        double clampedW = Math.Clamp(targetW, MinPopupWidth, Math.Max(MinPopupWidth, maxW));
        double clampedH = Math.Clamp(targetH, MinPopupHeight, Math.Max(MinPopupHeight, maxH));
        return (Math.Round(clampedW), Math.Round(clampedH));
    }

    public static int HitTestBorder(int x, int y, int left, int top, int right, int bottom, int borderPx)
    {
        bool onLeft = x < left + borderPx;
        bool onRight = x >= right - borderPx;
        bool onTop = y < top + borderPx;
        bool onBottom = y >= bottom - borderPx;

        if (onTop && onLeft) return 13;     // HTTOPLEFT
        if (onTop && onRight) return 14;    // HTTOPRIGHT
        if (onBottom && onLeft) return 16;  // HTBOTTOMLEFT
        if (onBottom && onRight) return 17; // HTBOTTOMRIGHT
        if (onLeft) return 10;              // HTLEFT
        if (onRight) return 11;             // HTRIGHT
        if (onTop) return 12;               // HTTOP
        if (onBottom) return 15;            // HTBOTTOM
        return 1;                           // HTCLIENT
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
            int hit = HitTestBorder(x, y, r.Left, r.Top, r.Right, r.Bottom, borderPx);
            if (hit != 1)
            {
                handled = true;
                return new IntPtr(hit);
            }
        }
        return IntPtr.Zero;
    }

    private void PositionNear(Window anchor)
    {
        if (_pinned && _manuallyPositioned) return;
        var wa = ScreenHelper.GetWorkingAreaDip(anchor);
        double w = !double.IsNaN(Width) && Width > 10 ? Width : (ActualWidth > 10 ? ActualWidth : DefaultPopupWidth);
        double h = !double.IsNaN(Height) && Height > 10 ? Height : (ActualHeight > 10 ? ActualHeight : DefaultPopupHeight);
        var anchorRect = new Rect(anchor.Left, anchor.Top, anchor.ActualWidth, anchor.ActualHeight);
        var (posLeft, posTop) = ScreenHelper.CalculatePositionNear(wa, anchorRect, w, h);
        Left = posLeft;
        Top = posTop;
    }

    // ── accent / config ──────────────────────────────────────────────────────
    private static Color BlendColor(Color baseCol, Color tint, double amount)
    {
        byte r = (byte)Math.Clamp(baseCol.R + (tint.R - baseCol.R) * amount, 0, 255);
        byte g = (byte)Math.Clamp(baseCol.G + (tint.G - baseCol.G) * amount, 0, 255);
        byte b = (byte)Math.Clamp(baseCol.B + (tint.B - baseCol.B) * amount, 0, 255);
        return Color.FromRgb(r, g, b);
    }

    private static Color ContrastDarkOn(Color accent)
    {
        double lum = (0.2126 * accent.R + 0.7152 * accent.G + 0.0722 * accent.B) / 255.0;
        return lum >= 0.34 ? Color.FromRgb(0x0D, 0x1A, 0x1E) : Colors.White;
    }

    private static Color DeriveThumbColor(Color accent) => BlendColor(accent, Colors.White, 0.30);

    private void OnAccent()
    {
        Dispatcher.Invoke(() =>
        {
            _accent = App.Instance?.Accent ?? _accent;
            _accentText = App.Instance?.AccentText ?? ContrastDarkOn(_accent);
            if (!IsVisible) return;
            ApplyAccentBrushes();
            RefreshTransport();
            ApplyTranslationToPopup();
            RepaintLyricColors();
            RefreshVolumeUi();
        });
    }

    private void ApplyAccentBrushes()
    {
        var accentBrush = new SolidColorBrush(_accent);
        var darkBase = Color.FromRgb(0x14, 0x1B, 0x1E);
        if (bgStopTop != null)
            bgStopTop.Color = BlendColor(darkBase, _accent, 0.17);
        if (bgStopBottom != null)
            bgStopBottom.Color = darkBase;

        btnPlay.ApplyTemplate();
        var circle = btnPlay.Template?.FindName("circle", btnPlay) as Ellipse;
        if (circle != null) circle.Fill = accentBrush;
        var glyph = btnPlay.Template?.FindName("glyph", btnPlay) as Path;
        if (glyph != null) glyph.Fill = new SolidColorBrush(ContrastDarkOn(_accent));

        var thumbBrush = new SolidColorBrush(DeriveThumbColor(_accent));
        seekSlider.Tag = accentBrush;
        seekSlider.Foreground = thumbBrush;
        volumeSlider.Tag = accentBrush;
        volumeSlider.Foreground = thumbBrush;
        shuffleDot.Fill = accentBrush;
        repeatDot.Fill = accentBrush;

        backdropTint.Background = new SolidColorBrush(Color.FromArgb(0x20, _accent.R, _accent.G, _accent.B));

        if (btnEditorSave != null)
        {
            btnEditorSave.Background = accentBrush;
            btnEditorSave.Foreground = new SolidColorBrush(ContrastDarkOn(_accent));
        }
        if (editorSourceBadge != null)
            editorSourceBadge.Foreground = new SolidColorBrush(EnsureReadableOnDark(_accent, 0.55));
        if (editorBody != null)
        {
            var readableEditorAccent = EnsureReadableOnDark(_accent, 0.55);
            editorBody.CaretBrush = new SolidColorBrush(readableEditorAccent);
            editorBody.SelectionBrush = new SolidColorBrush(readableEditorAccent);
            editorBody.SelectionOpacity = 0.45;
        }

        RefreshPinVisual();
    }

    private void NotifyConfigWithoutSelfRebuild()
    {
        _suppressSelfConfigRefresh = true;
        try { App.Instance?.NotifyConfigChanged(); }
        finally { _suppressSelfConfigRefresh = false; }
    }

    private void OnConfigChanged() => Dispatcher.Invoke(() =>
    {
        if (_suppressSelfConfigRefresh || !IsVisible) return;
        ApplyConfigLive();
    });

    private void ApplyConfigLive()
    {
        bool targetCollapsed = App.Config?.popupLyricsCollapsed ?? false;
        if (targetCollapsed != _lyricsCollapsed)
            SetLyricsCollapsed(targetCollapsed, persist: false);

        var ls = LyricsService.Instance;
        if (ls.State == "synced" && ls.SyncedLyrics != null && _lyricRows.Count == ls.SyncedLyrics.Count && _lyricRows.Count > 0)
        {
            ApplyAccentBrushes();
            RefreshHeader();
            RefreshArtwork();
            RefreshPicker();
            RefreshTransport();
            RefreshSeek();
            RefreshVolumeUi();
            UpdateEditButton();
            ApplyBackdrop();

            var fam = string.IsNullOrEmpty(App.Config.lyricsFontFamily)
                ? new FontFamily("Segoe UI") : new FontFamily(App.Config.lyricsFontFamily);
            foreach (var tb in _lyricBlocks) tb.FontFamily = fam;
            foreach (var subTb in _lyricSubBlocks) subTb.FontFamily = fam;

            ApplyTranslationToPopup();
            RepaintLyricColors();
            UpdateCompactLyricPreview();
            lyricsScroll.UpdateLayout();
            if (!_userScrolledAway && !_lyricsCollapsed)
                ScrollCurrentLine(animate: false);
            return;
        }
        RefreshAll();
    }

    // ── Popovers (Volume / Font / Language / More) ───────────────────────────
    private bool HasOpenPopover() =>
        volumePopover.Visibility == Visibility.Visible ||
        fontPopover.Visibility == Visibility.Visible ||
        langPopover.Visibility == Visibility.Visible ||
        morePopover.Visibility == Visibility.Visible;

    private void CloseAllPopovers()
    {
        volumePopover.Visibility = Visibility.Collapsed;
        fontPopover.Visibility = Visibility.Collapsed;
        langPopover.Visibility = Visibility.Collapsed;
        morePopover.Visibility = Visibility.Collapsed;
        overlayDismissLayer.Visibility = Visibility.Collapsed;
    }

    private void TogglePopover(Border popover)
    {
        bool opening = popover.Visibility != Visibility.Visible;
        CloseAllPopovers();
        if (opening)
        {
            popover.Visibility = Visibility.Visible;
            overlayDismissLayer.Visibility = Visibility.Visible;
        }
    }

    private void OverlayDismiss_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        CloseAllPopovers();
    }

    private void VolumeButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshVolumeUi();
        TogglePopover(volumePopover);
    }

    private void PositionPopoverUnder(Border popover, FrameworkElement anchor, bool alignRight = false)
    {
        if (popupBg == null || popover == null || anchor == null || popupBg.ActualWidth <= 0) return;
        try
        {
            var pt = anchor.TranslatePoint(new Point(0, anchor.ActualHeight), popupBg);
            double popW = popover.Width > 0 ? popover.Width : popover.ActualWidth;
            if (double.IsNaN(popW) || popW <= 0)
            {
                popover.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                popW = popover.DesiredSize.Width;
            }
            if (double.IsNaN(popW) || popW <= 0) popW = 180;
            double left = alignRight ? (pt.X + anchor.ActualWidth - popW) : pt.X;
            double maxLeft = Math.Max(18, popupBg.ActualWidth - popW - 18);
            left = Math.Clamp(left, 18, maxLeft);
            double top = Math.Max(18, pt.Y + 6);
            popover.HorizontalAlignment = HorizontalAlignment.Left;
            popover.VerticalAlignment = VerticalAlignment.Top;
            popover.Margin = new Thickness(Math.Round(left), Math.Round(top), 0, 0);
            if (popover == langPopover && popupBg.ActualHeight > 0)
                popover.MaxHeight = Math.Max(120, popupBg.ActualHeight - top - 14);
        }
        catch { }
    }

    private static Viewbox MakeScaledCheckIcon(Brush stroke, double size = 13)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(new Path
        {
            Data = (Geometry)Application.Current.Resources["IcCheck"],
            Stroke = stroke,
            StrokeThickness = 2.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
        });
        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Child = canvas,
        };
    }

    private void FontMenu_Click(object sender, RoutedEventArgs e)
    {
        RefreshFontBadges();
        TogglePopover(fontPopover);
        if (fontPopover.Visibility == Visibility.Visible)
            PositionPopoverUnder(fontPopover, btnFontMenu, alignRight: true);
    }

    private void RefreshFontBadges()
    {
        if (lyricsSizeBadge != null)
            lyricsSizeBadge.Text = $"{App.Config.popupLyricsFontSize}pt";
        if (transSizeBadge != null)
            transSizeBadge.Text = $"{App.Config.popupTranslationFontSize}pt";
    }

    private void LangChip_Click(object sender, RoutedEventArgs e)
    {
        RebuildLanguagePopover();
        TogglePopover(langPopover);
        if (langPopover.Visibility == Visibility.Visible)
            PositionPopoverUnder(langPopover, transPillBorder);
    }

    private void RebuildLanguagePopover()
    {
        langListPanel.Children.Clear();
        var ts = TranslationService.Instance;
        string cur = (App.Config?.aiTranslateTargetLang ?? "English").Trim();
        var accentBrush = new SolidColorBrush(EnsureReadableOnDark(_accent, 0.55));
        foreach (var lang in QuickLanguages)
        {
            bool selected = string.Equals(lang, cur, StringComparison.OrdinalIgnoreCase);
            var row = new Grid();
            row.Children.Add(new TextBlock
            {
                Text = lang,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = selected ? accentBrush : new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF0)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 18, 0),
            });
            if (selected)
                row.Children.Add(MakeScaledCheckIcon(accentBrush, 12));
            var btn = new Button
            {
                Style = (Style)FindResource("MenuRowButton"),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = row,
            };
            btn.Click += (_, _) =>
            {
                CloseAllPopovers();
                if (App.Config == null) return;
                App.Config.aiTranslateEnabled = true;
                App.Config.aiTranslateTargetLang = lang;
                if (string.Equals(App.Config.aiTranslateDisplayMode, "original", StringComparison.OrdinalIgnoreCase))
                    App.Config.aiTranslateDisplayMode = "bilingual";
                App.Config.Save();
                NotifyConfigWithoutSelfRebuild();
                _ = TranslationService.Instance.TranslateCurrentAsync(force: false);
                ApplyTranslationToPopup();
                RepaintLyricColors();
                UpdateCompactLyricPreview();
            };
            langListPanel.Children.Add(btn);
        }

        langListPanel.Children.Add(new Border
        {
            Height = 1,
            Background = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(6, 4, 6, 4),
        });

        bool hasErr = ts.State == "error";
        var setupBtn = new Button
        {
            Style = (Style)FindResource("MenuRowButton"),
            Content = new TextBlock
            {
                Text = hasErr ? "Setup AI key…" : "AI Translation Settings…",
                Foreground = hasErr
                    ? new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71))
                    : new SolidColorBrush(Color.FromRgb(0xB8, 0xC4, 0xCC)),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            },
            ToolTip = hasErr ? ts.ErrorMessage : "Open AI Translation settings",
        };
        setupBtn.Click += (_, _) =>
        {
            CloseAllPopovers();
            App.Instance?.ShowSettings("translation");
        };
        langListPanel.Children.Add(setupBtn);
    }

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshPinVisual();
        RefreshPicker();
        if (miToggleCollapseText != null)
            miToggleCollapseText.Text = _lyricsCollapsed ? "Show lyrics" : "Collapse lyrics";
        if (miTranslateAction != null)
            miTranslateAction.Text = TranslationService.Instance.State == "translating" ? "Translating…" : "Re-translate track";
        TogglePopover(morePopover);
    }

    private void MoreRetranslate_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        if (App.Config == null) return;
        App.Config.aiTranslateEnabled = true;
        if (string.Equals(App.Config.aiTranslateDisplayMode, "original", StringComparison.OrdinalIgnoreCase))
            App.Config.aiTranslateDisplayMode = "bilingual";
        App.Config.Save();
        NotifyConfigWithoutSelfRebuild();
        _ = TranslationService.Instance.TranslateCurrentAsync(force: true);
        ApplyTranslationToPopup();
    }

    private void RetryTranslation_Click(object sender, RoutedEventArgs e)
    {
        _ = TranslationService.Instance.TranslateCurrentAsync(force: true);
    }

    private void OpenTranslationSettings_Click(object sender, RoutedEventArgs e)
    {
        App.Instance?.ShowSettings("translation");
    }

    private void MoreSettings_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopovers();
        App.Instance?.ShowSettings();
    }

    // ── media events ─────────────────────────────────────────────────────────
    private void OnMedia(object sender, PropertyChangedEventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            if (!IsVisible) return;
            switch (e.PropertyName)
            {
                case "Track":
                    _seekGuardUntilMs = 0;
                    RefreshHeader();
                    break;
                case "Artist":
                case "Album":
                    RefreshHeader();
                    break;
                case "Ready":
                case "Identity":
                    _seekGuardUntilMs = 0;
                    RefreshHeader();
                    RefreshPicker();
                    RefreshTransport();
                    RefreshSeek();
                    RefreshVolumeUi();
                    break;
                case "Volume":
                case "CanSetVolume":
                    RefreshVolumeUi();
                    break;
                case "Playing":
                    RefreshTransport();
                    break;
                case "Length":
                case "CanSeek":
                    RefreshSeek();
                    break;
                case "Shuffle":
                case "LoopStatus":
                case "CanShuffle":
                case "CanLoop":
                case "CanGoNext":
                case "CanGoPrevious":
                    RefreshTransport();
                    break;
                case "Artwork":
                    RefreshArtwork();
                    break;
            }
        });
    }

    private void OnLyrics(object sender, PropertyChangedEventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            if (!IsVisible) return;
            switch (e.PropertyName)
            {
                case nameof(LyricsService.State):
                case nameof(LyricsService.SyncedLyrics):
                    RebuildLyricsView();
                    RefreshSeek();
                    break;
                case nameof(LyricsService.HasUserLyrics):
                    UpdateEditButton();
                    if (!editor.IsVisible && btnRemoveMine != null)
                        btnRemoveMine.Visibility = LyricsService.Instance.HasUserLyrics
                            ? Visibility.Visible : Visibility.Collapsed;
                    break;
            }
        });
    }

    private void RefreshAll()
    {
        ApplyAccentBrushes();
        RefreshHeader();
        RefreshArtwork();
        RefreshPicker();
        RefreshTransport();
        RefreshSeek();
        RefreshVolumeUi();
        RebuildLyricsView();
        UpdateEditButton();
        ApplyBackdrop();
    }

    private void OnTranslation(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TranslationService.State) or nameof(TranslationService.TranslatedLines)
            or nameof(TranslationService.TranslatedPlain) or nameof(TranslationService.ErrorMessage))
        {
            Dispatcher.Invoke(() =>
            {
                if (!IsVisible) return;
                ApplyTranslationToPopup();
                RepaintLyricColors();
                UpdateCompactLyricPreview();
                if (!_userScrolledAway && !_lyricsCollapsed)
                    ScrollCurrentLine(animate: false);
            });
        }
    }

    public static (bool Enabled, string Mode) NextTranslateDisplayMode(bool currentEnabled, string currentMode)
    {
        if (!currentEnabled || string.Equals(currentMode, "original", StringComparison.OrdinalIgnoreCase))
            return (true, "bilingual");
        if (string.Equals(currentMode, "bilingual", StringComparison.OrdinalIgnoreCase))
            return (true, "translated");
        return (true, "original");
    }

    public static string FormatPlainTranslation(string rawPlain, IReadOnlyList<string> translatedLines, string mode)
    {
        if (string.Equals(mode, "original", StringComparison.OrdinalIgnoreCase) ||
            translatedLines == null || translatedLines.Count == 0)
        {
            return rawPlain ?? "";
        }

        if (string.Equals(mode, "translated", StringComparison.OrdinalIgnoreCase))
            return string.Join("\n", translatedLines);

        var origLines = (rawPlain ?? "").Replace("\r\n", "\n").Split('\n');
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < origLines.Length; i++)
        {
            string orig = origLines[i];
            sb.Append(orig);
            if (!string.IsNullOrWhiteSpace(orig) && i < translatedLines.Count)
            {
                string tr = (translatedLines[i] ?? "").Trim();
                if (!string.IsNullOrEmpty(tr) && !string.Equals(tr, orig.Trim(), StringComparison.OrdinalIgnoreCase))
                    sb.Append('\n').Append("  ").Append(tr);
            }
            if (i < origLines.Length - 1) sb.Append('\n');
        }
        return sb.ToString();
    }

    private void ModeOrig_Click(object sender, RoutedEventArgs e) => SetTranslationDisplayMode("original");
    private void ModeBoth_Click(object sender, RoutedEventArgs e) => SetTranslationDisplayMode("bilingual");

    private void ModeTrans_Click(object sender, RoutedEventArgs e)
    {
        var c = App.Config;
        string mode = (c?.aiTranslateEnabled == true) ? (c.aiTranslateDisplayMode ?? "bilingual") : "original";
        if (mode == "translated")
        {
            LangChip_Click(sender, e);
            return;
        }
        SetTranslationDisplayMode("translated");
    }

    private void ModeTrans_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        LangChip_Click(sender, e);
    }

    private void SetTranslationDisplayMode(string targetMode)
    {
        var c = App.Config;
        if (c == null) return;

        c.aiTranslateEnabled = targetMode != "original" || c.aiTranslateEnabled;
        c.aiTranslateDisplayMode = targetMode;
        c.Save();
        NotifyConfigWithoutSelfRebuild();

        if (targetMode != "original" && TranslationService.Instance.State is not ("ready" or "translating" or "skipped"))
            _ = TranslationService.Instance.TranslateCurrentAsync(force: false);

        ApplyTranslationToPopup();
        RepaintLyricColors();
        UpdateCompactLyricPreview();
        if (!_userScrolledAway && !_lyricsCollapsed)
            ScrollCurrentLine(animate: false);
    }

    private void StyleModePill(Button btn, bool active)
    {
        if (btn == null) return;
        btn.Background = active ? new SolidColorBrush(_accent) : Brushes.Transparent;
        btn.Foreground = active
            ? new SolidColorBrush(ContrastDarkOn(_accent))
            : new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
        btn.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
    }

    private void StyleTransPill(bool active, bool hasError)
    {
        if (transPillBorder == null || langChipText == null || langChipChevron == null) return;
        Color fgCol = active ? ContrastDarkOn(_accent) : Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF);
        transPillBorder.Background = active ? new SolidColorBrush(_accent) : Brushes.Transparent;
        langChipText.Foreground = new SolidColorBrush(fgCol);
        langChipText.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        langChipChevron.Stroke = hasError && !active
            ? new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71))
            : new SolidColorBrush(fgCol);
    }

    private void ApplyTranslationToPopup()
    {
        var c = App.Config;
        var ls = LyricsService.Instance;
        var ts = TranslationService.Instance;
        string mode = (c?.aiTranslateEnabled == true) ? (c.aiTranslateDisplayMode ?? "bilingual") : "original";
        bool active = c?.aiTranslateEnabled == true && mode != "original";
        bool translationReady = ts.MatchesCurrentLyrics();

        bool showToolbar = ls.State is "synced" or "unsynced";
        if (modePillGroup != null)
            modePillGroup.Visibility = showToolbar ? Visibility.Visible : Visibility.Collapsed;

        if (translationErrorBanner != null)
        {
            bool showErr = showToolbar && active && ts.State == "error";
            translationErrorBanner.Visibility = showErr ? Visibility.Visible : Visibility.Collapsed;
            if (showErr && translationErrorText != null)
            {
                string msg = string.IsNullOrWhiteSpace(ts.ErrorMessage) ? "Translation failed" : ts.ErrorMessage.Trim();
                translationErrorText.Text = msg;
                translationErrorText.ToolTip = msg;
            }
        }

        StyleModePill(btnModeOrig, mode == "original");
        StyleModePill(btnModeBoth, mode != "original" && mode != "translated");
        StyleTransPill(mode == "translated", active && ts.State == "error");

        if (langChipText != null && btnModeTrans != null && btnLangChevron != null)
        {
            string targetLang = string.IsNullOrWhiteSpace(c?.aiTranslateTargetLang) ? "English" : c.aiTranslateTargetLang.Trim();
            langChipText.Text = targetLang;
            langChipText.Opacity = active && ts.State == "translating" ? 0.65 : 1.0;

            string tip = active && ts.State == "error"
                ? $"{ts.ErrorMessage} (click ▾ to setup)"
                : active && ts.State == "translating"
                    ? $"Translating into {targetLang}…"
                    : active && ts.State == "skipped"
                        ? $"Lyrics are already in {targetLang} (skipped) · Click ▾ to switch language"
                        : translationReady && !string.IsNullOrWhiteSpace(ts.ActiveRouteLabel)
                            ? $"{ts.ActiveRouteLabel} · Translated ({targetLang}) · Click ▾ to switch language"
                            : mode == "translated"
                                ? $"Showing {targetLang} only · Click to change language"
                                : $"Show {targetLang} only (right-click or ▾ to change language)";
            btnModeTrans.ToolTip = tip;
            btnLangChevron.ToolTip = "Choose target language";
        }

        if (ls.State == "unsynced" && plainText != null)
        {
            string displayPlain = translationReady
                ? FormatPlainTranslation(ls.PlainLyrics, ts.TranslatedLines, mode)
                : (ls.PlainLyrics ?? "");
            plainText.Text = displayPlain;
            plainText.FlowDirection = ChipView.IsRtlText(displayPlain) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        }

        if (ls.SyncedLyrics == null) return;
        for (int i = 0; i < _lyricBlocks.Count && i < ls.SyncedLyrics.Count; i++)
        {
            string orig = ls.SyncedLyrics[i].Text ?? "";
            string tr = translationReady ? ts.GetTranslatedLine(i) : null;
            var tb = _lyricBlocks[i];
            var subTb = i < _lyricSubBlocks.Count ? _lyricSubBlocks[i] : null;

            if (active && string.Equals(mode, "translated", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(tr))
            {
                tb.Text = tr;
                tb.FlowDirection = ChipView.IsRtlText(tr) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
                if (subTb != null) subTb.Visibility = Visibility.Collapsed;
            }
            else
            {
                tb.Text = orig;
                tb.FlowDirection = ChipView.IsRtlText(orig) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
                if (subTb != null)
                {
                    bool showSub = active
                        && string.Equals(mode, "bilingual", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(tr)
                        && !string.Equals(tr.Trim(), orig.Trim(), StringComparison.OrdinalIgnoreCase);
                    subTb.Text = showSub ? tr : "";
                    subTb.FlowDirection = ChipView.IsRtlText(tr) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
                    subTb.Visibility = showSub ? Visibility.Visible : Visibility.Collapsed;
                }
            }
        }
        UpdateCompactLyricPreview();
    }

    private void UpdateCompactLyricPreview()
    {
        if (compactLyricPreview == null) return;
        var ls = LyricsService.Instance;
        string text = "";

        if (ls.State == "synced" && ls.SyncedLyrics is { Count: > 0 } && _currentIndexInSong >= 0 && _currentIndexInSong < ls.SyncedLyrics.Count)
        {
            var c = App.Config;
            string mode = (c?.aiTranslateEnabled == true) ? (c.aiTranslateDisplayMode ?? "bilingual") : "original";
            bool wantTrans = c?.aiTranslateEnabled == true && mode != "original" && TranslationService.Instance.MatchesCurrentLyrics();
            string orig = ls.SyncedLyrics[_currentIndexInSong].Text ?? "";
            if (wantTrans)
            {
                string tr = TranslationService.Instance.GetTranslatedLine(_currentIndexInSong);
                text = !string.IsNullOrWhiteSpace(tr) ? tr : orig;
            }
            else
            {
                text = orig;
            }
        }

        if (string.IsNullOrWhiteSpace(text))
            text = "Show lyrics";

        compactLyricPreview.Text = text;
        compactLyricPreview.FlowDirection = ChipView.IsRtlText(text) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
    }

    private void RefreshHeader()
    {
        var m = MediaService.Instance;
        titleLabel.Text = m.Ready ? (m.Track ?? Strings.NoSongPlaying) : Strings.NoSongPlaying;
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(m.Artist)) parts.Add(m.Artist);
        if (!string.IsNullOrWhiteSpace(m.Album)) parts.Add(m.Album);
        subtitleLabel.Text = parts.Count > 0 ? string.Join(" · ", parts) : "";
        subtitleLabel.Visibility = string.IsNullOrEmpty(subtitleLabel.Text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshArtwork()
    {
        var img = MediaService.Instance.Artwork;
        if (img != null)
        {
            bigArtImg.Source = img;
            bigArtImg.Visibility = Visibility.Visible;
            bigArtNote.Visibility = Visibility.Collapsed;
        }
        else
        {
            bigArtImg.Source = null;
            bigArtImg.Visibility = Visibility.Collapsed;
            bigArtNote.Visibility = Visibility.Visible;
        }
        ApplyBackdrop();
    }

    private void ApplyBackdrop()
    {
        bool show = App.Config.popupBlurredBackdrop && bigArtImg.Source != null;
        backdropLayer.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            backdropImg.Source = bigArtImg.Source;
            double w = backdropLayer.ActualWidth;
            double h = backdropLayer.ActualHeight;
            if (w > 0 && h > 0)
                backdropLayer.Clip = new RectangleGeometry(new Rect(0, 0, w, h), 11, 11);
        }
    }

    private void RefreshPicker()
    {
        var m = MediaService.Instance;
        var items = m.Identities ?? new List<string>();
        if (playerSection == null || playerListPanel == null) return;
        playerSection.Visibility = items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        playerListPanel.Children.Clear();
        if (items.Count <= 1) return;

        var accentBrush = new SolidColorBrush(EnsureReadableOnDark(_accent, 0.55));
        foreach (var id in items)
        {
            bool active = string.Equals(id, m.Identity, StringComparison.Ordinal);
            var row = new Grid { Width = 178 };
            row.Children.Add(new TextBlock
            {
                Text = id,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = active ? accentBrush : new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF0)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 16, 0),
            });
            if (active)
                row.Children.Add(MakeScaledCheckIcon(accentBrush, 12));
            var btn = new Button
            {
                Style = (Style)FindResource("MenuRowButton"),
                Content = row,
            };
            btn.Click += (_, _) =>
            {
                CloseAllPopovers();
                MediaService.Instance.PinIdentity(id);
            };
            playerListPanel.Children.Add(btn);
        }
    }

    private void RefreshTransport()
    {
        var m = MediaService.Instance;
        btnPlay.IsEnabled = m.CanTogglePlayback;
        btnPlay.ToolTip = m.Playing ? Strings.Pause : Strings.Play;
        btnPlay.ApplyTemplate();
        var glyph = btnPlay.Template?.FindName("glyph", btnPlay) as Path;
        if (glyph != null)
        {
            glyph.Data = (Geometry)Application.Current.Resources[m.Playing ? "IcPause" : "IcPlay"];
            glyph.Margin = new Thickness(0);
        }

        btnPrev.IsEnabled = m.CanGoPrevious;
        btnNext.IsEnabled = m.CanGoNext;

        var readableAccent = EnsureReadableOnDark(_accent, 0.50);
        bool shuffleActive = m.Shuffle && m.CanShuffle;
        btnShuffle.IsEnabled = m.CanShuffle;
        shuffleDot.Visibility = shuffleActive ? Visibility.Visible : Visibility.Collapsed;
        shuffleIcon.Stroke = shuffleActive
            ? new SolidColorBrush(readableAccent)
            : new SolidColorBrush(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF));
        btnShuffle.Opacity = shuffleActive ? 1.0 : 0.85;

        bool repeatActive = (m.LoopStatus != 0) && m.CanLoop;
        btnRepeat.IsEnabled = m.CanLoop;
        repeatDot.Visibility = repeatActive ? Visibility.Visible : Visibility.Collapsed;
        repeatIcon.Data = (Geometry)Application.Current.Resources[
            m.LoopStatus == 1 ? "IcRepeatOne" : m.LoopStatus == 2 ? "IcRepeatAll" : "IcRepeatOff"];
        repeatIcon.Stroke = repeatActive
            ? new SolidColorBrush(readableAccent)
            : new SolidColorBrush(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF));
        btnRepeat.Opacity = repeatActive ? 1.0 : 0.85;
    }

    private void RefreshSeek()
    {
        var m = MediaService.Instance;
        double len = m.EffectiveLength;
        bool hasLength = m.Ready && len > 1;
        bool seekable = hasLength && m.CanSeek;
        Logger.LogVerbose($"popup seek refresh: hasLength={hasLength} canSeek={m.CanSeek} len={len:F1}");
        seekSlider.IsEnabled = seekable;
        seekSlider.Cursor = seekable ? Cursors.Hand : Cursors.Arrow;
        seekSlider.ToolTip = !m.Ready ? null
            : !m.CanSeek ? "Seeking is unavailable — this player does not allow seeking via Windows media controls"
            : !hasLength ? "Track duration unavailable from player"
            : null;
        RefreshLyricRowSeekability(m.Ready && m.CanSeek, m.Ready && !m.CanSeek);
        seekSlider.Maximum = hasLength ? Math.Max(1, len) : 1;
        double pos = m.GetDaemonPosition();
        if (_seekGuardUntilMs > 0 && Environment.TickCount64 < _seekGuardUntilMs)
            pos = hasLength ? Math.Clamp(_seekTargetSec, 0, len) : Math.Max(0, _seekTargetSec);
        if (!hasLength)
        {
            seekSlider.ValueChanged -= Seek_ValueChanged;
            seekSlider.Value = 0;
            seekSlider.ValueChanged += Seek_ValueChanged;
            timeNow.Text = m.Ready ? MediaService.FormatTime(pos) : "0:00";
            timeTotal.Text = m.Ready ? "--:--" : "-0:00";
        }
        else
        {
            if (!_seekDragging)
            {
                seekSlider.ValueChanged -= Seek_ValueChanged;
                seekSlider.Value = Math.Min(len, pos);
                seekSlider.ValueChanged += Seek_ValueChanged;
            }
            timeNow.Text = MediaService.FormatTime(pos);
            double remaining = Math.Max(0, len - pos);
            timeTotal.Text = $"-{MediaService.FormatTime(remaining)}";
        }
    }

    private void RefreshVolumeUi()
    {
        var m = MediaService.Instance;
        if (btnVolume != null)
        {
            btnVolume.IsEnabled = m.CanSetVolume;
            btnVolume.Opacity = m.CanSetVolume ? 1.0 : 0.35;
        }
        if (!m.CanSetVolume)
        {
            if (volumePopover.Visibility == Visibility.Visible)
                CloseAllPopovers();
            return;
        }

        double vol = m.Volume;
        int pct = (int)Math.Round(vol * 100);
        volPct.Text = $"{pct}%";
        if (btnVolume != null)
            btnVolume.ToolTip = $"Volume {pct}%";

        var glyphKey = SessionVolumeService.VolumeGlyph(m.CurrentProcessName, vol) switch
        {
            "muted" => "IcVolMute",
            "low" => "IcVolLow",
            "medium" => "IcVolMed",
            _ => "IcVolHigh",
        };
        var iconGeom = (Geometry)Application.Current.Resources[glyphKey];
        if (volIcon != null) volIcon.Data = iconGeom;
        if (popVolIcon != null) popVolIcon.Data = iconGeom;
        btnMute.ToolTip = glyphKey == "IcVolMute" ? Strings.Unmute : Strings.Mute;
        if (!_volumeDragging)
        {
            _suppressVolumeSync = true;
            volumeSlider.Value = vol;
            _suppressVolumeSync = false;
        }
    }

    // ── tick: position + slider ──────────────────────────────────────────────
    private void TickRefresh()
    {
        var m = MediaService.Instance;
        if (!IsVisible) { _tick.Stop(); return; }
        double pos = m.GetDaemonPosition();
        double len = m.EffectiveLength;
        if (_seekGuardUntilMs > 0)
        {
            long now = Environment.TickCount64;
            if (now >= _seekGuardUntilMs || Math.Abs(pos - _seekTargetSec) <= 1.5)
                _seekGuardUntilMs = 0;
            else
                pos = len > 1 ? Math.Clamp(_seekTargetSec, 0, len) : Math.Max(0, _seekTargetSec);
        }
        if (len > 1 && !_seekDragging)
        {
            seekSlider.ValueChanged -= Seek_ValueChanged;
            seekSlider.Value = Math.Min(len, pos);
            seekSlider.ValueChanged += Seek_ValueChanged;
        }
        timeNow.Text = MediaService.FormatTime(pos);
        double remaining = Math.Max(0, len - pos);
        timeTotal.Text = len > 1 ? $"-{MediaService.FormatTime(remaining)}" : (m.Ready ? "--:--" : "-0:00");
        SyncCurrentLyricLine(pos);
    }

    // ── lyrics view ──────────────────────────────────────────────────────────
    private void RebuildLyricsView()
    {
        var ls = LyricsService.Instance;
        bool synced = ls.State == "synced" && ls.SyncedLyrics is { Count: > 0 };
        bool plain = ls.State == "unsynced" && !string.IsNullOrEmpty(ls.PlainLyrics);

        lyricsScroll.Visibility = synced ? Visibility.Visible : Visibility.Collapsed;
        plainScroll.Visibility = plain ? Visibility.Visible : Visibility.Collapsed;
        statusText.Visibility = (!synced && !plain && !editor.IsVisible) ? Visibility.Visible : Visibility.Collapsed;
        statusText.Text = synced || plain ? "" : StatusTextFor(ls.State, ls.RetryAfterSec);
        Logger.LogVerbose($"popup lyrics view: state={ls.State} syncedCount={ls.SyncedLyrics?.Count ?? 0} rows={_lyricBlocks.Count}");

        plainText.Text = ls.PlainLyrics ?? "";
        plainText.FlowDirection = ChipView.IsRtlText(plainText.Text) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        plainText.FontSize = Math.Max(12, App.Config.popupLyricsFontSize + 1);
        plainText.FontFamily = string.IsNullOrEmpty(App.Config.lyricsFontFamily)
            ? new FontFamily("Segoe UI") : new FontFamily(App.Config.lyricsFontFamily);
        ResetManualScroll();

        lyricsList.Children.Clear();
        _lyricBlocks.Clear();
        _lyricSubBlocks.Clear();
        _lyricRows.Clear();
        _currentIndexInSong = -1;
        _lastPositionSec = -1;
        lyricsScroll.BeginAnimation(SmoothScroll.OffsetProperty, null);
        SmoothScroll.SetOffset(lyricsScroll, 0);
        lyricsScroll.ScrollToVerticalOffset(0);

        if (!synced)
        {
            if (lyricsSizeBadge != null) lyricsSizeBadge.Text = $"{App.Config.popupLyricsFontSize}pt";
            ApplyTranslationToPopup();
            return;
        }

        var fam = string.IsNullOrEmpty(App.Config.lyricsFontFamily)
            ? new FontFamily("Segoe UI") : new FontFamily(App.Config.lyricsFontFamily);

        for (int i = 0; i < ls.SyncedLyrics.Count; i++)
        {
            var line = ls.SyncedLyrics[i];
            int idx = i;
            var tb = new TextBlock
            {
                Text = line.Text ?? "",
                FlowDirection = ChipView.IsRtlText(line.Text) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
                FontFamily = fam,
                FontSize = 15,
                FontWeight = FontWeights.Normal,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(26, 2, 26, 0),
                Tag = idx,
            };
            var subTb = new TextBlock
            {
                Text = "",
                FontFamily = fam,
                FontSize = 14,
                FontWeight = FontWeights.Normal,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 6, 0, 0),
                Padding = new Thickness(26, 0, 26, 2),
                Visibility = Visibility.Collapsed,
            };
            var textStack = new StackPanel { Orientation = Orientation.Vertical };
            textStack.Children.Add(tb);
            textStack.Children.Add(subTb);

            var tsBadge = new TextBlock
            {
                Text = MediaService.FormatTime(line.Time),
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA6, 0xAE)),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                Opacity = 0,
                IsHitTestVisible = false,
            };
            tsBadge.SetValue(System.Windows.Documents.Typography.NumeralAlignmentProperty, FontNumeralAlignment.Tabular);
            var rowGrid = new Grid();
            rowGrid.Children.Add(textStack);
            rowGrid.Children.Add(tsBadge);

            bool initCanSeek = MediaService.Instance.Ready && MediaService.Instance.CanSeek;
            var row = new Border
            {
                Child = rowGrid,
                CornerRadius = new CornerRadius(8),
                Background = Brushes.Transparent,
                Margin = new Thickness(0, 6, 0, 6),
                Padding = new Thickness(0, 2, 0, 2),
                Cursor = initCanSeek ? Cursors.Hand : Cursors.Arrow,
                ToolTip = MediaService.Instance.Ready && !MediaService.Instance.CanSeek
                    ? "Seeking is unavailable — this player does not allow seeking via Windows media controls"
                    : null,
                Tag = line.Time,
            };
            row.MouseLeftButtonDown += LyricRow_Click;
            row.MouseEnter += (_, _) =>
            {
                if (!MediaService.Instance.Ready || !MediaService.Instance.CanSeek) return;
                row.Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
                tsBadge.Opacity = 0.85;
                if (!IsCurrent(idx)) tb.Opacity = 0.90;
            };
            row.MouseLeave += (_, _) =>
            {
                row.Background = Brushes.Transparent;
                tsBadge.Opacity = 0;
                if (!IsCurrent(idx)) RepaintSingleLyric(idx);
            };
            lyricsList.Children.Add(row);
            _lyricBlocks.Add(tb);
            _lyricSubBlocks.Add(subTb);
            _lyricRows.Add(row);
        }
        ApplyTranslationToPopup();
        RepaintLyricColors();
        SyncCurrentLyricLine(MediaService.Instance.GetDaemonPosition(), animateScroll: false);
    }

    private bool IsCurrent(int i) => i == _currentIndexInSong;

    private static Color EnsureReadableOnDark(Color c, double minLuminance = 0.42)
    {
        double minContrast = minLuminance >= 0.55 ? 6.2 : minLuminance >= 0.50 ? 5.6 : 4.8;
        return ArtworkPalette.EnsureReadableOn(c, Color.FromRgb(0x14, 0x1B, 0x1E), minContrast);
    }

    private (Brush Base, Brush SubAccent, Brush Active) ResolveLyricBrushes()
    {
        var baseBrush = App.Config.useCustomLyricsColor
            ? ParseBrush(App.Config.lyricsTextColor)
            : Brushes.White;
        var subAccentBrush = App.Config.useCustomLyricsColor
            ? ParseBrush(App.Config.lyricsTextColor)
            : new SolidColorBrush(EnsureReadableOnDark(_accent, 0.58));
        var activeBrush = App.Config.useCustomLyricsColor
            ? ParseBrush(App.Config.lyricsTextColor)
            : Brushes.White;
        return (baseBrush, subAccentBrush, activeBrush);
    }

    private void RepaintLyricColors()
    {
        var (baseBrush, subAccentBrush, activeBrush) = ResolveLyricBrushes();

        RefreshFontBadges();

        if (plainText != null)
        {
            bool translatedOnly = App.Config.aiTranslateEnabled
                && string.Equals(App.Config.aiTranslateDisplayMode, "translated", StringComparison.OrdinalIgnoreCase)
                && TranslationService.Instance.MatchesCurrentLyrics();
            int transDelta = Math.Clamp(App.Config.popupTranslationFontSize, 8, 48) - 14;
            plainText.FontSize = Math.Max(12, App.Config.popupLyricsFontSize + 1 + (translatedOnly ? transDelta : 0));
        }

        for (int i = 0; i < _lyricBlocks.Count; i++)
            ApplyLyricStyle(i, baseBrush, subAccentBrush, activeBrush);
    }

    private void RepaintSingleLyric(int i)
    {
        if (i < 0 || i >= _lyricBlocks.Count) return;
        var (baseBrush, subAccentBrush, activeBrush) = ResolveLyricBrushes();
        ApplyLyricStyle(i, baseBrush, subAccentBrush, activeBrush);
    }

    private void ApplyLyricStyle(int i, Brush baseBrush, Brush subAccentBrush, Brush activeBrush)
    {
        var tb = _lyricBlocks[i];
        bool cur = IsCurrent(i);
        bool near = i == _currentIndexInSong - 1 || i == _currentIndexInSong + 1;

        int lyricDelta = App.Config.popupLyricsFontSize - 14;
        int transSize = Math.Clamp(App.Config.popupTranslationFontSize, 8, 48);
        int transDelta = transSize - 14;
        bool translatedHero = App.Config.aiTranslateEnabled
            && string.Equals(App.Config.aiTranslateDisplayMode, "translated", StringComparison.OrdinalIgnoreCase)
            && TranslationService.Instance.MatchesCurrentLyrics()
            && !string.IsNullOrWhiteSpace(TranslationService.Instance.GetTranslatedLine(i));

        int primaryDelta = lyricDelta + (translatedHero ? transDelta : 0);
        int activeSize = Math.Max(14, 24 + primaryDelta);
        int contextSize = Math.Max(10, 15 + (int)Math.Round(primaryDelta * 0.65));

        if (cur)
        {
            tb.FontWeight = FontWeights.Bold;
            tb.FontSize = activeSize;
            tb.LineHeight = activeSize * 1.25;
            tb.Foreground = activeBrush;
            tb.Opacity = 1.0;
        }
        else
        {
            tb.FontWeight = FontWeights.Normal;
            tb.FontSize = contextSize;
            tb.LineHeight = contextSize * 1.25;
            tb.Foreground = baseBrush;
            tb.Opacity = near ? 0.50 : 0.40;
        }

        if (i < _lyricSubBlocks.Count)
        {
            var subTb = _lyricSubBlocks[i];
            int subSize = cur
                ? transSize
                : Math.Max(8, (int)Math.Round(transSize * 0.85));
            subTb.FontSize = subSize;
            subTb.LineHeight = subSize * 1.25;
            subTb.Foreground = cur ? subAccentBrush : baseBrush;
            subTb.Opacity = cur ? 1.0 : (near ? 0.45 : 0.35);
        }
    }

    private void SyncCurrentLyricLine(double positionSec, bool animateScroll = true)
    {
        var ls = LyricsService.Instance;
        if (ls.State != "synced" || _lyricBlocks.Count == 0 || !MediaService.Instance.Ready) return;

        bool jumped = _lastPositionSec >= 0 && Math.Abs(positionSec - _lastPositionSec) > 1.5;
        _lastPositionSec = positionSec;

        int idx = -1;
        var lyrics = ls.SyncedLyrics;
        for (int i = 0; i < lyrics.Count; i++)
        {
            if (lyrics[i].Time <= positionSec) idx = i;
            else break;
        }

        bool changed = idx != _currentIndexInSong;
        _currentIndexInSong = idx;
        if (changed)
        {
            RepaintLyricColors();
            UpdateCompactLyricPreview();
            if (!_userScrolledAway && !_lyricsCollapsed)
                ScrollCurrentLine(animateScroll);
        }
        else if (idx >= 0 && jumped && !_userScrolledAway && !_lyricsCollapsed)
        {
            ScrollCurrentLine(animateScroll);
        }
    }

    private void ResetManualScroll()
    {
        _userScrolledAway = false;
        if (btnFollowLyric != null) btnFollowLyric.Visibility = Visibility.Collapsed;
    }

    private void FollowLyric_Click(object sender, RoutedEventArgs e)
    {
        ResetManualScroll();
        ScrollCurrentLine(animate: true);
    }

    private void ScrollCurrentLine(bool animate)
    {
        if (_currentIndexInSong < 0 || _currentIndexInSong >= _lyricRows.Count) return;
        if (!IsVisible || _lyricsCollapsed || editor.IsVisible || !lyricsScroll.IsVisible) return;

        var row = _lyricRows[_currentIndexInSong];
        if (lyricsScroll.ViewportHeight <= 0 || row.ActualHeight <= 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ScrollCurrentLine(animate: false));
            return;
        }

        lyricsScroll.UpdateLayout();
        double target = CalculateCenterScrollOffset(
            row.TranslatePoint(new Point(0, 0), lyricsList).Y + lyricsList.Margin.Top,
            row.ActualHeight,
            lyricsScroll.ViewportHeight,
            lyricsScroll.ScrollableHeight);

        if (!animate)
        {
            lyricsScroll.BeginAnimation(SmoothScroll.OffsetProperty, null);
            SmoothScroll.SetOffset(lyricsScroll, target);
            lyricsScroll.ScrollToVerticalOffset(target);
            return;
        }

        double from = lyricsScroll.VerticalOffset;
        var anim = new DoubleAnimation(from, target,
            TimeSpan.FromMilliseconds(Math.Max(150, App.Config.lyricsAnimationDuration * 1.3)))
        { EasingFunction = new CubicEase() };
        lyricsScroll.BeginAnimation(SmoothScroll.OffsetProperty, anim);
    }

    public static double CalculateCenterScrollOffset(double rowTopInScrollContent, double rowHeight, double viewportHeight, double scrollableHeight)
    {
        double target = rowTopInScrollContent - viewportHeight / 2.0 + rowHeight / 2.0;
        return Math.Clamp(target, 0, Math.Max(0, scrollableHeight));
    }

    private void RefreshLyricRowSeekability(bool canSeek, bool showUnavailableTip)
    {
        if (lyricsList == null) return;
        var cursor = canSeek ? Cursors.Hand : Cursors.Arrow;
        string tip = showUnavailableTip
            ? "Seeking is unavailable — this player does not allow seeking via Windows media controls"
            : null;
        foreach (var child in lyricsList.Children)
        {
            if (child is Border row)
            {
                row.Cursor = cursor;
                row.ToolTip = tip;
                if (!canSeek && row.Background != Brushes.Transparent)
                    row.Background = Brushes.Transparent;
            }
        }
    }

    private void LyricRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (!MediaService.Instance.Ready || !MediaService.Instance.CanSeek)
            return;
        if (sender is Border row && row.Tag is double t && t >= 0)
        {
            ResetManualScroll();
            PerformSeek(t);
        }
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        e.Handled = true;
        int delta = e.Delta > 0 ? 1 : -1;
        App.Config.popupLyricsFontSize = Math.Clamp(App.Config.popupLyricsFontSize + delta, 8, 72);
        _wheelSaveDebounce.Stop();
        _wheelSaveDebounce.Start();
        RepaintLyricColors();
        lyricsScroll.UpdateLayout();
        if (!_userScrolledAway && !_lyricsCollapsed) ScrollCurrentLine(animate: false);
    }

    private void LyricsFontDecrease_Click(object sender, RoutedEventArgs e) => LyricsFontDecrease();
    private void LyricsFontIncrease_Click(object sender, RoutedEventArgs e) => LyricsFontIncrease();
    private void LyricsFontReset_Click(object sender, RoutedEventArgs e) => LyricsFontReset();

    private void LyricsFontDecrease() => ApplyPopupLyricsFontSize(App.Config.popupLyricsFontSize - 1);
    private void LyricsFontIncrease() => ApplyPopupLyricsFontSize(App.Config.popupLyricsFontSize + 1);
    private void LyricsFontReset() => ApplyPopupLyricsFontSize(14);

    private void ApplyPopupLyricsFontSize(int size)
    {
        _wheelSaveDebounce.Stop();
        App.Config.popupLyricsFontSize = Math.Clamp(size, 8, 72);
        RepaintLyricColors();
        lyricsScroll.UpdateLayout();
        if (!_userScrolledAway && !_lyricsCollapsed) ScrollCurrentLine(animate: false);
        App.Config.Save();
        NotifyConfigWithoutSelfRebuild();
    }

    private void TransFontDecrease_Click(object sender, RoutedEventArgs e) =>
        ApplyPopupTranslationFontSize(App.Config.popupTranslationFontSize - 1);

    private void TransFontIncrease_Click(object sender, RoutedEventArgs e) =>
        ApplyPopupTranslationFontSize(App.Config.popupTranslationFontSize + 1);

    private void TransFontReset_Click(object sender, RoutedEventArgs e) =>
        ApplyPopupTranslationFontSize(14);

    private void ApplyPopupTranslationFontSize(int size)
    {
        _wheelSaveDebounce.Stop();
        App.Config.popupTranslationFontSize = Math.Clamp(size, 8, 48);
        RepaintLyricColors();
        lyricsScroll.UpdateLayout();
        if (!_userScrolledAway && !_lyricsCollapsed) ScrollCurrentLine(animate: false);
        App.Config.Save();
        NotifyConfigWithoutSelfRebuild();
    }

    private string StatusTextFor(string state, int retryAfter) => state switch
    {
        "loading" => Strings.LoadingLyrics,
        "instrumental" => Strings.Instrumental,
        "rateLimited" => Strings.RateLimited,
        "ad" => Strings.Advertisement,
        "none" => Strings.NoLyrics,
        "idle" => MediaService.Instance.Ready ? Strings.NoLyrics : Strings.NoPlayer,
        _ => MediaService.Instance.Ready ? Strings.NoSyncedLyrics : Strings.NoPlayer,
    };

    // ── control handlers ─────────────────────────────────────────────────────
    private void BigArt_Click(object sender, MouseButtonEventArgs e) => MediaService.Instance.Raise();

    private void Seek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double pos = e.NewValue;
        var m = MediaService.Instance;
        double len = m.EffectiveLength;
        timeNow.Text = MediaService.FormatTime(pos);
        double remaining = Math.Max(0, len - pos);
        timeTotal.Text = len > 1 ? $"-{MediaService.FormatTime(remaining)}" : (m.Ready ? "--:--" : "-0:00");
    }

    private void SeekSlider_KeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
        {
            var m = MediaService.Instance;
            if (m.Ready && m.CanSeek && m.EffectiveLength > 1)
                PerformSeek(seekSlider.Value);
        }
    }

    private void PerformSeek(double targetSec)
    {
        var m = MediaService.Instance;
        if (!m.Ready || !m.CanSeek) return;
        double len = m.EffectiveLength;
        double clamped = len > 1 ? Math.Clamp(targetSec, 0, len) : Math.Max(0, targetSec);
        _seekTargetSec = clamped;
        _seekGuardUntilMs = Environment.TickCount64 + 900;
        if (len > 1)
        {
            seekSlider.ValueChanged -= Seek_ValueChanged;
            seekSlider.Value = clamped;
            seekSlider.ValueChanged += Seek_ValueChanged;
            timeNow.Text = MediaService.FormatTime(clamped);
            timeTotal.Text = $"-{MediaService.FormatTime(Math.Max(0, len - clamped))}";
        }
        SyncCurrentLyricLine(clamped);
        m.SeekTo(clamped);
    }

    private void Shuffle_Click(object sender, RoutedEventArgs e) => MediaService.Instance.ToggleShuffle();
    private void Prev_Click(object sender, RoutedEventArgs e) => MediaService.Instance.Previous();
    private void Next_Click(object sender, RoutedEventArgs e) => MediaService.Instance.Next();
    private void Repeat_Click(object sender, RoutedEventArgs e) => MediaService.Instance.CycleLoop();

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        var m = MediaService.Instance;
        if (!m.CanTogglePlayback) return;
        m.TogglePlayback();
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        MediaService.Instance.ToggleMute();
        RefreshVolumeUi();
    }

    private void Volume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressVolumeSync) return;
        if (!_volumeDragging)
            ApplyVolume(e.NewValue);
        volPct.Text = $"{Math.Round(e.NewValue * 100)}%";
    }

    private void ApplyVolume(double v)
    {
        MediaService.Instance.SetVolume(v);
        volPct.Text = $"{Math.Round(v * 100)}%";
        RefreshVolumeUi();
    }

    // ── editor ───────────────────────────────────────────────────────────────
    private string _editorTrackKey;

    private void EditorBody_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.A)
        {
            editorBody.SelectAll();
            e.Handled = true;
        }
    }

    private void EditorOpen_Click(object sender, RoutedEventArgs e)
    {
        if (!MediaService.Instance.Ready) return;
        CloseAllPopovers();
        _editorTrackKey = LyricsService.Instance.CurrentUserKey;
        editorBody.Text = LyricsService.Instance.RawTextForCurrent();
        editorStatus.Text = "";
        editorStatus.Visibility = Visibility.Collapsed;
        bool hasOverride = LyricsService.Instance.HasUserLyrics;
        if (btnRemoveMine != null)
            btnRemoveMine.Visibility = hasOverride ? Visibility.Visible : Visibility.Collapsed;
        if (editorSourceBadge != null)
            editorSourceBadge.Visibility = hasOverride ? Visibility.Visible : Visibility.Collapsed;
        if (lyricsToolbar != null)
            lyricsToolbar.Visibility = Visibility.Collapsed;
        if (translationErrorBanner != null)
            translationErrorBanner.Visibility = Visibility.Collapsed;
        if (lyricsViewport != null)
            lyricsViewport.Visibility = Visibility.Collapsed;
        if (btnFollowLyric != null)
            btnFollowLyric.Visibility = Visibility.Collapsed;
        editor.Visibility = Visibility.Visible;
        editorBody.Focus();
        Keyboard.Focus(editorBody);
    }

    private void EditorSave_Click(object sender, RoutedEventArgs e)
    {
        bool ok = LyricsService.Instance.SaveUserLyrics(editorBody.Text, _editorTrackKey);
        if (ok) EditorClose();
        else
        {
            editorStatus.Text = Strings.NothingToSave;
            editorStatus.Visibility = Visibility.Visible;
        }
    }

    private void EditorRemove_Click(object sender, RoutedEventArgs e)
    {
        LyricsService.Instance.RemoveUserLyrics(_editorTrackKey);
        EditorClose();
    }

    private void EditorCancel_Click(object sender, RoutedEventArgs e) => EditorClose();

    private void EditorClose()
    {
        _editorTrackKey = null;
        editor.Visibility = Visibility.Collapsed;
        editorStatus.Visibility = Visibility.Collapsed;
        if (lyricsToolbar != null)
            lyricsToolbar.Visibility = Visibility.Visible;
        if (lyricsViewport != null)
            lyricsViewport.Visibility = Visibility.Visible;
        ApplyTranslationToPopup();
        RebuildLyricsView();
    }

    private void UpdateEditButton()
    {
        var m = MediaService.Instance;
        btnEdit.Visibility = m.Ready ? Visibility.Visible : Visibility.Collapsed;
        btnEdit.ToolTip = LyricsService.Instance.HasUserLyrics ? Strings.EditYourLyrics : Strings.AddLyrics;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_seekDragging)
        {
            _seekDragging = false;
            PerformSeek(seekSlider.Value);
        }
        if (_volumeDragging)
        {
            _volumeDragging = false;
            RefreshVolumeUi();
        }
        base.OnMouseLeftButtonUp(e);
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject src &&
            IsDescendantOf(seekSlider, src) && seekSlider.IsEnabled && e.ChangedButton == MouseButton.Left)
            _seekDragging = true;
        if (e.OriginalSource is DependencyObject src2 &&
            IsDescendantOf(volumeSlider, src2) && volumeSlider.IsEnabled && e.ChangedButton == MouseButton.Left)
            _volumeDragging = true;
        base.OnPreviewMouseDown(e);
    }

    protected override void OnPreviewMouseUp(MouseButtonEventArgs e)
    {
        if (_seekDragging && e.ChangedButton == MouseButton.Left)
        {
            _seekDragging = false;
            PerformSeek(seekSlider.Value);
        }
        if (_volumeDragging && e.ChangedButton == MouseButton.Left)
        {
            _volumeDragging = false;
            ApplyVolume(volumeSlider.Value);
        }
        base.OnPreviewMouseUp(e);
    }

    private static bool IsDescendantOf(DependencyObject ancestor, DependencyObject node)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private static SolidColorBrush ParseBrush(string hex)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
        catch { return new SolidColorBrush(Colors.White); }
    }
}
