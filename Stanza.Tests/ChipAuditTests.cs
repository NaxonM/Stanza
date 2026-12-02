using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Stanza.Models;
using Stanza.Services;
using Stanza.UI;
using Xunit;

namespace Stanza.Tests;

[Collection("LyricsService")]
public class ChipAuditTests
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
        foreach (var iconKey in new[] { "IcPlay", "IcPause", "IcPrev", "IcNext", "IcNote" })
        {
            if (!res.Contains(iconKey))
                res[iconKey] = Geometry.Parse("M0,0 L10,5 L0,10 Z");
        }
    }

    [Fact]
    public void AlbumArtBox_SizeChanged_ClipsInnerGridToCornerRadius()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            var box = new AlbumArtBox
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
            };
            var host = new Window
            {
                Width = 100, Height = 100,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -5000, Top = -5000, Content = box,
            };
            host.Show();
            Pump(100);

            var inner = (Grid)typeof(AlbumArtBox)
                .GetField("_innerGrid", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(box)!;

            var clip = Assert.IsType<RectangleGeometry>(inner.Clip);
            Assert.Equal(8, clip.RadiusX);
            Assert.Equal(8, clip.RadiusY);
            Assert.True(clip.Rect.Width > 30);
            Assert.True(clip.Rect.Height > 30);

            host.Close();
        });
    }

    [Fact]
    public void MarqueeText_LtrOverflow_AnimatesBothCopies()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            var marquee = new MarqueeText
            {
                Width = 120,
                FontSize = 13,
                Text = "This is a very long English track title that overflows the 120px marquee container",
            };
            var host = new Window
            {
                Width = 160, Height = 50,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -5000, Top = -5000, Content = marquee,
            };
            host.Show();
            Pump(80);

            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var ta = (TranslateTransform)typeof(MarqueeText).GetField("_ta", flags)!.GetValue(marquee)!;
            var tb = (TranslateTransform)typeof(MarqueeText).GetField("_tb", flags)!.GetValue(marquee)!;
            var b = (TextBlock)typeof(MarqueeText).GetField("_b", flags)!.GetValue(marquee)!;
            var clockA = (AnimationClock?)typeof(MarqueeText).GetField("_clock", flags)!.GetValue(marquee);
            var clockB = (AnimationClock?)typeof(MarqueeText).GetField("_clockB", flags)!.GetValue(marquee);

            Assert.Equal(Visibility.Visible, b.Visibility);
            Assert.NotNull(clockA);
            Assert.NotNull(clockB);

            Pump(400);
            Assert.True(ta.X < -1.0, $"Expected _ta.X < -1 after drift, got {ta.X:F2}");
            Assert.True(tb.X > 10.0, $"Expected _tb.X > 10 during first pass, got {tb.X:F2}");
            Assert.True(tb.X < b.DesiredSize.Width + marquee.Gap, $"Expected _tb.X to advance from +travel, got {tb.X:F2}");

            host.Close();
        });
    }

    [Fact]
    public void MarqueeText_PausedDuringTextChange_ResumesWhenUnpaused()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            var marquee = new MarqueeText
            {
                Width = 120,
                FontSize = 13,
                Paused = true,
                Text = "Short",
            };
            var host = new Window
            {
                Width = 160, Height = 50,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -5000, Top = -5000, Content = marquee,
            };
            host.Show();
            Pump(60);

            marquee.Text = "A very long track title set while the marquee was already paused";
            Pump(250);

            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var ta = (TranslateTransform)typeof(MarqueeText).GetField("_ta", flags)!.GetValue(marquee)!;
            var clockA = (AnimationClock?)typeof(MarqueeText).GetField("_clock", flags)!.GetValue(marquee);
            var clockB = (AnimationClock?)typeof(MarqueeText).GetField("_clockB", flags)!.GetValue(marquee);

            Assert.NotNull(clockA);
            Assert.NotNull(clockB);
            Assert.Equal(0.0, ta.X, precision: 2);

            marquee.Paused = false;
            Pump(350);
            Assert.True(ta.X < -1.0, $"Expected scrolling to resume after unpause, got {ta.X:F2}");

            host.Close();
        });
    }

    [Fact]
    public void MarqueeText_RtlOverflow_SetsRtlFlowDirectionAndScrollsRight()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            var marquee = new MarqueeText
            {
                Width = 120,
                FontSize = 13,
                Text = "اون شب خیلی حمیدو حلال کنه برای تمام روزهای سخت گذشته",
            };
            var host = new Window
            {
                Width = 160, Height = 50,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -5000, Top = -5000, Content = marquee,
            };
            host.Show();
            Pump(80);

            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var a = (TextBlock)typeof(MarqueeText).GetField("_a", flags)!.GetValue(marquee)!;
            var b = (TextBlock)typeof(MarqueeText).GetField("_b", flags)!.GetValue(marquee)!;
            var ta = (TranslateTransform)typeof(MarqueeText).GetField("_ta", flags)!.GetValue(marquee)!;
            var tb = (TranslateTransform)typeof(MarqueeText).GetField("_tb", flags)!.GetValue(marquee)!;

            Assert.Equal(FlowDirection.RightToLeft, a.FlowDirection);
            Assert.Equal(FlowDirection.RightToLeft, b.FlowDirection);

            Pump(350);
            Assert.True(ta.X > 1.0, $"Expected RTL _ta.X > 1, got {ta.X:F2}");
            Assert.True(tb.X < -10.0, $"Expected RTL _tb.X < -10, got {tb.X:F2}");

            host.Close();
        });
    }

    [Fact]
    public void ChipView_LyricTick_DoesNotResetTitleOrArtistMarquee()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            App.Config = new AppConfig
            {
                showTitle = true,
                showArtist = true,
                showLyrics = true,
                showAlbumCover = true,
                compactLyricsContextLines = 0,
                maxPanelWidth = 140,
                maxLyricsWidth = 150,
            };

            var m = MediaService.Instance;
            typeof(MediaService).GetProperty(nameof(MediaService.Ready))!.SetValue(m, true);
            typeof(MediaService).GetProperty(nameof(MediaService.Track))!.SetValue(m, "An Extraordinarily Long Track Title That Definitely Overflows");
            typeof(MediaService).GetProperty(nameof(MediaService.Artist))!.SetValue(m, "An Extraordinarily Long Artist Name That Overflows Too");
            typeof(MediaService).GetProperty(nameof(MediaService.Album))!.SetValue(m, "");

            var ls = LyricsService.Instance;
            var lyrics = new List<LyricLine>
            {
                new(0, "Line one"),
                new(1, "Line two"),
                new(99999, "Line three"),
            };
            typeof(LyricsService).GetProperty(nameof(LyricsService.SyncedLyrics))!.SetValue(ls, lyrics);
            typeof(LyricsService).GetProperty(nameof(LyricsService.State))!.SetValue(ls, "synced");

            var chip = new ChipView { DemoMode = false };
            var host = new Window
            {
                Width = 360, Height = 48,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -5000, Top = -5000, Content = chip,
            };
            host.Show();
            chip.ApplyConfig();
            host.Width = chip.Width;
            Pump(150);

            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var titleRow = typeof(ChipView).GetField("_titleRow", flags)!.GetValue(chip)!;
            var clockBefore = titleRow.GetType().GetField("_scrollClock", flags)!.GetValue(titleRow);
            Assert.NotNull(clockBefore);

            // Trigger a lyric line transition via renderedIndex mismatch
            typeof(ChipView).GetField("_renderedIndex", flags)!.SetValue(chip, 1);
            chip.UpdateCurrentLyricLine();
            Pump(60);

            var clockAfter = titleRow.GetType().GetField("_scrollClock", flags)!.GetValue(titleRow);
            Assert.Same(clockBefore, clockAfter);

            host.Close();
        });
    }

    [Fact]
    public void ChipView_VolumeHud_RetriggerDuringEarlyFadeOut_RemainsVisible()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            App.Config = new AppConfig();
            var chip = new ChipView { DemoMode = true };
            var host = new Window
            {
                Width = 344, Height = 48,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -5000, Top = -5000, Content = chip,
            };
            host.Show();
            Pump(80);

            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var volumeHud = (Grid)typeof(ChipView).GetField("_volumeHud", flags)!.GetValue(chip)!;
            var hideMethod = typeof(ChipView).GetMethod("HideVolumeHud", flags)!;

            chip.ShowVolumeHud(0.5);
            Pump(200);
            Assert.Equal(Visibility.Visible, volumeHud.Visibility);

            // Begin fade-out while opacity is still high, then immediately re-trigger ShowVolumeHud
            hideMethod.Invoke(chip, null);
            Pump(20);
            chip.ShowVolumeHud(0.6);

            // Wait past the original 200ms fade-out duration
            Pump(300);
            Assert.Equal(Visibility.Visible, volumeHud.Visibility);
            Assert.True((bool)typeof(ChipView).GetField("_volumeHudShowing", flags)!.GetValue(chip)!);

            host.Close();
        });
    }

    [Fact]
    public void ChipView_TaskbarMode_AlignsArtCapAndPreventsSmallTaskbarClipping()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            App.Config = new AppConfig
            {
                chipMode = "taskbar",
                albumCoverSize = 40,
                compactLyricsContextLines = 1,
                showTitle = true,
                showArtist = true,
                showLyrics = true,
            };

            var chip = new ChipView { DemoMode = true };
            var host = new Window
            {
                Width = 344, Height = 32,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -5000, Top = -5000, Content = chip,
            };
            host.Show();
            chip.SetTaskbarConstraints(true, 32, refreshDisplay: false);
            chip.ApplyConfig();
            Pump(80);

            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var art = (AlbumArtBox)typeof(ChipView).GetField("_art", flags)!.GetValue(chip)!;
            Assert.Equal(28, art.Height); // targetHeight - 4

            // Small taskbar (28px): title font height fits within SlotHeight without clipping
            chip.SetTaskbarConstraints(true, 28, refreshDisplay: false);
            chip.ApplyConfig();
            Pump(80);

            var titleRow = (FrameworkElement)typeof(ChipView).GetField("_titleRow", flags)!.GetValue(chip)!;
            var titleSlot = (double)titleRow.GetType().GetField("SlotHeight")!.GetValue(titleRow)!;
            var titleTb = (TextBlock)titleRow.GetType().GetField("Text")!.GetValue(titleRow)!;
            Assert.True(titleTb.DesiredSize.Height <= titleSlot + 0.5,
                $"Title text height ({titleTb.DesiredSize.Height:F2}) exceeded SlotHeight ({titleSlot:F2})");

            host.Close();
        });
    }

    [Fact]
    public void ChipWindow_ComputeEmbedClientRect_ConvertsToShellClientPhysicalCoords()
    {
        // Primary 150% DPI taskbar at bottom of 3840x2160 monitor (y=2088..2160)
        var bar = new Rect(0, 2088, 3840, 72);
        var (xPx, yPx, wPx, hPx) = ChipWindow.ComputeEmbedClientRect(
            xDip: 1000, taskbarRect: bar, scale: 1.5, chipDipW: 344, targetH: 40);

        Assert.Equal(1500, xPx); // 1000 * 1.5 - 0
        Assert.Equal(6, yPx);    // (72 - 60) / 2
        Assert.Equal(516, wPx);  // 344 * 1.5
        Assert.Equal(60, hPx);   // 40 * 1.5
    }

    [Fact]
    public void ChipWindow_IsRectCoveringBounds_SupportsSecondaryMonitors()
    {
        var rightSecondary = new System.Drawing.Rectangle(1920, 0, 1920, 1080);
        var leftSecondary = new System.Drawing.Rectangle(-1920, 0, 1920, 1080);

        Assert.True(ChipWindow.IsRectCoveringBounds(1920, 0, 3840, 1080, rightSecondary));
        Assert.True(ChipWindow.IsRectCoveringBounds(-1920, 0, 0, 1080, leftSecondary));
        Assert.False(ChipWindow.IsRectCoveringBounds(2000, 50, 3000, 900, rightSecondary));
    }

    [Fact]
    public void ChipWindow_ForceClose_CleansTimersAndHooks()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            App.Config = new AppConfig { chipMode = "floating" };
            var win = new ChipWindow
            {
                Left = -5000,
                Top = -5000,
                ShowInTaskbar = false,
            };
            win.Show();
            Pump(120);

            win.ForceClose();
            Pump(50);

            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            Assert.True((bool)typeof(ChipWindow).GetField("_closed", flags)!.GetValue(win)!);
            Assert.Null(typeof(ChipWindow).GetField("_zorderTimer", flags)!.GetValue(win));
            Assert.Equal(IntPtr.Zero, (IntPtr)typeof(ChipWindow).GetField("_winEventHook", flags)!.GetValue(win)!);
        });
    }
}
