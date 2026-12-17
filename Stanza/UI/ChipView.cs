// language: C#, file: UI/ChipView.cs, runtime: .NET 9 (WPF), target: Windows 10/11 x64
// The chip's visual composition, extracted from ChipWindow so the settings window can
// host a live preview with the exact same rendering.
// Redesigned according to the Music Widget Redesign mockup specs:
// 1. Dimensions: 344px width, 48px height, 12px corner radius, #140b0d background, 1px border #ffffff14.
// 2. Layout & Typography: 40x40 album art (8px radius, 1px border), Line 1 (13.5px bold white),
//    Line 2 (12px #cdb8bb / #a8939a), sleek 2.5px bottom progress bar (#d1363d / AccentBrush).
// 3. Side-by-Side View: Shows Album Art + Track Info (Title on Line 1, Artist on Line 2) +
//    Dedicated Lyrics Area side-by-side. Title and Artist are preserved when lyrics are active.
// 4. Lyrics Ticker & Dimmed Lines: Continuous 200ms synchronization with MediaService.GetDaemonPosition(),
//    rendering previous lyric line (dimmed, opacity 0.45), current line (bold, highlighted),
//    and next lyric line (dimmed, opacity 0.45).
// 5. Hover Transport Controls: slide in from right with linear-gradient(90deg, transparent, #2a1b1e 38%).
// 6. Taskbar Constraints: SetTaskbarConstraints ensures transport buttons and overlays never clip
//    or overflow in taskbar mode.
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Stanza.Models;
using Stanza.Services;

namespace Stanza.UI;

public class ChipView : Grid
{
    public bool DemoMode { get; set; }

    public event Action ArtClicked;
    public event Action PopupRequested;

    // Visual elements
    private readonly Grid _mainGrid = new();
    private readonly AlbumArtBox _art = new();
    private readonly Grid _textHudGrid = new();

    // Side-by-side content container
    private readonly Grid _contentGrid = new();
    private readonly ColumnDefinition _colTrackInfo = new() { Width = new GridLength(1.0, GridUnitType.Star) };
    private readonly ColumnDefinition _colDivider = new() { Width = GridLength.Auto };
    private readonly ColumnDefinition _colLyrics = new() { Width = new GridLength(1.15, GridUnitType.Star) };

    // Track info column (Col 0)
    private readonly StackPanel _trackInfoCol = new();
    private readonly LineRow _titleRow = new();
    private readonly LineRow _artistRow = new();

    // Subtle divider between track info and lyrics (Col 1)
    private readonly Border _divider = new();

    // Dedicated lyrics column with ticker and context lines (Col 2)
    private readonly StackPanel _lyricsCol = new();
    private readonly TextBlock _lyricPrevBlock = new();
    private readonly LineRow _lyricCurrentRow = new();
    private readonly LineRow _lyricTranslatedRow = new();
    private readonly TextBlock _lyricNextBlock = new();
    private const int MaxExtraContextLines = 6;
    private readonly List<TextBlock> _extraPrevBlocks = new();
    private readonly List<TextBlock> _extraNextBlocks = new();

    // Hover transport controls overlay
    private readonly Border _transportOverlay = new();
    private readonly TranslateTransform _transportTranslate = new(120, 0);
    private readonly Button _btnPrev;
    private readonly Button _btnPlayPause;
    private readonly Button _btnNext;
    private readonly Path _btnPlayPausePath = new();
    private Path _btnPrevPath;
    private Path _btnNextPath;

    // Volume HUD overlay
    private readonly Grid _volumeHud = new();
    private readonly Path _volumeSpeakerPath = new();
    private readonly Border _volumeBarTrack = new();
    private readonly Border _volumeBarFill = new();
    private readonly TextBlock _volumeText = new();
    private DispatcherTimer _volumeTimer;
    private bool _volumeHudShowing;
    private int _lastVolumePct = 62;
    private int _demoVolume = 62;

    // Sleek bottom progress bar
    private readonly Border _chipBar = new();
    private readonly Border _chipBarFill = new();

    // Lyrics ticker continuous synchronization timer (200ms)
    private readonly DispatcherTimer _lyricsSyncTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    // State & styling
    private Color _accent = (Color)ColorConverter.ConvertFromString("#4C8DFF");
    private IReadOnlyList<LyricLine> _lyrics;
    private int _renderedIndex = -1;
    private int _lastAnimatedIndex = -1;
    private double _lastLineDuration = -1;
    private bool _isHovered;

    private bool _isTaskbarMode;
    private double _targetHeight = 48;

    private FontFamily _lineFontFamily = new("Segoe UI");
    private FontFamily _artistFontFamily = new("Segoe UI");
    private FontFamily _lyricsFontFamily = new("Segoe UI");
    private Brush _titleBrush = Brushes.White;
    private Brush _artistBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#B8BCC8"));
    private Brush _lyricsDimBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8E95AA"));

    public ChipWindow OwnerWindow { get; set; }

    public static bool IsRtlText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        int rtl = 0, ltr = 0;
        foreach (char c in text)
        {
            int u = c;
            if (u >= 0x0590 && u <= 0x08FF) rtl++;
            else if ((u >= 0x41 && u <= 0x5A) || (u >= 0x61 && u <= 0x7A) || (u >= 0xC0 && u <= 0x24F)) ltr++;
        }
        return rtl > ltr;
    }

    public readonly record struct ScrollPlan(
        double HeadX,
        double TailX,
        double ExitX,
        double EnterStartX,
        double ReadMs,
        double ScrollOutMs,
        double TailHoldMs,
        double ExitMs,
        double EnterMs);

    public static ScrollPlan BuildScrollPlan(bool isRtl, double containerW, double natW, double lineDuration = -1)
    {
        double overflow = Math.Max(0, natW - containerW);
        double speed = 28.0;       // px/s base speed
        double readMs = 2400;      // rest at the head
        double tailHoldMs = 800;   // rest at the tail

        if (lineDuration > 0.5)
        {
            double targetPassMs = lineDuration * 1000.0;
            readMs = Math.Clamp(targetPassMs * 0.25, 450, 2000);
            tailHoldMs = Math.Clamp(targetPassMs * 0.12, 250, 800);
            double scrollTimeMs = targetPassMs - readMs - tailHoldMs;
            if (scrollTimeMs > 300)
            {
                double reqSpeed = overflow / (scrollTimeMs / 1000.0);
                speed = Math.Max(speed, reqSpeed);
            }
        }

        double scrollOutMs = overflow / speed * 1000.0;
        double exitMs = Math.Max(200, containerW / speed * 1000.0);
        double enterMs = Math.Max(200, containerW / speed * 1000.0);

        return isRtl
            ? new ScrollPlan(-overflow, 0, containerW, -natW, readMs, scrollOutMs, tailHoldMs, exitMs, enterMs)
            : new ScrollPlan(0, -overflow, -natW, containerW, readMs, scrollOutMs, tailHoldMs, exitMs, enterMs);
    }

    /// Forward-only marquee panel (TrafficMonitor style) with dynamic tempo scroll.
    private sealed class LineRow : Panel
    {
        public readonly TextBlock Text = new();
        public double TargetWidth;
        public double SlotHeight;
        public double Time = -1;
        public string LineText = "";
        private readonly TranslateTransform _driftX = new();
        private readonly TranslateTransform _introY = new();
        private readonly TransformGroup _tg = new();
        private AnimationClock _scrollClock;
        private string _scrollText;
        private double _scrollContainerW = -1;
        private double _scrollNatW = -1;
        private double _scrollLineDuration = double.NaN;
        private double _scrollFontSize = -1;
        private FontWeight _scrollFontWeight;
        private string _scrollFontFamily;

        public LineRow()
        {
            ClipToBounds = true;
            _tg.Children.Add(_driftX);
            _tg.Children.Add(_introY);
            Text.RenderTransform = _tg;
            Text.HorizontalAlignment = HorizontalAlignment.Left;
            Text.VerticalAlignment = VerticalAlignment.Center;
            Text.TextWrapping = TextWrapping.NoWrap;
            Text.TextTrimming = TextTrimming.None;
            Children.Add(Text);
        }

        public TranslateTransform IntroTransform => _introY;

        public bool IsScrollingFor(string text, double containerW, double natW, double lineDuration,
            double fontSize, FontWeight fontWeight, string fontFamily)
        {
            if (_scrollClock == null) return false;
            bool sameDur = (double.IsNaN(_scrollLineDuration) && double.IsNaN(lineDuration))
                || Math.Abs(_scrollLineDuration - lineDuration) <= 0.001;
            return string.Equals(_scrollText, text, StringComparison.Ordinal)
                && Math.Abs(_scrollContainerW - containerW) <= 0.5
                && Math.Abs(_scrollNatW - natW) <= 0.5
                && sameDur
                && Math.Abs(_scrollFontSize - fontSize) <= 0.01
                && _scrollFontWeight == fontWeight
                && string.Equals(_scrollFontFamily, fontFamily, StringComparison.Ordinal);
        }

        public void PauseScroll(bool pause)
        {
            if (_scrollClock?.Controller != null)
            {
                if (pause) _scrollClock.Controller.Pause();
                else _scrollClock.Controller.Resume();
            }
        }

        public void StartForwardScroll(double containerW, double naturalW = 0, double lineDuration = -1, string fontFamily = null)
        {
            StopHorizontalDrift();
            bool isRtl = IsRtlText(LineText);
            Text.FlowDirection = isRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            Text.HorizontalAlignment = isRtl ? HorizontalAlignment.Right : HorizontalAlignment.Left;

            double natW = naturalW > 0 ? naturalW : Text.DesiredSize.Width;
            if (natW <= containerW + 2)
            {
                OpacityMask = null;
                return;
            }

            var plan = BuildScrollPlan(isRtl, containerW, natW, lineDuration);
            _driftX.X = plan.HeadX;

            double t1 = plan.ReadMs;
            double t2 = t1 + plan.ScrollOutMs;
            double t3 = t2 + plan.TailHoldMs;
            double t4 = t3 + plan.ExitMs;
            double t5 = t4 + 1;
            double t6 = t5 + plan.EnterMs;

            var kf = new DoubleAnimationUsingKeyFrames();
            kf.KeyFrames.Add(new LinearDoubleKeyFrame(plan.HeadX,
                KeyTime.FromTimeSpan(TimeSpan.Zero)));
            kf.KeyFrames.Add(new LinearDoubleKeyFrame(plan.HeadX,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t1))));
            kf.KeyFrames.Add(new LinearDoubleKeyFrame(plan.TailX,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t2))));
            kf.KeyFrames.Add(new LinearDoubleKeyFrame(plan.TailX,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t3))));
            kf.KeyFrames.Add(new LinearDoubleKeyFrame(plan.ExitX,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t4))));
            kf.KeyFrames.Add(new DiscreteDoubleKeyFrame(plan.EnterStartX,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t5))));
            kf.KeyFrames.Add(new LinearDoubleKeyFrame(plan.HeadX,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t6))));
            kf.Duration = new Duration(TimeSpan.FromMilliseconds(t6));
            kf.RepeatBehavior = RepeatBehavior.Forever;

            _scrollText = LineText;
            _scrollContainerW = containerW;
            _scrollNatW = natW;
            _scrollLineDuration = lineDuration;
            _scrollFontSize = Text.FontSize;
            _scrollFontWeight = Text.FontWeight;
            _scrollFontFamily = fontFamily ?? Text.FontFamily?.Source ?? "";

            _scrollClock = kf.CreateClock();
            _driftX.ApplyAnimationClock(TranslateTransform.XProperty, _scrollClock);
            AttachFrameEdgeMask(containerW, natW);
        }

        public void StopHorizontalDrift()
        {
            _scrollClock?.Controller?.Stop();
            _scrollClock = null;
            _scrollText = null;
            _driftX.ApplyAnimationClock(TranslateTransform.XProperty, null);
            _driftX.X = 0;
            if (OpacityMask != null) OpacityMask = null;
        }

        private void AttachFrameEdgeMask(double containerW, double natW)
        {
            const double fadePx = 20.0;
            double fadeFrac = containerW > 1 ? Math.Clamp(fadePx / containerW, 0.06, 0.18) : 0.10;
            var opaque = Color.FromArgb(0xFF, 0, 0, 0);

            var leftStop = new GradientStop(opaque, 0.0);
            var rightStop = new GradientStop(opaque, 1.0);

            var mask = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = new Point(0, 0),
                EndPoint = new Point(Math.Max(1.0, containerW), 0),
            };
            mask.GradientStops.Add(leftStop);
            mask.GradientStops.Add(new GradientStop(opaque, fadeFrac));
            mask.GradientStops.Add(new GradientStop(opaque, 1.0 - fadeFrac));
            mask.GradientStops.Add(rightStop);
            OpacityMask = mask;

            void SyncMaskEdges()
            {
                double x = _driftX.X;
                double leftOverflow = Math.Max(0.0, -x);
                double rightOverflow = Math.Max(0.0, (x + natW) - containerW);

                byte leftA = (byte)Math.Clamp(Math.Round(255.0 - leftOverflow * 20.0), 0, 255);
                byte rightA = (byte)Math.Clamp(Math.Round(255.0 - rightOverflow * 20.0), 0, 255);

                leftStop.Color = Color.FromArgb(leftA, 0, 0, 0);
                rightStop.Color = Color.FromArgb(rightA, 0, 0, 0);
            }

            SyncMaskEdges();
            if (_scrollClock != null)
                _scrollClock.CurrentTimeInvalidated += (_, _) => SyncMaskEdges();
        }

        protected override Size MeasureOverride(Size available)
        {
            Text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double w = !double.IsPositiveInfinity(available.Width)
                ? available.Width
                : (TargetWidth > 0 ? TargetWidth : Text.DesiredSize.Width);
            double h = SlotHeight > 0 ? SlotHeight : Text.DesiredSize.Height;
            return new Size(w, h);
        }

        protected override Size ArrangeOverride(Size final)
        {
            double natW = Math.Max(Text.DesiredSize.Width, final.Width);
            double th = Math.Min(Text.DesiredSize.Height, final.Height);
            ClipToBounds = true;
            Text.Arrange(new Rect(0, (final.Height - th) / 2.0, natW, th));
            return final;
        }
    }

    public ChipView()
    {
        Width = 344;
        Height = 48;
        Background = Brushes.Transparent;
        ClipToBounds = true;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        // ── 1. Main Grid: Album Art (Col 0) + Text/HUD (Col 1) ────────────────
        _mainGrid.Margin = new Thickness(4, 3, 4, 4);
        _mainGrid.VerticalAlignment = VerticalAlignment.Center;
        _mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Album Art: 40x40, CornerRadius=8px, 1px border #ffffff14, #3a1217 background
        _art.Width = 40;
        _art.Height = 40;
        _art.CornerRadius = new CornerRadius(8);
        _art.BorderBrush = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
        _art.BorderThickness = new Thickness(1);
        _art.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1F212B"));
        _art.Margin = new Thickness(0, 0, 10, 0);
        _art.Cursor = Cursors.Hand;
        _art.VerticalAlignment = VerticalAlignment.Center;
        _art.MouseLeftButtonDown += (_, e) => { e.Handled = true; ArtClicked?.Invoke(); };
        Grid.SetColumn(_art, 0);
        _mainGrid.Children.Add(_art);

        // Text & HUD Container
        _textHudGrid.VerticalAlignment = VerticalAlignment.Center;
        _textHudGrid.ClipToBounds = true;
        _textHudGrid.MouseLeftButtonDown += (_, e) =>
        {
            if (OwnerWindow == null)
            {
                e.Handled = true;
                PopupRequested?.Invoke();
            }
        };
        Grid.SetColumn(_textHudGrid, 1);
        _mainGrid.Children.Add(_textHudGrid);

        // ── Side-by-Side Content Grid ──────────────────────────────────────────
        _contentGrid.VerticalAlignment = VerticalAlignment.Center;
        _contentGrid.ClipToBounds = true;
        _contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _contentGrid.ColumnDefinitions.Add(_colTrackInfo);
        _contentGrid.ColumnDefinitions.Add(_colDivider);
        _contentGrid.ColumnDefinitions.Add(_colLyrics);

        // Track Info Column: Title (Line 1) + Artist (Line 2)
        _trackInfoCol.VerticalAlignment = VerticalAlignment.Center;
        _trackInfoCol.ClipToBounds = true;
        Grid.SetColumn(_trackInfoCol, 0);

        _titleRow.SlotHeight = 22;
        _titleRow.Text.FontSize = 13.5;
        _titleRow.Text.FontWeight = FontWeights.SemiBold;
        _titleRow.Text.Foreground = _titleBrush;
        _trackInfoCol.Children.Add(_titleRow);

        _artistRow.SlotHeight = 18;
        _artistRow.Text.FontSize = 12;
        _artistRow.Text.FontWeight = FontWeights.Normal;
        _artistRow.Text.Foreground = _artistBrush;
        _artistRow.Margin = new Thickness(0, 1, 0, 0);
        _trackInfoCol.Children.Add(_artistRow);

        _contentGrid.Children.Add(_trackInfoCol);

        // Subtle vertical divider between track info and lyrics
        _divider.Width = 1;
        _divider.Background = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
        _divider.Margin = new Thickness(8, 4, 8, 4);
        _divider.VerticalAlignment = VerticalAlignment.Stretch;
        _divider.Visibility = Visibility.Collapsed;
        Grid.SetColumn(_divider, 1);
        _contentGrid.Children.Add(_divider);

        // Dedicated Lyrics Column: Previous line (dimmed) + Current line (bold) + Next line (dimmed)
        _lyricsCol.VerticalAlignment = VerticalAlignment.Center;
        _lyricsCol.ClipToBounds = true;
        Grid.SetColumn(_lyricsCol, 2);

        for (int i = 0; i < MaxExtraContextLines; i++)
        {
            var tb = CreateContextLyricBlock();
            _extraPrevBlocks.Add(tb);
            _lyricsCol.Children.Add(tb);
        }

        _lyricPrevBlock.FontSize = 10;
        _lyricPrevBlock.Foreground = _lyricsDimBrush;
        _lyricPrevBlock.Opacity = 0.45;
        _lyricPrevBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        _lyricPrevBlock.TextWrapping = TextWrapping.NoWrap;
        _lyricPrevBlock.VerticalAlignment = VerticalAlignment.Center;
        _lyricPrevBlock.Margin = new Thickness(0);
        _lyricPrevBlock.Visibility = Visibility.Collapsed;
        _lyricsCol.Children.Add(_lyricPrevBlock);

        _lyricCurrentRow.SlotHeight = 18;
        _lyricCurrentRow.Text.FontSize = 12.5;
        _lyricCurrentRow.Text.FontWeight = FontWeights.Bold;
        _lyricCurrentRow.Text.Foreground = Brushes.White;
        _lyricsCol.Children.Add(_lyricCurrentRow);

        _lyricTranslatedRow.SlotHeight = 15;
        _lyricTranslatedRow.Text.FontSize = 10.5;
        _lyricTranslatedRow.Text.FontWeight = FontWeights.SemiBold;
        _lyricTranslatedRow.Text.Foreground = _lyricsDimBrush;
        _lyricTranslatedRow.Margin = new Thickness(0, 1, 0, 0);
        _lyricTranslatedRow.Visibility = Visibility.Collapsed;
        _lyricsCol.Children.Add(_lyricTranslatedRow);

        _lyricNextBlock.FontSize = 10;
        _lyricNextBlock.Foreground = _lyricsDimBrush;
        _lyricNextBlock.Opacity = 0.45;
        _lyricNextBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        _lyricNextBlock.TextWrapping = TextWrapping.NoWrap;
        _lyricNextBlock.VerticalAlignment = VerticalAlignment.Center;
        _lyricNextBlock.Margin = new Thickness(0);
        _lyricNextBlock.Visibility = Visibility.Collapsed;
        _lyricsCol.Children.Add(_lyricNextBlock);

        for (int i = 0; i < MaxExtraContextLines; i++)
        {
            var tb = CreateContextLyricBlock();
            _extraNextBlocks.Add(tb);
            _lyricsCol.Children.Add(tb);
        }

        _contentGrid.Children.Add(_lyricsCol);

        _textHudGrid.Children.Add(_contentGrid);

        // ── 2. Scroll Wheel Volume HUD ─────────────────────────────────────────
        BuildVolumeHud();
        _textHudGrid.Children.Add(_volumeHud);

        // ── 3. Hover Transport Controls Overlay ────────────────────────────────
        _btnPrev = MakeTransportButton("IcPrev", 14, Strings.Previous, () =>
        {
            if (DemoMode) return;
            MediaService.Instance.Previous();
        });
        _btnPlayPause = MakePlayPauseButton();
        _btnNext = MakeTransportButton("IcNext", 14, Strings.Next, () =>
        {
            if (DemoMode) return;
            MediaService.Instance.Next();
        });

        var transportStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 2, 0)
        };
        transportStack.Children.Add(_btnPrev);
        transportStack.Children.Add(_btnPlayPause);
        transportStack.Children.Add(_btnNext);

        _transportOverlay.HorizontalAlignment = HorizontalAlignment.Right;
        _transportOverlay.VerticalAlignment = VerticalAlignment.Stretch;
        _transportOverlay.CornerRadius = new CornerRadius(0, 11, 11, 0);
        _transportOverlay.Padding = new Thickness(14, 0, 6, 0);
        _transportOverlay.Opacity = 0;
        _transportOverlay.IsHitTestVisible = false;
        _transportOverlay.RenderTransform = _transportTranslate;
        _transportOverlay.Child = transportStack;
        UpdateTransportOverlayBrush();

        // ── 4. Progress bar along the bottom ───────────────────────────────────
        _chipBar.Height = 2.5;
        _chipBar.CornerRadius = new CornerRadius(0, 0, 11, 11);
        _chipBar.Background = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
        _chipBar.VerticalAlignment = VerticalAlignment.Bottom;
        _chipBar.HorizontalAlignment = HorizontalAlignment.Stretch;
        _chipBar.ClipToBounds = true;

        _chipBarFill.Height = 2.5;
        _chipBarFill.CornerRadius = new CornerRadius(0, 0, 0, 11);
        _chipBarFill.Background = new SolidColorBrush(_accent);
        _chipBarFill.HorizontalAlignment = HorizontalAlignment.Left;
        _chipBar.Child = _chipBarFill;

        // Add layers to root Grid
        Children.Add(_mainGrid);
        Children.Add(_transportOverlay);
        Children.Add(_chipBar);

        // Hover events for standalone/preview mode
        MouseEnter += (_, _) => SetHover(true);
        MouseLeave += (_, _) => { if (!IsMouseOver) SetHover(false); };

        // Re-measure dynamic marquee scroll on layout resize
        _trackInfoCol.SizeChanged += (_, _) =>
        {
            if (_trackInfoCol.ActualWidth > 10)
            {
                UpdateTitleMarquee();
                UpdateArtistMarquee();
            }
        };

        _lyricsCol.SizeChanged += (_, _) =>
        {
            if (_lyricsCol.ActualWidth > 10)
            {
                UpdateLyricMarquee();
            }
        };

        SizeChanged += (_, _) => UpdateProgressBars();

        // Continuous lyrics synchronization timer (200ms) — managed by Loaded/Unloaded so previews don't leak
        _lyricsSyncTimer.Tick += (_, _) =>
        {
            if (DemoMode) return;
            if (MediaService.Instance.Ready && MediaService.Instance.Playing)
            {
                UpdateCurrentLyricLine();
                UpdateProgressBars();
            }
        };
        Loaded += (_, _) =>
        {
            if (!DemoMode && !_lyricsSyncTimer.IsEnabled)
                _lyricsSyncTimer.Start();
        };
        Unloaded += (_, _) => StopTimers();
    }

    public void StopTimers()
    {
        _lyricsSyncTimer.Stop();
        _volumeTimer?.Stop();
    }

    // ── Taskbar Constraints (ensures transport buttons and overlays never clip) ─
    public void SetTaskbarConstraints(bool isTaskbar, double targetHeight, bool refreshDisplay = true)
    {
        _isTaskbarMode = isTaskbar;
        _targetHeight = targetHeight;

        if (isTaskbar)
        {
            double btnDim = Math.Min(28, Math.Max(18, targetHeight - 4));
            _btnPrev.Width = btnDim;
            _btnPrev.Height = btnDim;
            _btnPlayPause.Width = btnDim;
            _btnPlayPause.Height = btnDim;
            _btnNext.Width = btnDim;
            _btnNext.Height = btnDim;

            if (_btnPlayPause.Content is Viewbox playBox)
            {
                playBox.Width = 14;
                playBox.Height = 14;
            }
            if (_btnPrev.Content is Viewbox prevBox)
            {
                prevBox.Width = 13;
                prevBox.Height = 13;
            }
            if (_btnNext.Content is Viewbox nextBox)
            {
                nextBox.Width = 13;
                nextBox.Height = 13;
            }

            _transportOverlay.Height = targetHeight;
            _transportOverlay.MaxHeight = targetHeight;
            _transportOverlay.VerticalAlignment = VerticalAlignment.Center;
            _transportOverlay.Padding = new Thickness(10, 0, 4, 0);

            Height = targetHeight;
            _mainGrid.Height = targetHeight;
            _mainGrid.Margin = new Thickness(4, 1, 4, 2);

            double maxArt = Math.Max(18, targetHeight - 4);
            _art.Height = Math.Min(App.Config?.albumCoverSize > 0 ? App.Config.albumCoverSize : 40, maxArt);
            _art.Width = _art.Height;

            double availTextH = Math.Max(24, targetHeight - 4);
            if (targetHeight < 34)
            {
                _titleRow.SlotHeight = Math.Max(13, Math.Floor(availTextH * 0.54));
                _artistRow.SlotHeight = Math.Max(11, Math.Floor(availTextH * 0.44));
                _lyricCurrentRow.SlotHeight = Math.Min(18, Math.Max(15, targetHeight - 10));
            }
            else
            {
                _titleRow.SlotHeight = Math.Min(19, Math.Floor(availTextH * 0.54));
                _artistRow.SlotHeight = Math.Min(15, Math.Floor(availTextH * 0.44));
                _lyricCurrentRow.SlotHeight = 16;
            }
        }
        else
        {
            _btnPrev.Width = 30;
            _btnPrev.Height = 36;
            _btnPlayPause.Width = 34;
            _btnPlayPause.Height = 36;
            _btnNext.Width = 30;
            _btnNext.Height = 36;

            if (_btnPlayPause.Content is Viewbox playBox)
            {
                playBox.Width = 17;
                playBox.Height = 17;
            }
            if (_btnPrev.Content is Viewbox prevBox)
            {
                prevBox.Width = 15;
                prevBox.Height = 15;
            }
            if (_btnNext.Content is Viewbox nextBox)
            {
                nextBox.Width = 15;
                nextBox.Height = 15;
            }

            _transportOverlay.Height = double.NaN;
            _transportOverlay.MaxHeight = double.PositiveInfinity;
            _transportOverlay.VerticalAlignment = VerticalAlignment.Stretch;
            _transportOverlay.Padding = new Thickness(14, 0, 6, 0);

            Height = 48;
            _mainGrid.Height = double.NaN;
            _mainGrid.Margin = new Thickness(4, 3, 4, 4);

            int artSize = App.Config?.albumCoverSize > 0 ? App.Config.albumCoverSize : 40;
            _art.Width = artSize;
            _art.Height = artSize;

            _titleRow.SlotHeight = 22;
            _artistRow.SlotHeight = 18;
            _lyricCurrentRow.SlotHeight = 18;
        }

        if (refreshDisplay)
        {
            if (App.Config != null)
                ApplyConfig();
            else
                UpdateDisplay();
        }
    }

    private TextBlock CreateContextLyricBlock()
    {
        return new TextBlock
        {
            FontSize = 10,
            Foreground = _lyricsDimBrush,
            Opacity = 0.35,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 1, 0, 1),
            Visibility = Visibility.Collapsed,
        };
    }

    private void BuildVolumeHud()
    {
        _volumeHud.VerticalAlignment = VerticalAlignment.Center;
        _volumeHud.HorizontalAlignment = HorizontalAlignment.Stretch;
        _volumeHud.Margin = new Thickness(0, 0, 8, 0);
        _volumeHud.Opacity = 0;
        _volumeHud.Visibility = Visibility.Collapsed;
        _volumeHud.IsHitTestVisible = false;

        _volumeHud.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _volumeHud.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _volumeHud.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Speaker icon
        var speakerGroup = new GeometryGroup();
        speakerGroup.Children.Add(Geometry.Parse("M11,5 L6,9 H2 V15 H6 L11,19 Z"));
        speakerGroup.Children.Add(Geometry.Parse("M15.5,8.5 A5,5 0 0 1 15.5,15.5"));

        var speakerCanvas = new Canvas { Width = 24, Height = 24 };
        _volumeSpeakerPath.Data = speakerGroup;
        _volumeSpeakerPath.Stroke = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E9EAF0"));
        _volumeSpeakerPath.StrokeThickness = 2.0;
        _volumeSpeakerPath.StrokeStartLineCap = PenLineCap.Round;
        _volumeSpeakerPath.StrokeEndLineCap = PenLineCap.Round;
        _volumeSpeakerPath.StrokeLineJoin = PenLineJoin.Round;
        speakerCanvas.Children.Add(_volumeSpeakerPath);
        var speakerBox = new Viewbox
        {
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Child = speakerCanvas,
        };
        Grid.SetColumn(speakerBox, 0);
        _volumeHud.Children.Add(speakerBox);

        // Mini slider track: 4px height, 2px radius, translucent neutral
        _volumeBarTrack.Height = 4;
        _volumeBarTrack.CornerRadius = new CornerRadius(2);
        _volumeBarTrack.Background = new SolidColorBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));
        _volumeBarTrack.VerticalAlignment = VerticalAlignment.Center;
        _volumeBarTrack.HorizontalAlignment = HorizontalAlignment.Stretch;
        _volumeBarTrack.ClipToBounds = true;

        // Mini slider fill: 4px height, 2px radius, synced with active accent
        _volumeBarFill.Height = 4;
        _volumeBarFill.CornerRadius = new CornerRadius(2);
        _volumeBarFill.Background = new SolidColorBrush(_accent);
        _volumeBarFill.HorizontalAlignment = HorizontalAlignment.Left;
        _volumeBarTrack.Child = _volumeBarFill;

        _volumeBarTrack.SizeChanged += (_, _) => UpdateVolumeFill(_lastVolumePct);
        Grid.SetColumn(_volumeBarTrack, 1);
        _volumeHud.Children.Add(_volumeBarTrack);

        // Percentage text: 13px, weight 600, width 28px, right-aligned
        _volumeText.FontSize = 13;
        _volumeText.FontWeight = FontWeights.SemiBold;
        _volumeText.Foreground = Brushes.White;
        _volumeText.Width = 28;
        _volumeText.TextAlignment = TextAlignment.Right;
        _volumeText.VerticalAlignment = VerticalAlignment.Center;
        _volumeText.Margin = new Thickness(8, 0, 0, 0);
        _volumeText.Text = "62";
        Grid.SetColumn(_volumeText, 2);
        _volumeHud.Children.Add(_volumeText);
    }

    private Button MakePlayPauseButton()
    {
        _btnPlayPausePath.Data = (Geometry)Application.Current.Resources["IcPlay"];
        _btnPlayPausePath.Fill = Brushes.White;
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(_btnPlayPausePath);
        var box = new Viewbox
        {
            Width = 17,
            Height = 17,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = canvas,
        };

        var btn = new Button
        {
            Width = 34,
            Height = 36,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = Strings.Play,
            Content = box,
            Template = CreateButtonTemplate(),
        };
        btn.Click += (_, e) =>
        {
            e.Handled = true;
            if (DemoMode) return;
            MediaService.Instance.TogglePlayback();
        };
        return btn;
    }

    private Button MakeTransportButton(string iconKey, double size, string tooltip, Action action)
    {
        var path = new Path
        {
            Data = (Geometry)Application.Current.Resources[iconKey],
            Fill = Brushes.White,
        };
        if (iconKey == "IcPrev") _btnPrevPath = path;
        else if (iconKey == "IcNext") _btnNextPath = path;
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(path);
        var box = new Viewbox
        {
            Width = size + 1,
            Height = size + 1,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = canvas,
        };
        var btn = new Button
        {
            Width = 30,
            Height = 36,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = tooltip,
            Content = box,
            Template = CreateButtonTemplate(),
        };
        btn.Click += (_, e) =>
        {
            e.Handled = true;
            action();
        };
        return btn;
    }

    private static ControlTemplate CreateButtonTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var bdFactory = new FrameworkElementFactory(typeof(Border));
        bdFactory.Name = "bd";
        bdFactory.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bdFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        bdFactory.SetValue(Border.PaddingProperty, new Thickness(4));

        var cpFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        cpFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cpFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        bdFactory.AppendChild(cpFactory);
        template.VisualTree = bdFactory;

        var hoverTrigger = new Trigger { Property = Button.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty,
            new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)), "bd"));
        template.Triggers.Add(hoverTrigger);

        var disabledTrigger = new Trigger { Property = Button.IsEnabledProperty, Value = false };
        disabledTrigger.Setters.Add(new Setter(Border.OpacityProperty, 0.35, "bd"));
        template.Triggers.Add(disabledTrigger);

        return template;
    }

    // ── Hover & Transport Overlay ────────────────────────────────────────────
    private string SkipMode => App.Config?.compactSkipMode is "always" or "off" or "hover"
        ? App.Config.compactSkipMode
        : "hover";

    public void SetHover(bool hovering)
    {
        if (_isHovered == hovering) return;
        _isHovered = hovering;
        _titleRow.PauseScroll(hovering);
        _artistRow.PauseScroll(hovering);
        _lyricCurrentRow.PauseScroll(hovering);
        _lyricTranslatedRow.PauseScroll(hovering);
        UpdateTransportOverlay(hovering);
    }

    private void UpdateTransportOverlay(bool hover)
    {
        var mode = SkipMode;
        if (mode == "off")
        {
            _transportOverlay.BeginAnimation(OpacityProperty, null);
            _transportTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            _transportOverlay.Opacity = 0;
            _transportTranslate.X = 120;
            _transportOverlay.IsHitTestVisible = false;
            return;
        }
        bool show = mode == "always" || hover;
        UpdateTransportButtonStates();
        var ease = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn };
        var slideAnim = new DoubleAnimation(show ? 0 : 120, TimeSpan.FromMilliseconds(show ? 220 : 180))
        {
            EasingFunction = ease
        };
        var fadeAnim = new DoubleAnimation(show ? 1 : 0, TimeSpan.FromMilliseconds(show ? 200 : 160));
        _transportTranslate.BeginAnimation(TranslateTransform.XProperty, slideAnim);
        _transportOverlay.BeginAnimation(OpacityProperty, fadeAnim);
        _transportOverlay.IsHitTestVisible = show;
    }

    private void UpdateTransportButtonStates()
    {
        bool playing = DemoMode || (MediaService.Instance.Ready && MediaService.Instance.Playing);
        _btnPlayPausePath.Data = (Geometry)Application.Current.Resources[playing ? "IcPause" : "IcPlay"];
        _btnPlayPause.ToolTip = playing ? Strings.Pause : Strings.Play;
        _btnPrev.IsEnabled = DemoMode || MediaService.Instance.CanGoPrevious;
        _btnNext.IsEnabled = DemoMode || MediaService.Instance.CanGoNext;
        _btnPlayPause.IsEnabled = DemoMode || MediaService.Instance.Ready;
    }

    // ── Volume HUD feedback (1.5s timer) ────────────────────────────────────
    public void ShowVolumeHud(double volume)
    {
        int pct = (int)Math.Round(Math.Clamp(volume, 0.0, 1.0) * 100.0);
        _lastVolumePct = pct;
        _volumeText.Text = pct.ToString();
        UpdateVolumeFill(pct);

        if (_volumeTimer == null)
        {
            _volumeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _volumeTimer.Tick += (_, _) => HideVolumeHud();
        }
        _volumeTimer.Stop();
        _volumeTimer.Start();

        if (!_volumeHudShowing || _volumeHud.Visibility != Visibility.Visible)
        {
            _volumeHudShowing = true;
            _volumeHud.Visibility = Visibility.Visible;
            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(150));
            var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150));
            _volumeHud.BeginAnimation(OpacityProperty, fadeIn);
            _contentGrid.BeginAnimation(OpacityProperty, fadeOut);
        }
    }

    private void HideVolumeHud()
    {
        _volumeTimer?.Stop();
        _volumeHudShowing = false;
        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200));
        fadeOut.Completed += (_, _) =>
        {
            if (!_volumeHudShowing)
                _volumeHud.Visibility = Visibility.Collapsed;
        };
        var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200));
        _volumeHud.BeginAnimation(OpacityProperty, fadeOut);
        _contentGrid.BeginAnimation(OpacityProperty, fadeIn);
    }

    private void UpdateVolumeFill(int pct)
    {
        double trackW = _volumeBarTrack.ActualWidth;
        if (trackW > 0)
        {
            _volumeBarFill.Width = Math.Max(0, trackW * (pct / 100.0));
        }
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        if (DemoMode)
        {
            int delta = e.Delta > 0 ? 2 : -2;
            _demoVolume = Math.Clamp(_demoVolume + delta, 0, 100);
            ShowVolumeHud(_demoVolume / 100.0);
            e.Handled = true;
            return;
        }
        base.OnPreviewMouseWheel(e);
    }

    // ── Config application ───────────────────────────────────────────────────
    public void ApplyConfig()
    {
        var c = App.Config;
        _lineFontFamily = string.IsNullOrEmpty(c.titleFontFamily) ? new FontFamily("Segoe UI") : new FontFamily(c.titleFontFamily);
        _artistFontFamily = string.IsNullOrEmpty(c.artistFontFamily) ? new FontFamily("Segoe UI") : new FontFamily(c.artistFontFamily);
        _lyricsFontFamily = string.IsNullOrEmpty(c.lyricsFontFamily) ? new FontFamily("Segoe UI") : new FontFamily(c.lyricsFontFamily);

        double titleSize = c.titleFontSize > 0 ? c.titleFontSize : 13.5;
        double artistSize = c.artistFontSize > 0 ? c.artistFontSize : 12;
        double lyricsSize = c.lyricsFontSize > 0 ? c.lyricsFontSize : 12;

        if (_isTaskbarMode)
        {
            MinHeight = 0;
            Height = _targetHeight;
            bool bilingualChip = ShouldShowBilingualOnChip(c, TranslationService.Instance.State);
            double availTextH = Math.Max(24, _targetHeight - 4);
            double maxTitle = Math.Max(8.5, Math.Floor(((availTextH * (c.showArtist ? 0.54 : 0.90)) / 1.33) * 2.0) / 2.0);
            double maxArtist = Math.Max(8.0, Math.Floor(((availTextH * 0.44) / 1.33) * 2.0) / 2.0);
            double maxLyric = bilingualChip
                ? Math.Max(8.5, Math.Floor(((availTextH * 0.52) / 1.33) * 2.0) / 2.0)
                : Math.Max(9.0, Math.Floor((availTextH / 1.33) * 2.0) / 2.0);
            if (_targetHeight < 34)
            {
                titleSize = Math.Min(titleSize, Math.Min(12, maxTitle));
                artistSize = Math.Min(artistSize, Math.Min(10.5, maxArtist));
                lyricsSize = Math.Min(lyricsSize, Math.Min(bilingualChip ? 10.0 : 13, maxLyric));
            }
            else
            {
                titleSize = Math.Min(titleSize, maxTitle);
                artistSize = Math.Min(artistSize, maxArtist);
                lyricsSize = Math.Min(lyricsSize, maxLyric);
            }
            _titleRow.SlotHeight = Math.Max(13, Math.Min(availTextH, Math.Ceiling(titleSize * 1.35)));
            _artistRow.SlotHeight = Math.Max(11, Math.Min(availTextH, Math.Ceiling(artistSize * 1.35)));
            _lyricCurrentRow.SlotHeight = Math.Max(14, Math.Min(availTextH, Math.Ceiling(lyricsSize * 1.35)));
        }
        else
        {
            bool isVert = string.Equals(c.chipOrientation, "vertical", StringComparison.OrdinalIgnoreCase);
            _titleRow.SlotHeight = Math.Max(22, Math.Ceiling(titleSize * 1.35));
            _artistRow.SlotHeight = Math.Max(18, Math.Ceiling(artistSize * 1.35));
            _lyricCurrentRow.SlotHeight = Math.Max(18, Math.Ceiling(lyricsSize * 1.35));
            double infoH = _titleRow.SlotHeight + (c.showArtist ? _artistRow.SlotHeight + Math.Clamp(c.titleArtistSpacing, 0, 20) : 0);
            double contentH = Math.Max(c.showAlbumCover ? _art.Height : 0, Math.Max(infoH, _lyricCurrentRow.SlotHeight));
            double minH = Math.Max(48, contentH + 8);
            MinHeight = minH;
            Height = c.chipHeight > 0
                ? Math.Max(minH, Math.Clamp(c.chipHeight, isVert ? 72 : 48, 480))
                : (isVert ? double.NaN : minH);
        }

        _titleRow.Text.FontFamily = _lineFontFamily;
        _artistRow.Text.FontFamily = _artistFontFamily;
        _lyricCurrentRow.Text.FontFamily = _lyricsFontFamily;
        _lyricTranslatedRow.Text.FontFamily = _lyricsFontFamily;
        _lyricPrevBlock.FontFamily = _lyricsFontFamily;
        _lyricNextBlock.FontFamily = _lyricsFontFamily;

        _titleRow.Text.FontSize = titleSize;
        _artistRow.Text.FontSize = artistSize;
        _lyricCurrentRow.Text.FontSize = lyricsSize;
        double transChipSize = Math.Max(9.0, lyricsSize - 1.5);
        _lyricTranslatedRow.Text.FontSize = transChipSize;
        _lyricTranslatedRow.SlotHeight = Math.Max(13, Math.Ceiling(transChipSize * 1.35));

        double contextSize = Math.Max(8.5, lyricsSize - 2);
        bool isVertical = !_isTaskbarMode && string.Equals(c.chipOrientation, "vertical", StringComparison.OrdinalIgnoreCase);
        if (!_isTaskbarMode && !isVertical)
        {
            double effH = c?.chipHeight > 0 ? Math.Clamp(c.chipHeight, 48, 480) : 48.0;
            double availCtxPerLine = Math.Max(0, (effH - 4.0 - _lyricCurrentRow.SlotHeight) / 2.0);
            double maxCtxFont = Math.Max(8.5, Math.Floor((availCtxPerLine / 1.35) * 2.0) / 2.0);
            contextSize = Math.Min(contextSize, maxCtxFont);
        }
        _lyricPrevBlock.FontSize = contextSize;
        _lyricNextBlock.FontSize = contextSize;
        foreach (var tb in _extraPrevBlocks)
        {
            tb.FontFamily = _lyricsFontFamily;
            tb.FontSize = contextSize;
        }
        foreach (var tb in _extraNextBlocks)
        {
            tb.FontFamily = _lyricsFontFamily;
            tb.FontSize = contextSize;
        }

        bool lightBg = IsEffectiveBackgroundLight(c, ArtworkPalette.IsWindowsTaskbarLight());
        var defaultTitleBrush = lightBg
            ? new SolidColorBrush(Color.FromRgb(0x14, 0x15, 0x1B))
            : Brushes.White;
        var defaultArtistBrush = lightBg
            ? new SolidColorBrush(Color.FromRgb(0x4A, 0x4E, 0x5E))
            : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#B8BCC8"));
        var defaultDimBrush = lightBg
            ? new SolidColorBrush(Color.FromRgb(0x66, 0x6B, 0x7F))
            : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8E95AA"));

        _titleBrush = c.useCustomTitleColor ? ParseBrush(c.titleTextColor, defaultTitleBrush) : defaultTitleBrush;
        _artistBrush = c.useCustomArtistColor ? ParseBrush(c.artistTextColor, defaultArtistBrush) : defaultArtistBrush;
        _lyricsDimBrush = c.useCustomLyricsColor ? ParseBrush(c.lyricsTextColor, defaultDimBrush) : defaultDimBrush;

        _titleRow.Text.Foreground = _titleBrush;
        _artistRow.Text.Foreground = _artistBrush;
        _artistRow.Margin = new Thickness(0, _isTaskbarMode ? Math.Min(1, c.titleArtistSpacing) : Math.Clamp(c.titleArtistSpacing, 0, 20), 0, 0);
        _lyricPrevBlock.Foreground = _lyricsDimBrush;
        _lyricNextBlock.Foreground = _lyricsDimBrush;
        foreach (var tb in _extraPrevBlocks) tb.Foreground = _lyricsDimBrush;
        foreach (var tb in _extraNextBlocks) tb.Foreground = _lyricsDimBrush;

        var curLyricBrush = (c.highlightCurrentLine && !c.useCustomLyricsColor)
            ? new SolidColorBrush(EnsureReadableOnDark(_accent))
            : (c.useCustomLyricsColor ? ParseBrush(c.lyricsTextColor, defaultTitleBrush) : defaultTitleBrush);
        _lyricCurrentRow.Text.Foreground = curLyricBrush;
        _lyricTranslatedRow.Text.Foreground = curLyricBrush;

        var iconInk = lightBg
            ? new SolidColorBrush(Color.FromRgb(0x14, 0x15, 0x1B))
            : Brushes.White;
        _btnPlayPausePath.Fill = iconInk;
        if (_btnPrevPath != null) _btnPrevPath.Fill = iconInk;
        if (_btnNextPath != null) _btnNextPath.Fill = iconInk;
        _volumeSpeakerPath.Stroke = iconInk;
        _volumeText.Foreground = iconInk;
        _volumeBarTrack.Background = lightBg
            ? new SolidColorBrush(Color.FromArgb(0x30, 0x00, 0x00, 0x00))
            : new SolidColorBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));
        _volumeBarFill.Background = new SolidColorBrush(EnsureReadableOnDark(_accent));
        _chipBar.Background = lightBg
            ? new SolidColorBrush(Color.FromArgb(0x22, 0x00, 0x00, 0x00))
            : new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
        _divider.Background = lightBg
            ? new SolidColorBrush(Color.FromArgb(0x24, 0x00, 0x00, 0x00))
            : new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
        UpdateTransportOverlayBrush();

        int artSize = c.albumCoverSize > 0 ? c.albumCoverSize : 40;
        if (_isTaskbarMode)
        {
            double maxArt = Math.Max(18, _targetHeight - 4);
            artSize = (int)Math.Min(artSize, maxArt);
        }
        _art.Width = artSize;
        _art.Height = artSize;
        _art.Visibility = c.showAlbumCover ? Visibility.Visible : Visibility.Collapsed;

        var ls = DemoMode ? null : LyricsService.Instance;
        _lyrics = DemoMode ? DemoLyrics : (ls?.State == "synced" ? ls.SyncedLyrics : null);
        _renderedIndex = GetCurrentLineIndex();
        _lastAnimatedIndex = _renderedIndex;

        UpdateDisplay();
        UpdateArtwork();
        UpdateProgressBars();
        UpdateTransportOverlay(_isHovered);
        UpdateTransportButtonStates();
        if (_isHovered)
        {
            _titleRow.PauseScroll(true);
            _artistRow.PauseScroll(true);
            _lyricCurrentRow.PauseScroll(true);
        }
    }

    private static SolidColorBrush ParseBrush(string hex, SolidColorBrush fallback)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
        catch { return fallback; }
    }

    public static bool IsEffectiveBackgroundLight(AppConfig c, bool isWindowsTaskbarLight)
    {
        bool onTaskbarOrDesktop = c != null && ((c.chipMode == "taskbar" && c.taskbarBlend) || c.transparentBackground);
        return onTaskbarOrDesktop && isWindowsTaskbarLight;
    }

    private void UpdateTransportOverlayBrush()
    {
        var bg = ResolveEffectiveBackgroundColor();
        var grad = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
        };
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, bg.R, bg.G, bg.B), 0.0));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(0xF2, bg.R, bg.G, bg.B), 0.38));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(0xFA, bg.R, bg.G, bg.B), 1.0));
        _transportOverlay.Background = grad;
    }

    private static Color ResolveEffectiveBackgroundColor()
    {
        var c = App.Config;
        bool onTaskbarOrDesktop = c != null && ((c.chipMode == "taskbar" && c.taskbarBlend) || c.transparentBackground);
        if (onTaskbarOrDesktop && ArtworkPalette.IsWindowsTaskbarLight())
            return Color.FromRgb(0xF3, 0xF3, 0xF3);
        return onTaskbarOrDesktop
            ? Color.FromRgb(0x1C, 0x1C, 0x1C)
            : Color.FromRgb(0x14, 0x15, 0x1B);
    }

    private static Color EnsureReadableOnDark(Color c, double minLuminance = 0.42)
        => ArtworkPalette.EnsureReadableOn(c, ResolveEffectiveBackgroundColor(), 5.2);

    // ── Media & Lyrics state updates ─────────────────────────────────────────
    public void OnMediaPropertyChanged(string prop)
    {
        switch (prop)
        {
            case "Track":
            case "Artist":
            case "Album":
            case "Identity":
            case "Ready":
                _renderedIndex = -1;
                UpdateCurrentLyricLine();
                UpdateDisplay();
                UpdateTransportButtonStates();
                break;
            case "Playing":
            case "CanGoNext":
            case "CanGoPrevious":
                UpdateTransportButtonStates();
                break;
            case "Artwork":
                UpdateArtwork();
                break;
            case "ProgressRatio":
                UpdateProgressBars();
                break;
            case "PositionSeconds":
                UpdateCurrentLyricLine();
                UpdateProgressBars();
                break;
            case "Volume":
                if (!DemoMode)
                    ShowVolumeHud(MediaService.Instance.Volume);
                break;
        }
    }

    public void OnLyricsPropertyChanged(string prop)
    {
        if (prop is not nameof(LyricsService.State) && prop is not nameof(LyricsService.SyncedLyrics)) return;
        var ls = LyricsService.Instance;
        _lyrics = ls.State == "synced" ? ls.SyncedLyrics : null;
        _renderedIndex = GetCurrentLineIndex();
        _lastAnimatedIndex = _renderedIndex;
        UpdateDisplay();
    }

    public void OnTranslationPropertyChanged(string prop)
    {
        if (DemoMode) return;
        if (prop is nameof(TranslationService.State) or nameof(TranslationService.TranslatedLines))
            UpdateDisplay();
    }

    public void OnAccentChanged(Color accent)
    {
        _accent = accent;
        _chipBarFill.Background = new SolidColorBrush(accent);
        _volumeBarFill.Background = new SolidColorBrush(EnsureReadableOnDark(accent));
        _art.SetArtwork(MediaService.Instance.Artwork, accent);
        UpdateProgressBars();
        if (App.Config?.highlightCurrentLine == true && !App.Config.useCustomLyricsColor)
        {
            var readable = new SolidColorBrush(EnsureReadableOnDark(accent));
            _lyricCurrentRow.Text.Foreground = readable;
            _lyricTranslatedRow.Text.Foreground = readable;
        }
    }

    private void UpdateArtwork()
    {
        _art.SetArtwork(MediaService.Instance.Artwork, _accent);
        UpdateProgressBars();
    }

    private void UpdateProgressBars()
    {
        double ratio = DemoMode ? 0.42 : MediaService.Instance.ProgressRatio;
        bool hasLength = DemoMode || (MediaService.Instance.Length > 0 && MediaService.Instance.Ready);
        string placement = App.Config?.progressPlacement ?? "cover";
        bool showChipBar = placement == "bar" && hasLength;
        bool showCoverBar = placement == "cover" && hasLength;

        _chipBar.Visibility = showChipBar ? Visibility.Visible : Visibility.Collapsed;
        double w = ActualWidth > 0 ? ActualWidth : (!double.IsNaN(Width) && Width > 0 ? Width : 344);
        _chipBarFill.Width = Math.Max(0, w * Math.Clamp(ratio, 0, 1));
        _art.UpdateProgress(ratio, showCoverBar);
    }

    public readonly record struct ChipLayout(bool IsVertical, double Width, double Height, double InfoWeight, double LyricsWeight, double ArtSize);

    public static bool ShouldShowTranslatedOnChip(AppConfig c, string translationState)
    {
        if (c == null || !c.aiTranslateEnabled || translationState != "ready")
            return false;
        if (string.Equals(c.aiTranslateChipMode, "translated", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.aiTranslateChipMode, "bilingual", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(c.aiTranslateChipMode, "follow", StringComparison.OrdinalIgnoreCase))
            return !string.Equals(c.aiTranslateDisplayMode, "original", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    public static bool ShouldShowBilingualOnChip(AppConfig c, string translationState)
    {
        if (c == null || !c.aiTranslateEnabled || translationState != "ready")
            return false;
        if (string.Equals(c.aiTranslateChipMode, "bilingual", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(c.aiTranslateChipMode, "follow", StringComparison.OrdinalIgnoreCase))
            return string.Equals(c.aiTranslateDisplayMode, "bilingual", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    public static (bool LayoutTrackInfo, bool LayoutLyrics) ComputeLayoutFlags(
        bool hasTrackInfo, bool showLyricsConfig, bool showLyricsPanel, bool isTaskbarMode, bool isLoadingLyrics)
    {
        if (isTaskbarMode || isLoadingLyrics)
        {
            // Lock layout width to the user's configured mode so switching tracks
            // or waiting for lyrics never expands/shrinks the taskbar chip horizontally.
            bool layoutTrackInfo = hasTrackInfo || !showLyricsConfig;
            return (layoutTrackInfo, showLyricsConfig);
        }
        return (hasTrackInfo || !showLyricsPanel, showLyricsPanel);
    }

    public (bool hasTrackInfo, bool showLyricsPanel) GetVisibleSectionFlags()
        => (_trackInfoCol.Visibility == Visibility.Visible, _lyricsCol.Visibility == Visibility.Visible);

    public static (int maxPanelWidth, int maxLyricsWidth) ComputeResizedCaps(
        AppConfig c,
        bool hasTrackInfo,
        bool showLyricsPanel,
        double startPanelW,
        double startLyricsW,
        double deltaWidthDip)
    {
        c ??= new AppConfig();
        bool isVertical = string.Equals(c.chipOrientation, "vertical", StringComparison.OrdinalIgnoreCase);

        if (isVertical)
        {
            int cap = (int)Math.Clamp(Math.Round(Math.Max(startPanelW, startLyricsW) + deltaWidthDip), 192, 592);
            return (Math.Clamp(cap, 80, 600), Math.Clamp(cap, 60, 600));
        }

        if (hasTrackInfo && showLyricsPanel)
        {
            int newPanel = (int)Math.Clamp(Math.Round(startPanelW + deltaWidthDip * 0.5 / 0.69), 80, 600);
            int newLyrics = (int)Math.Clamp(Math.Round(startLyricsW + deltaWidthDip * 0.5 / 0.714), 60, 600);
            return (newPanel, newLyrics);
        }

        if (showLyricsPanel)
        {
            int newLyrics = (int)Math.Clamp(Math.Round(startLyricsW + deltaWidthDip), 60, 600);
            return (Math.Clamp((int)Math.Round(startPanelW), 80, 600), newLyrics);
        }

        if (hasTrackInfo)
        {
            int newPanel = (int)Math.Clamp(Math.Round(startPanelW + deltaWidthDip), 80, 600);
            return (newPanel, Math.Clamp((int)Math.Round(startLyricsW), 60, 600));
        }

        return (Math.Clamp((int)Math.Round(startPanelW), 80, 600), Math.Clamp((int)Math.Round(startLyricsW), 60, 600));
    }

    public static int ComputeResizedHeight(AppConfig c, double startHeightDip, double deltaHeightDip)
    {
        bool isVertical = c != null && string.Equals(c.chipOrientation, "vertical", StringComparison.OrdinalIgnoreCase);
        int minH = isVertical ? 72 : 48;
        return (int)Math.Clamp(Math.Round(startHeightDip + deltaHeightDip), minH, 480);
    }

    public static ChipLayout ComputeLayoutGeometry(AppConfig c, bool isTaskbarMode, double targetHeight, bool hasTrackInfo, bool showLyricsPanel)
    {
        c ??= new AppConfig();
        double baseArt = c.albumCoverSize > 0 ? c.albumCoverSize : 40;
        bool showArt = c.showAlbumCover;
        bool isVertical = !isTaskbarMode && string.Equals(c.chipOrientation, "vertical", StringComparison.OrdinalIgnoreCase);

        double infoCap = Math.Clamp(!isTaskbarMode && c.floatingPanelWidth.HasValue ? c.floatingPanelWidth.Value : c.maxPanelWidth, 80, 600);
        double lyricsCap = Math.Clamp(!isTaskbarMode && c.floatingLyricsWidth.HasValue ? c.floatingLyricsWidth.Value : c.maxLyricsWidth, 60, 600);

        if (isVertical)
        {
            double vH = c.chipHeight > 0 ? Math.Clamp(c.chipHeight, 72, 480) : double.NaN;
            double vArt = showArt
                ? (c.albumCoverSize > 0
                    ? Math.Clamp(baseArt, 20, 96)
                    : (!double.IsNaN(vH) ? Math.Clamp(Math.Round(vH * 0.24), 40, 84) : 40))
                : 0;
            double vW = Math.Clamp(Math.Max(infoCap, lyricsCap) + 48, 240, 640);
            return new ChipLayout(true, vW, vH, 1.0, 1.0, vArt);
        }

        double h = isTaskbarMode ? targetHeight : (c.chipHeight > 0 ? Math.Clamp(c.chipHeight, 48, 480) : 48);
        double art = showArt
            ? (isTaskbarMode
                ? Math.Min(baseArt, Math.Max(18, targetHeight - 4))
                : (c.albumCoverSize > 0 ? Math.Min(baseArt, Math.Max(20, h - 8)) : Math.Clamp(h - 8, 40, 96)))
            : 0;
        double artReserve = showArt ? (art + 10) : 0;

        if (hasTrackInfo && showLyricsPanel)
        {
            double infoW = 124.2 * (infoCap / 180.0);
            double lyricsW = 142.8 * (lyricsCap / 200.0);
            double w = Math.Clamp(Math.Round(artReserve + 10 + 17 + infoW + lyricsW), 220, 960);
            return new ChipLayout(false, w, h, infoW, lyricsW, art);
        }

        if (showLyricsPanel)
        {
            double w = Math.Clamp(Math.Round(artReserve + 14 + lyricsCap), 140, 720);
            return new ChipLayout(false, w, h, 0, 1.0, art);
        }

        if (hasTrackInfo)
        {
            double w = Math.Clamp(Math.Round(artReserve + 14 + infoCap), 160, 720);
            return new ChipLayout(false, w, h, 1.0, 0, art);
        }

        return new ChipLayout(false, Math.Max(60, artReserve + 16), h, 0, 0, art);
    }

    // ── Display Composition (Side-by-Side & Full-Width layout modes) ──────────
    private void UpdateDisplay()
    {
        var c = App.Config;
        bool showLyricsConfig = c?.showLyrics ?? true;
        bool showTitleConfig = c?.showTitle ?? true;
        bool showArtistConfig = c?.showArtist ?? true;

        var m = MediaService.Instance;
        bool hasLyrics = _lyrics != null && _lyrics.Count > 0 && _renderedIndex >= 0;

        // Track info strings
        string trackText;
        string artistText;

        if (DemoMode)
        {
            trackText = "The Heart from Your Hate";
            artistText = "Trivium";
        }
        else if (m.Ready)
        {
            trackText = m.Track ?? m.Identity ?? Strings.NoSongPlaying;
            artistText = FormatArtistAlbum(m);
        }
        else
        {
            trackText = Strings.MediaChip;
            artistText = Strings.NoSongPlaying;
        }

        // Lyrics strings
        string prevLyric = "";
        string curLyric = "";
        string curTrans = "";
        string nextLyric = "";
        double lineDuration = -1;

        if (DemoMode)
        {
            prevLyric = "Sample lyric line one";
            curLyric = "Current lyric line";
            nextLyric = "Next lyric line, dimmer";
        }
        else if (hasLyrics)
        {
            bool translationMatches = TranslationService.Instance.MatchesCurrentLyrics();
            bool useBilingualChip = ShouldShowBilingualOnChip(c, TranslationService.Instance.State) && translationMatches;
            bool useTranslatedChip = !useBilingualChip
                && ShouldShowTranslatedOnChip(c, TranslationService.Instance.State)
                && translationMatches;

            string PickLine(int idx)
            {
                string orig = _lyrics[idx].Text ?? "";
                if (!useTranslatedChip) return orig;
                string tr = TranslationService.Instance.GetTranslatedLine(idx);
                return !string.IsNullOrWhiteSpace(tr) ? tr : orig;
            }

            curLyric = PickLine(_renderedIndex);
            if (useBilingualChip)
            {
                string tr = TranslationService.Instance.GetTranslatedLine(_renderedIndex);
                if (!string.IsNullOrWhiteSpace(tr) && !string.Equals(tr.Trim(), curLyric.Trim(), StringComparison.OrdinalIgnoreCase))
                    curTrans = tr;
            }
            if (_renderedIndex > 0)
                prevLyric = PickLine(_renderedIndex - 1);
            if (_renderedIndex + 1 < _lyrics.Count)
                nextLyric = PickLine(_renderedIndex + 1);

            if (_renderedIndex + 1 < _lyrics.Count)
                lineDuration = _lyrics[_renderedIndex + 1].Time - _lyrics[_renderedIndex].Time;
            else if (m.EffectiveLength > _lyrics[_renderedIndex].Time)
                lineDuration = m.EffectiveLength - _lyrics[_renderedIndex].Time;
        }

        // Determine layout mode:
        // 1. Both track info and lyrics enabled & lyrics available -> Side-by-Side!
        // 2. Only lyrics enabled -> Lyrics take full width!
        // 3. Only track info enabled (or lyrics unavailable) -> Track info takes full width!
        bool hasTrackInfo = showTitleConfig || showArtistConfig;
        bool showLyricsPanel = showLyricsConfig && (DemoMode || hasLyrics);
        // When lyrics are unavailable/hidden and title+artist are toggled off (Lyrics/Minimal presets),
        // fall back to showing track info so the chip never collapses to a blank box.
        bool effectiveTrackInfo = hasTrackInfo || !showLyricsPanel;
        bool effectiveTitle = showTitleConfig || !effectiveTrackInfo || (!hasTrackInfo && !showLyricsPanel);
        bool effectiveArtist = showArtistConfig || (!hasTrackInfo && !showLyricsPanel);

        // Keep chip outer width rock-solid in taskbar mode (and while loading in floating mode)
        // so switching songs never makes the chip jump horizontally on the taskbar.
        var ls = DemoMode ? null : LyricsService.Instance;
        bool isLoadingLyrics = showLyricsConfig && ls?.State == "loading";
        var (layoutTrackInfo, layoutLyrics) = ComputeLayoutFlags(
            hasTrackInfo, showLyricsConfig, showLyricsPanel, _isTaskbarMode, isLoadingLyrics);

        var layout = ComputeLayoutGeometry(c, _isTaskbarMode, _targetHeight, layoutTrackInfo, layoutLyrics);
        Width = layout.Width;
        Height = layout.Height;
        if (c?.showAlbumCover != false && layout.ArtSize > 0)
        {
            _art.Width = layout.ArtSize;
            _art.Height = layout.ArtSize;
        }

        if (layout.IsVertical)
        {
            _mainGrid.Height = double.NaN;
            _mainGrid.VerticalAlignment = !double.IsNaN(layout.Height)
                ? VerticalAlignment.Stretch
                : VerticalAlignment.Top;
            _mainGrid.Margin = new Thickness(8, 8, 8, 8);
            _art.VerticalAlignment = VerticalAlignment.Top;
            _textHudGrid.VerticalAlignment = VerticalAlignment.Stretch;
            _contentGrid.VerticalAlignment = VerticalAlignment.Stretch;
            _contentGrid.RowDefinitions[1].Height = !double.IsNaN(layout.Height)
                ? new GridLength(1, GridUnitType.Star)
                : GridLength.Auto;
            _trackInfoCol.VerticalAlignment = VerticalAlignment.Top;
            _lyricsCol.VerticalAlignment = !double.IsNaN(layout.Height)
                ? VerticalAlignment.Center
                : VerticalAlignment.Top;
            _transportOverlay.Height = 40;
            _transportOverlay.VerticalAlignment = VerticalAlignment.Top;

            _trackInfoCol.Visibility = effectiveTrackInfo ? Visibility.Visible : Visibility.Collapsed;
            _lyricsCol.Visibility = showLyricsPanel ? Visibility.Visible : Visibility.Collapsed;
            _divider.Visibility = Visibility.Collapsed;

            Grid.SetRow(_trackInfoCol, 0);
            Grid.SetColumn(_trackInfoCol, 0);
            Grid.SetColumnSpan(_trackInfoCol, 3);

            Grid.SetRow(_lyricsCol, 1);
            Grid.SetColumn(_lyricsCol, 0);
            Grid.SetColumnSpan(_lyricsCol, 3);
            _lyricsCol.Margin = new Thickness(0, effectiveTrackInfo ? 6 : 0, 0, 0);

            _colTrackInfo.Width = new GridLength(1.0, GridUnitType.Star);
            _colDivider.Width = new GridLength(0);
            _colLyrics.Width = new GridLength(0);
        }
        else
        {
            _mainGrid.Height = _isTaskbarMode ? _targetHeight : double.NaN;
            _mainGrid.VerticalAlignment = VerticalAlignment.Center;
            _mainGrid.Margin = _isTaskbarMode ? new Thickness(4, 1, 4, 2) : new Thickness(6, 2, 6, 2);
            _art.VerticalAlignment = VerticalAlignment.Center;
            _textHudGrid.VerticalAlignment = VerticalAlignment.Center;
            _contentGrid.VerticalAlignment = VerticalAlignment.Center;
            _contentGrid.RowDefinitions[1].Height = GridLength.Auto;
            _trackInfoCol.VerticalAlignment = VerticalAlignment.Center;
            _lyricsCol.VerticalAlignment = VerticalAlignment.Center;
            if (!_isTaskbarMode)
            {
                _transportOverlay.Height = double.NaN;
                _transportOverlay.VerticalAlignment = VerticalAlignment.Stretch;
            }

            Grid.SetRow(_trackInfoCol, 0);
            Grid.SetColumn(_trackInfoCol, 0);
            Grid.SetColumnSpan(_trackInfoCol, 1);

            Grid.SetRow(_lyricsCol, 0);
            Grid.SetColumn(_lyricsCol, 2);
            Grid.SetColumnSpan(_lyricsCol, 1);
            _lyricsCol.Margin = new Thickness(0);

            if (effectiveTrackInfo && showLyricsPanel)
            {
                _trackInfoCol.Visibility = Visibility.Visible;
                _lyricsCol.Visibility = Visibility.Visible;
                _divider.Visibility = Visibility.Visible;

                _colTrackInfo.Width = new GridLength(layout.InfoWeight, GridUnitType.Star);
                _colDivider.Width = GridLength.Auto;
                _colLyrics.Width = new GridLength(layout.LyricsWeight, GridUnitType.Star);
            }
            else if (showLyricsPanel && !effectiveTrackInfo)
            {
                _trackInfoCol.Visibility = Visibility.Collapsed;
                _lyricsCol.Visibility = Visibility.Visible;
                _divider.Visibility = Visibility.Collapsed;

                _colTrackInfo.Width = new GridLength(0);
                _colDivider.Width = new GridLength(0);
                _colLyrics.Width = new GridLength(1.0, GridUnitType.Star);
            }
            else
            {
                _trackInfoCol.Visibility = effectiveTrackInfo ? Visibility.Visible : Visibility.Collapsed;
                _lyricsCol.Visibility = Visibility.Collapsed;
                _divider.Visibility = Visibility.Collapsed;

                _colTrackInfo.Width = new GridLength(1.0, GridUnitType.Star);
                _colDivider.Width = new GridLength(0);
                _colLyrics.Width = new GridLength(0);
            }
        }

        _lastLineDuration = lineDuration;

        _titleRow.Visibility = effectiveTitle ? Visibility.Visible : Visibility.Collapsed;
        _artistRow.Visibility = effectiveArtist ? Visibility.Visible : Visibility.Collapsed;

        UpdateTitle(trackText);
        UpdateArtist(artistText);
        UpdateLyrics(prevLyric, curLyric, nextLyric, lineDuration, curTrans);
    }

    private static string FormatArtistAlbum(MediaService m)
    {
        if (string.IsNullOrEmpty(m.Artist)) return m.Album ?? "";
        if (string.IsNullOrEmpty(m.Album)) return m.Artist;
        return $"{m.Artist} · {m.Album}";
    }

    private void UpdateTitle(string text)
    {
        if (!string.Equals(_titleRow.LineText, text, StringComparison.Ordinal))
        {
            bool isRtl = IsRtlText(text);
            _titleRow.LineText = text;
            _titleRow.Text.Text = text;
            _titleRow.Text.FlowDirection = isRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            _titleRow.Text.HorizontalAlignment = isRtl ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }
        UpdateTitleMarquee();
    }

    private void UpdateArtist(string text)
    {
        if (!string.Equals(_artistRow.LineText, text, StringComparison.Ordinal))
        {
            bool isRtl = IsRtlText(text);
            _artistRow.LineText = text;
            _artistRow.Text.Text = text;
            _artistRow.Text.FlowDirection = isRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            _artistRow.Text.HorizontalAlignment = isRtl ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }
        UpdateArtistMarquee();
    }

    private void UpdateTitleMarquee()
    {
        double containerW = _trackInfoCol.ActualWidth > 10 ? _trackInfoCol.ActualWidth : 140.0;
        UpdateRowMarquee(_titleRow, containerW, _lineFontFamily, -1);
    }

    private void UpdateArtistMarquee()
    {
        double containerW = _trackInfoCol.ActualWidth > 10 ? _trackInfoCol.ActualWidth : 140.0;
        UpdateRowMarquee(_artistRow, containerW, _artistFontFamily, -1);
    }

    public static int ComputeExtraContextPairs(
        double chipHeight,
        double headerHeight,
        double curSlotHeight,
        double contextFontSize,
        bool isVertical,
        bool isTaskbarMode)
    {
        if (isTaskbarMode || double.IsNaN(chipHeight) || chipHeight <= 0)
            return 0;
        double availH = isVertical ? Math.Max(0, chipHeight - headerHeight - 24) : Math.Max(0, chipHeight - 8);
        double curH = curSlotHeight > 0 ? curSlotHeight : 18.0;
        double ctxLineH = Math.Max(8.5, contextFontSize) * 1.35 + 2.0;
        double remaining = availH - curH - 2 * ctxLineH;
        if (remaining <= 0) return 0;
        return Math.Clamp((int)Math.Floor(remaining / (2.0 * ctxLineH)), 0, MaxExtraContextLines);
    }

    public static (bool showPrev, bool showNext) ComputeContextLineVisibility(
        int contextLines,
        bool isTaskbarMode,
        bool isVertical,
        double targetHeight,
        double curSlotHeight,
        double contextFontSize,
        bool hasPrev,
        bool hasNext)
    {
        if (contextLines <= 0) return (false, false);
        if (isVertical) return (hasPrev, hasNext);
        if (isTaskbarMode && targetHeight < 32) return (false, false);

        double chipH = isTaskbarMode ? targetHeight : Math.Max(48.0, targetHeight);
        double vMargin = isTaskbarMode ? 3.0 : 4.0;
        double availH = Math.Max(0, chipH - vMargin);
        double curH = curSlotHeight > 0 ? curSlotHeight : 16.0;
        double ctxLineH = Math.Max(8.5, contextFontSize) * 1.35;

        if (hasPrev && hasNext)
        {
            if (availH >= curH + 2 * ctxLineH) return (true, true);
            if (availH >= curH + ctxLineH) return (false, true);
            return (false, false);
        }
        if (hasNext) return (false, availH >= curH + ctxLineH);
        if (hasPrev) return (availH >= curH + ctxLineH, false);
        return (false, false);
    }

    private void UpdateLyrics(string prev, string cur, string next, double duration, string curTrans = "")
    {
        var cfg = App.Config;
        int contextLines = cfg?.compactLyricsContextLines ?? 1;
        bool isVertical = !_isTaskbarMode && string.Equals(cfg?.chipOrientation, "vertical", StringComparison.OrdinalIgnoreCase);
        double effectiveH = !double.IsNaN(Height) && Height > 0
            ? Height
            : (ActualHeight > 0 ? ActualHeight : (cfg?.chipHeight ?? 0));
        bool hasManualHeight = !_isTaskbarMode && (cfg?.chipHeight ?? 0) > 0 && effectiveH > 0;
        bool showTranslatedRow = !string.IsNullOrWhiteSpace(curTrans);
        bool hideContextForBilingual = showTranslatedRow && (_isTaskbarMode || !hasManualHeight || effectiveH < 120);

        // When the user explicitly expanded the floating chip height, always allow context lines
        int effectiveContext = hideContextForBilingual ? 0 : (hasManualHeight ? Math.Max(1, contextLines) : contextLines);
        var (showPrev, showNext) = ComputeContextLineVisibility(
            effectiveContext,
            _isTaskbarMode,
            isVertical,
            _isTaskbarMode ? _targetHeight : Math.Max(48.0, effectiveH),
            _lyricCurrentRow.SlotHeight,
            _lyricPrevBlock.FontSize,
            !string.IsNullOrWhiteSpace(prev),
            !string.IsNullOrWhiteSpace(next));

        _lyricPrevBlock.Text = prev;
        _lyricPrevBlock.FlowDirection = IsRtlText(prev) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        _lyricPrevBlock.Visibility = showPrev ? Visibility.Visible : Visibility.Collapsed;

        _lyricNextBlock.Text = next;
        _lyricNextBlock.FlowDirection = IsRtlText(next) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        _lyricNextBlock.Visibility = showNext ? Visibility.Visible : Visibility.Collapsed;

        // Extra context lines above and below when expanded vertically in floating mode
        double headerH = isVertical
            ? Math.Max(cfg?.showAlbumCover != false ? _art.Height : 0, _titleRow.SlotHeight + (cfg?.showArtist != false ? _artistRow.SlotHeight + 4 : 0))
            : 0;
        int extraPairs = (hasManualHeight && !hideContextForBilingual)
            ? ComputeExtraContextPairs(effectiveH, headerH, _lyricCurrentRow.SlotHeight, _lyricPrevBlock.FontSize, isVertical, _isTaskbarMode)
            : 0;

        bool canPickFromLyrics = !DemoMode && _lyrics != null && _lyrics.Count > 0 && _renderedIndex >= 0;
        bool useBilingual = canPickFromLyrics
            && ShouldShowBilingualOnChip(cfg, TranslationService.Instance.State)
            && TranslationService.Instance.MatchesCurrentLyrics();
        bool useTranslated = canPickFromLyrics
            && !useBilingual
            && ShouldShowTranslatedOnChip(cfg, TranslationService.Instance.State)
            && TranslationService.Instance.MatchesCurrentLyrics();

        string PickContextLine(int idx)
        {
            if (!canPickFromLyrics || idx < 0 || idx >= _lyrics.Count) return "";
            string orig = _lyrics[idx].Text ?? "";
            if (!useTranslated) return orig;
            string tr = TranslationService.Instance.GetTranslatedLine(idx);
            return !string.IsNullOrWhiteSpace(tr) ? tr : orig;
        }

        // Collect non-empty lines above _renderedIndex - 1 (skipping blank LRC spacer lines)
        var aboveLines = new List<string>(extraPairs);
        if (extraPairs > 0 && canPickFromLyrics)
        {
            for (int idx = _renderedIndex - 2; idx >= 0 && aboveLines.Count < extraPairs; idx--)
            {
                string txt = PickContextLine(idx);
                if (!string.IsNullOrWhiteSpace(txt))
                    aboveLines.Add(txt);
            }
        }
        for (int slot = 0; slot < MaxExtraContextLines; slot++)
        {
            int distFromPrev = MaxExtraContextLines - slot;
            var tb = _extraPrevBlocks[slot];
            if (distFromPrev <= aboveLines.Count)
            {
                string txt = aboveLines[distFromPrev - 1];
                tb.Text = txt;
                tb.FlowDirection = IsRtlText(txt) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
                tb.Opacity = Math.Max(0.20, 0.42 - distFromPrev * 0.05);
                tb.Visibility = Visibility.Visible;
            }
            else
            {
                tb.Text = "";
                tb.Visibility = Visibility.Collapsed;
            }
        }

        // Collect non-empty lines below _renderedIndex + 1 (skipping blank LRC spacer lines)
        var belowLines = new List<string>(extraPairs);
        if (extraPairs > 0 && canPickFromLyrics)
        {
            for (int idx = _renderedIndex + 2; idx < _lyrics.Count && belowLines.Count < extraPairs; idx++)
            {
                string txt = PickContextLine(idx);
                if (!string.IsNullOrWhiteSpace(txt))
                    belowLines.Add(txt);
            }
        }
        for (int slot = 0; slot < MaxExtraContextLines; slot++)
        {
            var tb = _extraNextBlocks[slot];
            if (slot < belowLines.Count)
            {
                string txt = belowLines[slot];
                tb.Text = txt;
                tb.FlowDirection = IsRtlText(txt) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
                tb.Opacity = Math.Max(0.20, 0.42 - (slot + 1) * 0.05);
                tb.Visibility = Visibility.Visible;
            }
            else
            {
                tb.Text = "";
                tb.Visibility = Visibility.Collapsed;
            }
        }

        bool changed = _lyricCurrentRow.LineText != cur;
        bool lineAdvanced = _renderedIndex != _lastAnimatedIndex;
        bool isRtl = IsRtlText(cur);
        _lyricCurrentRow.LineText = cur;
        _lyricCurrentRow.Text.Text = cur;
        _lyricCurrentRow.Text.FlowDirection = isRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        _lyricCurrentRow.Text.HorizontalAlignment = isRtl ? HorizontalAlignment.Right : HorizontalAlignment.Left;

        if (showTranslatedRow)
        {
            bool trRtl = IsRtlText(curTrans);
            _lyricTranslatedRow.LineText = curTrans;
            _lyricTranslatedRow.Text.Text = curTrans;
            _lyricTranslatedRow.Text.FlowDirection = trRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            _lyricTranslatedRow.Text.HorizontalAlignment = trRtl ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            _lyricTranslatedRow.Visibility = Visibility.Visible;
        }
        else
        {
            _lyricTranslatedRow.LineText = "";
            _lyricTranslatedRow.Text.Text = "";
            _lyricTranslatedRow.Visibility = Visibility.Collapsed;
        }

        _lastLineDuration = duration;
        UpdateLyricMarquee(forceRestart: lineAdvanced);

        if (changed && lineAdvanced && App.Config?.lyricsAnimationStyle != "none")
        {
            RunIntro(_lyricCurrentRow, App.Config?.lyricsAnimationStyle ?? "fade", App.Config?.lyricsAnimationDuration ?? 250);
            if (showTranslatedRow)
                RunIntro(_lyricTranslatedRow, App.Config?.lyricsAnimationStyle ?? "fade", App.Config?.lyricsAnimationDuration ?? 250);
        }
    }

    private void UpdateLyricMarquee(bool forceRestart = false)
    {
        double containerW = _lyricsCol.ActualWidth > 10 ? _lyricsCol.ActualWidth : 150.0;
        UpdateRowMarquee(_lyricCurrentRow, containerW, _lyricsFontFamily, _lastLineDuration, forceRestart);
        if (_lyricTranslatedRow.Visibility == Visibility.Visible)
            UpdateRowMarquee(_lyricTranslatedRow, containerW, _lyricsFontFamily, _lastLineDuration, forceRestart);
    }

    private void UpdateRowMarquee(LineRow row, double containerW, FontFamily family, double lineDuration, bool forceRestart = false)
    {
        row.TargetWidth = containerW;
        // Measure the actual TextBlock (inherits Display formatting + FlowDirection) so
        // BuildScrollPlan and ArrangeOverride never disagree on natural width for RTL/complex scripts.
        row.Text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double ftW = MeasureTextWidth(row.LineText, row.Text.FontSize, row.Text.FontWeight, family);
        double natW = Math.Max(ftW, row.Text.DesiredSize.Width);
        if (natW > containerW + 0.5)
        {
            string famName = family?.Source ?? "Segoe UI";
            if (!forceRestart && row.IsScrollingFor(row.LineText, containerW, natW, lineDuration, row.Text.FontSize, row.Text.FontWeight, famName))
                return;
            row.StartForwardScroll(containerW, natW, lineDuration, famName);
            if (_isHovered) row.PauseScroll(true);
        }
        else
            row.StopHorizontalDrift();
    }

    private readonly Dictionary<(string text, double size, FontWeight weight, string family, double dpi, FlowDirection dir, TextFormattingMode fmt), double> _textWidthCache = new();

    private double MeasureTextWidth(string text, double fontSize, FontWeight weight, FontFamily family)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        string famName = family?.Source ?? "Segoe UI";
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        FlowDirection flowDir = IsRtlText(text) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        TextFormattingMode fmtMode = TextOptions.GetTextFormattingMode(this);
        var key = (text, fontSize, weight, famName, dpi, flowDir, fmtMode);
        if (_textWidthCache.TryGetValue(key, out double cached))
            return cached;

        if (_textWidthCache.Count > 256)
            _textWidthCache.Clear();

        var ft = new FormattedText(
            text,
            System.Globalization.CultureInfo.CurrentCulture,
            flowDir,
            new Typeface(family ?? new FontFamily("Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal),
            fontSize,
            Brushes.Black,
            new NumberSubstitution(),
            fmtMode,
            dpi);
        _textWidthCache[key] = ft.Width;
        return ft.Width;
    }

    private void RunIntro(LineRow row, string style, int durationMs)
    {
        var dur = TimeSpan.FromMilliseconds(Math.Max(50, durationMs));
        row.Text.BeginAnimation(OpacityProperty, new DoubleAnimation(
            style == "glow" ? 0.25 : 0, 1, dur) { EasingFunction = new QuadraticEase() });

        double fromY = style switch
        {
            "slide" => 6,
            "float" => 3,
            _ => 0,
        };
        if (fromY != 0)
        {
            var floatDur = TimeSpan.FromMilliseconds(dur.TotalMilliseconds * (style == "float" ? 1.15 : 1));
            row.IntroTransform.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(fromY, 0, floatDur) { EasingFunction = new CubicEase() });
        }

        if (style == "glow")
        {
            var c = App.Config;
            Color to = Colors.White;
            if (c?.useCustomLyricsColor == true)
                to = ParseBrush(c.lyricsTextColor, Brushes.White).Color;
            else if (c?.highlightCurrentLine != false)
                to = EnsureReadableOnDark(_accent);

            var glow = Color.FromArgb(0xFF,
                (byte)Math.Min(255, to.R * 1.3),
                (byte)Math.Min(255, to.G * 1.3),
                (byte)Math.Min(255, to.B * 1.3));
            var from = Color.FromArgb(0x80, glow.R, glow.G, glow.B);
            var brush = new SolidColorBrush(from);
            row.Text.Foreground = brush;
            brush.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation(from, to, TimeSpan.FromMilliseconds(dur.TotalMilliseconds * 1.3))
                { EasingFunction = new CubicEase() });
        }
    }

    private int GetCurrentLineIndex()
    {
        if (_lyrics == null || _lyrics.Count == 0) return -1;
        double pos = DemoMode ? 5.0 : MediaService.Instance.GetDaemonPosition();
        if (!DemoMode && !MediaService.Instance.Ready) return -1;
        int target = -1;
        for (int i = 0; i < _lyrics.Count; i++)
        {
            if (_lyrics[i].Time <= pos) target = i;
            else break;
        }
        return target;
    }

    public void UpdateCurrentLyricLine()
    {
        int idx = GetCurrentLineIndex();
        if (idx == _renderedIndex) return;
        _renderedIndex = idx;
        UpdateDisplay();
        _lastAnimatedIndex = _renderedIndex;
    }

    private static readonly IReadOnlyList<LyricLine> DemoLyrics = new List<LyricLine>
    {
        new(0, "Sample lyric line one"),
        new(4, "Current lyric line"),
        new(9, "Next lyric line, dimmer"),
        new(14, "Click a line to seek the track"),
        new(19, "Styled after your settings here"),
    };
}
