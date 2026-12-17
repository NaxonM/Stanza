using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Stanza.Models;
using Stanza.Services;
using Stanza.UI;
using Xunit;

namespace Stanza.Tests;

[Collection("LyricsService")]
public class ScrollRegressionTests
{
    private static Dispatcher? _staDispatcher;
    private static readonly object _staLock = new();

    private static void RunSta(Action action)
    {
        lock (_staLock)
        {
            if (_staDispatcher == null)
            {
                using var ready = new ManualResetEventSlim();
                var t = new Thread(() =>
                {
                    _staDispatcher = Dispatcher.CurrentDispatcher;
                    ready.Set();
                    Dispatcher.Run();
                });
                t.SetApartmentState(ApartmentState.STA);
                t.IsBackground = true;
                t.Start();
                ready.Wait();
            }
        }

        Exception? err = null;
        _staDispatcher!.Invoke(() =>
        {
            try { action(); }
            catch (Exception ex) { err = ex; }
        });
        if (err != null) throw new Exception("STA failed", err);
    }

    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void EnsureAppResources()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var res = app.Resources;
        if (!res.Contains("SliderFill")) res["SliderFill"] = new SliderFillConverter();
        if (!res.Contains("AccentFallback")) res["AccentFallback"] = new SolidColorBrush(Colors.DodgerBlue);
        if (!res.Contains("Fg")) res["Fg"] = new SolidColorBrush(Colors.White);
        if (!res.Contains("FlatButton")) res["FlatButton"] = new Style(typeof(Button));
        if (!res.Contains("FillIcon")) res["FillIcon"] = new Style(typeof(System.Windows.Shapes.Path));
        if (!res.Contains("StrokeIcon")) res["StrokeIcon"] = new Style(typeof(System.Windows.Shapes.Path));
        foreach (var iconKey in new[]
        {
            "IcPlay", "IcPause", "IcPrev", "IcNext", "IcShuffle",
            "IcRepeatAll", "IcRepeatOne", "IcRepeatOff",
            "IcVolumeBase", "IcVolLow", "IcVolMed", "IcVolHigh", "IcVolMute",
            "IcEdit", "IcPin", "IcCheck", "IcNote"
        })
        {
            if (!res.Contains(iconKey))
                res[iconKey] = Geometry.Parse("M0,0 L10,5 L0,10 Z");
        }
    }

    private static void EnsureSettingsResources()
    {
        EnsureAppResources();
        var res = Application.Current!.Resources;
        if (!res.Contains("AccentBrush")) res["AccentBrush"] = new SolidColorBrush(Colors.DodgerBlue);
        if (!res.Contains("AccentBlue")) res["AccentBlue"] = new SolidColorBrush(Colors.DodgerBlue);
        if (!res.Contains("FieldLabel")) res["FieldLabel"] = new Style(typeof(TextBlock));
        if (!res.Contains("HintText")) res["HintText"] = new Style(typeof(TextBlock));
        if (!res.Contains("HeaderLabel")) res["HeaderLabel"] = new Style(typeof(TextBlock));
        if (!res.Contains("RowTitle")) res["RowTitle"] = new Style(typeof(TextBlock));
        if (!res.Contains("RowDesc")) res["RowDesc"] = new Style(typeof(TextBlock));
        if (!res.Contains("SettingsCard")) res["SettingsCard"] = new Style(typeof(Border));
        if (!res.Contains("SettingsRow")) res["SettingsRow"] = new Style(typeof(Grid));
        if (!res.Contains("SettingsSlider")) res["SettingsSlider"] = new Style(typeof(Slider));
        if (!res.Contains("NumInput")) res["NumInput"] = new Style(typeof(TextBox));
        if (!res.Contains("Switch")) res["Switch"] = new Style(typeof(ToggleButton));
        if (!res.Contains("SegmentContainer")) res["SegmentContainer"] = new Style(typeof(Border));
        if (!res.Contains("SegmentButton")) res["SegmentButton"] = new Style(typeof(RadioButton));
        if (!res.Contains("LayoutCardButton")) res["LayoutCardButton"] = new Style(typeof(RadioButton));
        if (!res.Contains("NavItem")) res["NavItem"] = new Style(typeof(RadioButton));
    }

    [Fact]
    public void PopupWindow_OnConfigChanged_UpdatesLyricSettingsAndPreservesAutoScroll()
    {
        RunSta(() =>
        {
            EnsureAppResources();

            App.Config = new AppConfig
            {
                popupLyricsFontSize = 14,
                lyricsAnimationDuration = 200,
                popupWidth = 360,
                popupHeight = 500,
                aiTranslateEnabled = false,
            };

            var ls = LyricsService.Instance;
            var lyrics = new List<LyricLine>();
            for (int i = 0; i < 40; i++)
                lyrics.Add(new LyricLine(i * 4.0, $"Lyric line number {i} for testing popup auto scroll"));
            typeof(LyricsService).GetProperty(nameof(LyricsService.SyncedLyrics))!.SetValue(ls, lyrics);
            typeof(LyricsService).GetProperty(nameof(LyricsService.State))!.SetValue(ls, "synced");
            typeof(MediaService).GetProperty(nameof(MediaService.Ready))!.SetValue(MediaService.Instance, true);

            var popup = new PopupWindow { Left = -5000, Top = -5000 };
            popup.SetPinned(true);
            popup.Show();
            Pump(150);

            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var sv = (ScrollViewer)popup.FindName("lyricsScroll")!;
            var blocks = (List<TextBlock>)typeof(PopupWindow).GetField("_lyricBlocks", flags)!.GetValue(popup)!;
            var rows = (List<Border>)typeof(PopupWindow).GetField("_lyricRows", flags)!.GetValue(popup)!;
            var syncMethod = typeof(PopupWindow).GetMethod("SyncCurrentLyricLine", flags)!;
            var applyLive = typeof(PopupWindow).GetMethod("ApplyConfigLive", flags)!;
            var rebuild = typeof(PopupWindow).GetMethod("RebuildLyricsView", flags)!;

            // Scroll deep into the song (line 20)
            double targetTime = ls.SyncedLyrics[Math.Min(20, ls.SyncedLyrics.Count - 1)].Time + 0.5;
            syncMethod.Invoke(popup, new object[] { targetTime, true });
            Pump(450);
            double offsetBefore = sv.VerticalOffset;
            Assert.True(offsetBefore > 100, $"Expected scrolled offset > 100, got {offsetBefore}");

            var firstRowRef = rows[0];

            // Simulate updating lyric settings in SettingsWindow -> ApplyConfigLive
            App.Config.popupLyricsFontSize = 18;
            App.Config.lyricsAnimationDuration = 350;
            App.Config.highlightCurrentLine = false;
            applyLive.Invoke(popup, null);
            Pump(100);

            Assert.Same(firstRowRef, rows[0]); // in-place update without tearing down list
            Assert.True(sv.VerticalOffset > 100, $"Expected auto-scroll preserved after lyric config update, got {sv.VerticalOffset}");
            Assert.True(blocks[0].FontSize >= 15);

            // Simulate full RebuildLyricsView followed by snap sync (e.g. target equals prior DP value)
            double savedOffset = sv.VerticalOffset;
            SmoothScroll.SetOffset(sv, savedOffset);
            rebuild.Invoke(popup, null);
            syncMethod.Invoke(popup, new object[] { targetTime, false });
            Pump(150);
            Assert.True(sv.VerticalOffset > 100, $"Expected RebuildLyricsView + sync to restore scroll offset, got {sv.VerticalOffset}");

            // Advance to next line to verify auto-scroll still follows playback
            if (ls.SyncedLyrics.Count > 22)
            {
                double nextTime = ls.SyncedLyrics[22].Time + 0.5;
                double prevOffset = sv.VerticalOffset;
                syncMethod.Invoke(popup, new object[] { nextTime, true });
                Pump(550);
                Assert.True(sv.VerticalOffset > prevOffset, $"Expected next line to advance scroll beyond {prevOffset}, got {sv.VerticalOffset}");
            }

            // Verify Compact (collapsed) mode shrinks to 250px with teaser text and expands back cleanly
            popup.SetLyricsCollapsed(true, persist: false);
            Pump(150);
            Assert.True(popup.IsLyricsCollapsed);
            Assert.Equal(PopupWindow.CompactPopupHeight, popup.Height);
            var preview = (TextBlock)popup.FindName("compactLyricPreview")!;
            Assert.False(string.IsNullOrWhiteSpace(preview.Text));

            popup.SetLyricsCollapsed(false, persist: false);
            Pump(150);
            Assert.False(popup.IsLyricsCollapsed);
            Assert.Equal(PopupWindow.DefaultPopupHeight, popup.Height);
            Assert.True(sv.VerticalOffset > 100, $"Expected auto-scroll preserved after expand, got {sv.VerticalOffset}");

            // Verify independent translation text size scaling on sub-blocks
            var subBlocks = (List<TextBlock>)typeof(PopupWindow).GetField("_lyricSubBlocks", flags)!.GetValue(popup)!;
            Assert.NotEmpty(subBlocks);
            App.Config.popupTranslationFontSize = 20;
            applyLive.Invoke(popup, null);
            Pump(100);
            Assert.Equal(20, subBlocks[22].FontSize);
            Assert.True(subBlocks[20].FontSize < 20);

            // Verify integrated editor hides toolbar & viewport and restores cleanly on cancel
            var editorGrid = (Grid)popup.FindName("editor")!;
            var toolbarGrid = (Grid)popup.FindName("lyricsToolbar")!;
            var viewportGrid = (Grid)popup.FindName("lyricsViewport")!;
            typeof(PopupWindow).GetMethod("EditorOpen_Click", flags)!.Invoke(popup, new object[] { popup, new RoutedEventArgs() });
            Assert.Equal(Visibility.Visible, editorGrid.Visibility);
            Assert.Equal(Visibility.Collapsed, toolbarGrid.Visibility);
            Assert.Equal(Visibility.Collapsed, viewportGrid.Visibility);
            typeof(PopupWindow).GetMethod("EditorClose", flags)!.Invoke(popup, null);
            Assert.Equal(Visibility.Collapsed, editorGrid.Visibility);
            Assert.Equal(Visibility.Visible, toolbarGrid.Visibility);
            Assert.Equal(Visibility.Visible, viewportGrid.Visibility);

            popup.ForceClose();
        });
    }

    [Fact]
    public void ChipView_ApplyConfig_ContinuesMarqueeAndRespectsRtlAndHover()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            App.Config = new AppConfig
            {
                showTitle = false,
                showArtist = false,
                showLyrics = true,
                lyricsFontFamily = "Segoe UI",
                lyricsFontSize = 12,
                maxLyricsWidth = 200,
                compactLyricsContextLines = 0,
                chipMode = "taskbar",
            };

            var ls = LyricsService.Instance;
            var lyrics = new List<LyricLine>
            {
                new(0, "این یک خط شعر بسیار طولانی برای آزمایش حرکت خودکار در نوار وظیفه است"),
                new(99999, "کوتاه"),
            };
            typeof(LyricsService).GetProperty(nameof(LyricsService.SyncedLyrics))!.SetValue(ls, lyrics);
            typeof(LyricsService).GetProperty(nameof(LyricsService.State))!.SetValue(ls, "synced");
            typeof(MediaService).GetProperty(nameof(MediaService.Ready))!.SetValue(MediaService.Instance, true);

            var chip = new ChipView { DemoMode = false };
            var host = new Window
            {
                Width = 260, Height = 40,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -5000, Top = -5000, Content = chip
            };
            host.Show();
            chip.SetTaskbarConstraints(true, 40, refreshDisplay: false);
            chip.ApplyConfig();
            Pump(150);

            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var row = typeof(ChipView).GetField("_lyricCurrentRow", flags)!.GetValue(chip)!;
            var tb = (TextBlock)row.GetType().GetField("Text")!.GetValue(row)!;
            var drift = (TranslateTransform)row.GetType().GetField("_driftX", flags)!.GetValue(row)!;

            Assert.Equal(FlowDirection.RightToLeft, tb.FlowDirection);
            Assert.Equal(HorizontalAlignment.Right, tb.HorizontalAlignment);

            // Update lyric settings via ApplyConfig while long line is active
            App.Config.lyricsFontSize = 14;
            App.Config.maxLyricsWidth = 220;
            chip.ApplyConfig();
            host.Width = chip.Width;
            Pump(100);
            double xStart = drift.X;
            Pump(2700);
            double xScrolled = drift.X;
            Assert.True(xScrolled > xStart + 1.0, $"Expected RTL marquee to scroll rightward after ApplyConfig ({xStart:F2} -> {xScrolled:F2})");

            // Hover pause should stay paused across ApplyConfig
            chip.SetHover(true);
            chip.ApplyConfig();
            Pump(100);
            double xHovered1 = drift.X;
            Pump(500);
            double xHovered2 = drift.X;
            Assert.Equal(xHovered1, xHovered2, precision: 2);

            host.Close();
        });
    }

    [Fact]
    public void ChipView_RtlDisplayWidthExceedingContainer_AlignsHeadFlushWithoutClippingFirstWord()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            App.Config = new AppConfig
            {
                showTitle = false,
                showArtist = false,
                showLyrics = true,
                showAlbumCover = true,
                lyricsFontFamily = "Segoe UI",
                lyricsFontSize = 12,
                maxLyricsWidth = 170,
                compactLyricsContextLines = 0,
                chipMode = "taskbar",
            };

            var ls = LyricsService.Instance;
            var lyrics = new List<LyricLine>
            {
                new(0, "پایانش زود می‌رسد، مایه امید می‌شود،"),
                new(99999, "کوتاه"),
            };
            typeof(LyricsService).GetProperty(nameof(LyricsService.SyncedLyrics))!.SetValue(ls, lyrics);
            typeof(LyricsService).GetProperty(nameof(LyricsService.State))!.SetValue(ls, "synced");
            typeof(MediaService).GetProperty(nameof(MediaService.Ready))!.SetValue(MediaService.Instance, true);

            var chip = new ChipView { DemoMode = false };
            var host = new Window
            {
                Width = 260, Height = 40,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -5000, Top = -5000, Content = chip
            };
            TextOptions.SetTextFormattingMode(host, TextFormattingMode.Display);
            host.Show();
            chip.SetTaskbarConstraints(true, 40, refreshDisplay: false);
            chip.ApplyConfig();
            host.Width = chip.Width;
            Pump(150);

            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var row = (FrameworkElement)typeof(ChipView).GetField("_lyricCurrentRow", flags)!.GetValue(chip)!;
            var tb = (TextBlock)row.GetType().GetField("Text")!.GetValue(row)!;
            var drift = (TranslateTransform)row.GetType().GetField("_driftX", flags)!.GetValue(row)!;

            // Under Display formatting, this Persian line (~205px) overflows a ~198px lyrics column
            // even though LTR Ideal FormattedText was ~195px. HeadX must be negative so the first
            // word on the right aligns flush with containerW rather than clipping.
            Assert.True(tb.DesiredSize.Width > row.ActualWidth, $"Expected TextBlock ({tb.DesiredSize.Width:F2}) > Row ({row.ActualWidth:F2})");
            Assert.True(drift.X < 0, $"Expected negative HeadX to align RTL start flush right, got {drift.X:F2}");
            Assert.True(tb.DesiredSize.Width + drift.X <= row.ActualWidth + 0.5,
                $"RTL right edge ({tb.DesiredSize.Width + drift.X:F2}) must not exceed row width ({row.ActualWidth:F2})");

            host.Close();
        });
    }

    [Fact]
    public void PopupWindow_ScrollCurrentLine_DoesNotSpinWhenEditorIsOpen()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            App.Config = new AppConfig { popupWidth = 380, popupHeight = 560 };

            var ls = LyricsService.Instance;
            var lyrics = new List<LyricLine>();
            for (int i = 0; i < 20; i++)
                lyrics.Add(new LyricLine(i * 3.0, $"Line {i}"));
            typeof(LyricsService).GetProperty(nameof(LyricsService.SyncedLyrics))!.SetValue(ls, lyrics);
            typeof(LyricsService).GetProperty(nameof(LyricsService.State))!.SetValue(ls, "synced");
            typeof(MediaService).GetProperty(nameof(MediaService.Ready))!.SetValue(MediaService.Instance, true);

            var popup = new PopupWindow { Left = -5000, Top = -5000 };
            popup.SetPinned(true);
            popup.Show();
            Pump(100);

            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var sv = (ScrollViewer)popup.FindName("lyricsScroll")!;
            typeof(PopupWindow).GetMethod("EditorOpen_Click", flags)!.Invoke(popup, new object[] { popup, new RoutedEventArgs() });
            Assert.False(sv.IsVisible);

            // RebuildLyricsView + SyncCurrentLyricLine while editor is open must NOT spin DispatcherPriority.Loaded
            typeof(PopupWindow).GetMethod("RebuildLyricsView", flags)!.Invoke(popup, null);
            typeof(PopupWindow).GetMethod("SyncCurrentLyricLine", flags)!.Invoke(popup, new object[] { 15.0, false });

            bool backgroundRan = false;
            popup.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => backgroundRan = true);
            Pump(120);
            Assert.True(backgroundRan, "Lower-priority background work must run without Loaded-priority starvation");

            popup.ForceClose();
        });
    }

    [Fact]
    public void PopupWindow_LangPopover_WrapsInScrollViewerAndClampsMaxHeight()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            App.Config = new AppConfig { popupWidth = 380, popupHeight = 380 };
            typeof(MediaService).GetProperty(nameof(MediaService.Ready))!.SetValue(MediaService.Instance, true);

            var popup = new PopupWindow { Left = -5000, Top = -5000, Width = 380, Height = 380 };
            popup.SetPinned(true);
            popup.Show();
            Pump(120);

            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(PopupWindow).GetMethod("LangChip_Click", flags)!.Invoke(popup, new object[] { popup, new RoutedEventArgs() });
            Pump(60);

            var langPopover = (Border)popup.FindName("langPopover")!;
            var langListPanel = (StackPanel)popup.FindName("langListPanel")!;
            var popupBg = (Border)popup.FindName("popupBg")!;

            Assert.Equal(Visibility.Visible, langPopover.Visibility);
            var sv = Assert.IsType<ScrollViewer>(langListPanel.Parent);
            Assert.Equal(ScrollBarVisibility.Auto, sv.VerticalScrollBarVisibility);
            Assert.False(double.IsPositiveInfinity(langPopover.MaxHeight));
            Assert.InRange(langPopover.MaxHeight, 120, popupBg.ActualHeight);

            popup.ForceClose();
        });
    }

    [Fact]
    public void PopupWindow_FontPopover_MeasuresWidthOnFirstOpen_And_OnLyricsSkipsRemoveMineWhileEditing()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            App.Config = new AppConfig { popupWidth = 380, popupHeight = 560 };

            var ls = LyricsService.Instance;
            typeof(LyricsService).GetProperty(nameof(LyricsService.State))!.SetValue(ls, "none");
            typeof(MediaService).GetProperty(nameof(MediaService.Ready))!.SetValue(MediaService.Instance, true);

            var popup = new PopupWindow { Left = -5000, Top = -5000 };
            popup.SetPinned(true);
            popup.Show();
            Pump(100);

            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(PopupWindow).GetMethod("FontMenu_Click", flags)!.Invoke(popup, new object[] { popup, new RoutedEventArgs() });
            Pump(60);

            var fontPopover = (Border)popup.FindName("fontPopover")!;
            Assert.Equal(Visibility.Visible, fontPopover.Visibility);
            Assert.True(fontPopover.DesiredSize.Width > 180, $"Expected measured fontPopover width > 180, got {fontPopover.DesiredSize.Width}");

            // Open editor and keep btnRemoveMine Visible; OnLyrics HasUserLyrics change must not collapse it
            typeof(PopupWindow).GetMethod("EditorOpen_Click", flags)!.Invoke(popup, new object[] { popup, new RoutedEventArgs() });
            var btnRemoveMine = (Button)popup.FindName("btnRemoveMine")!;
            btnRemoveMine.Visibility = Visibility.Visible;

            typeof(PopupWindow).GetMethod("OnLyrics", flags)!.Invoke(
                popup,
                new object[] { ls, new PropertyChangedEventArgs(nameof(LyricsService.HasUserLyrics)) });
            Pump(40);
            Assert.Equal(Visibility.Visible, btnRemoveMine.Visibility);

            popup.ForceClose();
        });
    }

    [Fact]
    public void PopupWindow_ClampPopupSize_ResolvesWidthAndHeightIndependently()
    {
        var (wOnly, hFallback) = PopupWindow.ClampPopupSize(450, null, 1900, 1000);
        Assert.Equal(450, wOnly);
        Assert.Equal(PopupWindow.DefaultPopupHeight, hFallback);

        var (wFallback, hOnly) = PopupWindow.ClampPopupSize(null, 620, 1900, 1000);
        Assert.Equal(PopupWindow.DefaultPopupWidth, wFallback);
        Assert.Equal(620, hOnly);

        var (wLegacy, hLegacy) = PopupWindow.ClampPopupSize(360, 500, 1900, 1000);
        Assert.Equal(PopupWindow.DefaultPopupWidth, wLegacy);
        Assert.Equal(PopupWindow.DefaultPopupHeight, hLegacy);
    }

    [Fact]
    public void PopupWindow_SeekGating_DragReset_TemplateAndCollapseMargin_WorkCorrectly()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            App.Config = new AppConfig { popupWidth = 380, popupHeight = 400 };
            var m = MediaService.Instance;
            typeof(MediaService).GetProperty(nameof(MediaService.Ready))!.SetValue(m, true);
            typeof(MediaService).GetProperty(nameof(MediaService.Length))!.SetValue(m, 180.0);
            typeof(MediaService).GetProperty(nameof(MediaService.CanSeek))!.SetValue(m, false);

            var popup = new PopupWindow { Left = -5000, Top = -5000 };
            var flags = BindingFlags.NonPublic | BindingFlags.Instance;

            // Template applied prior to Show()
            typeof(PopupWindow).GetMethod("ApplyAccentBrushes", flags)!.Invoke(popup, null);
            typeof(PopupWindow).GetMethod("RefreshTransport", flags)!.Invoke(popup, null);
            var btnPlay = (Button)popup.FindName("btnPlay")!;
            Assert.NotNull(btnPlay.Template?.FindName("circle", btnPlay));
            Assert.NotNull(btnPlay.Template?.FindName("glyph", btnPlay));

            popup.SetPinned(true);
            popup.Show();
            Pump(100);

            var seekSlider = (Slider)popup.FindName("seekSlider")!;
            var timeTotal = (TextBlock)popup.FindName("timeTotal")!;
            Assert.True(seekSlider.Focusable);

            // SMTC Seek Gating: CanSeek == false disables slider while preserving duration readout
            typeof(PopupWindow).GetMethod("RefreshSeek", flags)!.Invoke(popup, null);
            Assert.False(seekSlider.IsEnabled);
            Assert.Equal(180.0, seekSlider.Maximum);
            Assert.NotEqual("-0:00", timeTotal.Text);

            // Turning CanSeek == true via OnMedia enables slider
            typeof(MediaService).GetProperty(nameof(MediaService.CanSeek))!.SetValue(m, true);
            typeof(PopupWindow).GetMethod("OnMedia", flags)!.Invoke(popup, new object[] { m, new PropertyChangedEventArgs("CanSeek") });
            Pump(40);
            Assert.True(seekSlider.IsEnabled);

            // Post-seek TickRefresh guard prevents immediate snap-back to 0
            typeof(PopupWindow).GetMethod("PerformSeek", flags)!.Invoke(popup, new object[] { 90.0 });
            typeof(PopupWindow).GetMethod("TickRefresh", flags)!.Invoke(popup, null);
            Assert.Equal(90.0, seekSlider.Value);

            // Clearing _seekDragging / _volumeDragging on LostMouseCapture
            typeof(PopupWindow).GetField("_seekDragging", flags)!.SetValue(popup, true);
            typeof(PopupWindow).GetField("_volumeDragging", flags)!.SetValue(popup, true);
            seekSlider.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent });
            var volumeSlider = (Slider)popup.FindName("volumeSlider")!;
            volumeSlider.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent });
            Assert.False((bool)typeof(PopupWindow).GetField("_seekDragging", flags)!.GetValue(popup)!);
            Assert.False((bool)typeof(PopupWindow).GetField("_volumeDragging", flags)!.GetValue(popup)!);

            // Collapse from compact height (400px -> headerGrid.Margin bottom 8) resets headerGrid.Margin to 12
            popup.Height = 400;
            Pump(60);
            var headerGrid = (Grid)popup.FindName("headerGrid")!;
            Assert.Equal(8.0, headerGrid.Margin.Bottom);
            popup.SetLyricsCollapsed(true, persist: false);
            Pump(60);
            Assert.Equal(12.0, headerGrid.Margin.Bottom);

            popup.ForceClose();
        });
    }

    [Fact]
    public void SettingsWindow_NumericSync_ConditionalSlider_LiveSync_And_ShortcutValidation()
    {
        RunSta(() =>
        {
            EnsureSettingsResources();
            App.Config = new AppConfig
            {
                showAlbumCover = true,
                showArtist = true,
                aiTranslateTargetLang = "English",
                volumeStep = 2,
                titleFontSize = 14,
            };

            var win = new SettingsWindow { Left = -5000, Top = -5000 };
            var flags = BindingFlags.NonPublic | BindingFlags.Instance;

            try
            {
                var volumeStepSlider2 = (Slider)win.FindName("volumeStepSlider2")!;
                var volumeStepSlider = (Slider)win.FindName("volumeStepSlider")!;
                var volumeStepBox = (TextBox)win.FindName("volumeStep")!;
                var volumeStepBox2 = (TextBox)win.FindName("volumeStep2")!;

                // Slider2 -> volumeStep + volumeStep2 + volumeStepSlider + App.Config
                volumeStepSlider2.Value = 7;
                Assert.Equal("7", volumeStepBox2.Text);
                Assert.Equal("7", volumeStepBox.Text);
                Assert.Equal(7.0, volumeStepSlider.Value);
                Assert.Equal(7.0, App.Config.volumeStep);

                // Typing into volumeStep2 -> updates volumeStep + sliders + App.Config
                volumeStepBox2.Text = "5";
                Assert.Equal("5", volumeStepBox.Text);
                Assert.Equal(5.0, volumeStepSlider.Value);
                Assert.Equal(5.0, volumeStepSlider2.Value);
                Assert.Equal(5.0, App.Config.volumeStep);

                // Numeric TextBox <-> Slider sync & LostKeyboardFocus normalization
                var titleFontSize = (TextBox)win.FindName("titleFontSize")!;
                var titleFontSizeSlider = (Slider)win.FindName("titleFontSizeSlider")!;
                titleFontSize.Text = "22";
                Assert.Equal(22.0, titleFontSizeSlider.Value);
                Assert.Equal(22, App.Config.titleFontSize);

                // Mid-edit empty text does NOT clobber App.Config with default (14)
                titleFontSize.Text = "";
                Assert.Equal(22, App.Config.titleFontSize);

                // Out-of-range clamps on LostKeyboardFocus normalization
                titleFontSize.Text = "9999";
                Assert.Equal(72, App.Config.titleFontSize);
                titleFontSize.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, null, null)
                {
                    RoutedEvent = Keyboard.LostKeyboardFocusEvent
                });
                Assert.Equal("72", titleFontSize.Text);
                Assert.True(SettingsWindow.IsAllowedNumericText("12", isDouble: false));
                Assert.False(SettingsWindow.IsAllowedNumericText("abc", isDouble: false));
                Assert.True(SettingsWindow.IsAllowedNumericText("2.5", isDouble: true));
                Assert.False(SettingsWindow.IsAllowedNumericText("2.5.1", isDouble: true));

                // albumCoverSizeSlider disables & dims when showAlbumCover is unchecked
                var showAlbumCover = (ToggleButton)win.FindName("showAlbumCover")!;
                var albumCoverSize = (TextBox)win.FindName("albumCoverSize")!;
                var albumCoverSizeSlider = (Slider)win.FindName("albumCoverSizeSlider")!;
                showAlbumCover.IsChecked = false;
                Assert.False(albumCoverSize.IsEnabled);
                Assert.False(albumCoverSizeSlider.IsEnabled);
                Assert.Equal(0.45, albumCoverSizeSlider.Opacity);

                // OnConfigChangedLive syncs aiTargetLang, showAlbumCover, showArtist, and lyricsFontSize
                App.Config.aiTranslateTargetLang = "Japanese";
                App.Config.showAlbumCover = true;
                App.Config.showArtist = false;
                App.Config.clickThrough = true;
                App.Config.chipMode = "taskbar";
                App.Config.lyricsFontSize = 18;
                App.Config.floatingPanelWidth = 340;
                typeof(SettingsWindow).GetMethod("OnConfigChangedLive", flags)!.Invoke(win, null);
                var aiTargetLang = (ComboBox)win.FindName("aiTargetLang")!;
                var showArtist = (ToggleButton)win.FindName("showArtist")!;
                var clickThrough = (ToggleButton)win.FindName("clickThrough")!;
                var modeTaskbar = (RadioButton)win.FindName("modeTaskbar")!;
                var lyricsFontSizeBox = (TextBox)win.FindName("lyricsFontSize")!;
                var lyricsFontSizeSlider = (Slider)win.FindName("lyricsFontSizeSlider")!;
                Assert.Equal("Japanese", aiTargetLang.Text);
                Assert.True(showAlbumCover.IsChecked);
                Assert.False(showArtist.IsChecked);
                Assert.True(clickThrough.IsChecked);
                Assert.True(modeTaskbar.IsChecked);
                Assert.Equal("18", lyricsFontSizeBox.Text);
                Assert.Equal(18.0, lyricsFontSizeSlider.Value);

                // Editing another field must NOT clobber external toggle or font changes
                var showTitle = (ToggleButton)win.FindName("showTitle")!;
                showTitle.IsChecked = false;
                Assert.True(App.Config.clickThrough);
                Assert.Equal("taskbar", App.Config.chipMode);
                Assert.Equal(18, App.Config.lyricsFontSize);

                // Changing maxPanelWidth clears hover-resized floatingPanelWidth override
                var maxPanelWidth = (TextBox)win.FindName("maxPanelWidth")!;
                maxPanelWidth.Text = "240";
                Assert.Equal(240, App.Config.maxPanelWidth);
                Assert.Null(App.Config.floatingPanelWidth);

                // RaiseShortcut validation helper & Escape status clearing
                Assert.False(SettingsWindow.TryFormatCapturedShortcut(Key.ImeProcessed, Key.None, ModifierKeys.None, out _, out _, out bool imeIgnored));
                Assert.True(imeIgnored);
                Assert.False(SettingsWindow.TryFormatCapturedShortcut(Key.DeadCharProcessed, Key.None, ModifierKeys.None, out _, out _, out bool deadIgnored));
                Assert.True(deadIgnored);
                Assert.False(SettingsWindow.TryFormatCapturedShortcut(Key.A, Key.None, ModifierKeys.None, out _, out _, out bool bareIgnored));
                Assert.False(bareIgnored);
                Assert.True(SettingsWindow.TryFormatCapturedShortcut(Key.K, Key.None, ModifierKeys.Control | ModifierKeys.Alt, out string combo, out _, out _));
                Assert.Equal("Ctrl+Alt+K", combo);
                Assert.False(SettingsWindow.TryFormatCapturedShortcut(Key.Escape, Key.None, ModifierKeys.None, out _, out bool escClear, out bool escIgnored));
                Assert.False(escClear);
                Assert.True(escIgnored);
                Assert.False(SettingsWindow.TryFormatCapturedShortcut(Key.Tab, Key.None, ModifierKeys.Shift, out _, out _, out bool shiftTabIgnored));
                Assert.True(shiftTabIgnored);
                Assert.True(SettingsWindow.TryFormatCapturedShortcut(Key.Delete, Key.None, ModifierKeys.None, out _, out bool isClear, out _));
                Assert.True(isClear);
            }
            finally
            {
                var saveDebounce = (DispatcherTimer)typeof(SettingsWindow).GetField("_saveDebounce", flags)!.GetValue(win)!;
                saveDebounce.Stop();
                typeof(SettingsWindow).GetField("_dirty", flags)!.SetValue(win, false);
                App.Config = null!;
                win.Close();
                Assert.True((bool)typeof(SettingsWindow).GetField("_closed", flags)!.GetValue(win)!);
            }
        });
    }

    [Fact]
    public void DarkColorDialog_DragSourceCheck_And_InvalidHexDisablesApply()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            Assert.False(DarkColorDialog.ShouldDragFromSource(new TextBox()));
            Assert.False(DarkColorDialog.ShouldDragFromSource(new Button()));
            Assert.True(DarkColorDialog.ShouldDragFromSource(new Border()));
            Assert.True(DarkColorDialog.ShouldDragFromSource(new StackPanel()));
            Assert.True(DarkColorDialog.ShouldDragFromSource(new TextBlock()));

            var dlg = DarkColorDialog.CreateDialog(null, "#1DB954", out _, out var getHex);
            var card = (Border)dlg.Content;
            var root = (StackPanel)card.Child;
            var topRow = (StackPanel)root.Children[1];
            var hexBox = (TextBox)topRow.Children[1];
            var actions = (StackPanel)root.Children[3];
            var btnApply = (Button)actions.Children[1];

            Assert.True(btnApply.IsEnabled);
            hexBox.Text = "#FFF";
            Assert.False(btnApply.IsEnabled);
            Assert.NotEqual(DependencyProperty.UnsetValue, hexBox.ReadLocalValue(Control.BorderBrushProperty));

            hexBox.Text = "#4C8DFF";
            Assert.True(btnApply.IsEnabled);
            Assert.Equal("#4C8DFF", getHex());

            dlg.Close();
        });
    }
}
