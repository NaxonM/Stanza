// language: C#, file: tools/ScreenshotHarness/Program.cs, runtime: .NET 9 (WPF), target: Windows 10/11 x64
// Offscreen/automated WPF screenshot harness for Stanza: seeds realistic media, synced lyrics,
// bilingual Persian translation, and artwork accent, then renders high-DPI PNGs to assets/screenshots/.
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Stanza;
using Stanza.Models;
using Stanza.Services;
using Stanza.UI;

namespace ScreenshotHarness;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string outDir = args.Length > 0
            ? Path.GetFullPath(args[0])
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "assets", "screenshots"));
        Directory.CreateDirectory(outDir);

        var app = new Stanza.App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        int exitCode = 0;
        var ls = LyricsService.Instance;
        var ts = TranslationService.Instance;
        var ms = MediaService.Instance;

        var windowsToClose = new List<Window>();
        try
        {
                App.Config = new AppConfig
                {
                    chipMode = "floating",
                    showAlbumCover = true,
                    showTitle = true,
                    showArtist = true,
                    showLyrics = true,
                    maxLyricsWidth = 260,
                    highlightCurrentLine = true,
                    popupBlurredBackdrop = true,
                    popupArtworkAccent = true,
                    aiTranslateEnabled = true,
                    aiTranslateAuto = false,
                    aiTranslateDisplayMode = "bilingual",
                    aiTranslateTargetLang = "German",
                    popupLyricsFontSize = 14,
                    popupTranslationFontSize = 13,
                };

                var artwork = CreateSampleArtwork(256, 256);
                var accent = ArtworkPalette.ExtractAccent(artwork);

                // Seed media session
                var t0 = DateTime.UtcNow;
                var pb = new MediaService.PlaybackSnapshot(
                    Playing: true,
                    PlaybackRate: 1.0,
                    CanGoNext: true,
                    CanGoPrevious: true,
                    CanSeek: true,
                    IsShuffleActive: true,
                    CanShuffle: true,
                    LoopStatus: 0,
                    CanLoop: true,
                    CanPlay: true,
                    CanPause: true);
                var media = new MediaService.MediaSnapshot(
                    Title: "Can't Sit Around",
                    Artist: "Kensington",
                    Subtitle: null,
                    AlbumTitle: "Control",
                    HasThumbnail: true);
                var tl = new MediaService.TimelineData(
                    TimeSpan.Zero,
                    TimeSpan.FromSeconds(214),
                    TimeSpan.FromSeconds(64),
                    TimeSpan.Zero,
                    TimeSpan.FromSeconds(214),
                    t0);

                ms.ApplySessionState("Spotify", "Spotify.exe", sessionChanged: true, pb, media, tl, t0);
                typeof(MediaService).GetProperty("Artwork")!.SetValue(ms, artwork);
                typeof(MediaService).GetMethod("Raise", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(ms, new object[] { new[] { "Artwork" } });

                // Seed synced lyrics + bilingual Persian translation
                ls.LastTrack = "Can't Sit Around";
                ls.LastArtist = "Kensington";
                ls.LastAlbum = "Control";
                ls.LastLengthSec = 214;

                string lrc = string.Join("\n", new[]
                {
                    "[00:48.00]Waiting in the quiet of the neon light",
                    "[00:56.00]Shadows moving slowly through the summer night",
                    "[01:02.00]Can't sit around holding up my guard",
                    "[01:10.00]Let it all go when the beat hits hard",
                    "[01:18.00]Running down the avenue without a trace",
                    "[01:26.00]Chasing every echo in this open space",
                });
                var parsed = ls.ResultFromRaw(lrc);
                typeof(LyricsService).GetMethod("ApplyResult", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(ls, new object[] { parsed, true });

                var buildKeyMethod = typeof(TranslationService).GetMethod("BuildCurrentRequestCacheKey", BindingFlags.Instance | BindingFlags.NonPublic)!;
                object[] keyArgs = { null, false };
                string cacheKey = (string)buildKeyMethod.Invoke(ts, keyArgs);
                var deLines = new[]
                {
                    "Warten in der Stille des Neonlichts",
                    "Schatten ziehen langsam durch die Sommernacht",
                    "Kann nicht hier sitzen mit erhobener Deckung",
                    "Lass alles los, wenn der Beat hart trifft",
                    "Renne die Allee entlang ohne eine Spur",
                    "Jage jedem Echo in diesem offenen Raum nach",
                };
                ts.PutCacheEntry(cacheKey, deLines);
                typeof(TranslationService).GetMethod("TryApplyFromCache", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(ts, new object[] { cacheKey });

                // 1. Capture Chip (Compact floating)
                windowsToClose.Add(CaptureChip(outDir, accent));

                // Construct both windows before pumping dispatcher frames
                var popup = new PopupWindow
                {
                    ShowInTaskbar = false,
                    Left = 40,
                    Top = 40,
                    Opacity = 0.01,
                };
                var settings = new SettingsWindow
                {
                    ShowInTaskbar = false,
                    Left = 460,
                    Top = 40,
                    Opacity = 0.01,
                };
                windowsToClose.Add(popup);
                windowsToClose.Add(settings);

                // 2. Capture Popup (Bilingual)
                CapturePopup(popup, outDir, accent);

                // 3. Capture Settings (Appearance)
                CaptureSettings(settings, outDir);

                Console.WriteLine($"Screenshots saved to: {outDir}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.ToString());
                exitCode = 1;
            }
            finally
            {
                foreach (var w in windowsToClose)
                {
                    if (w != null) try { w.Close(); } catch { }
                }
                ts.Reset();
                ls.Reset();
                app.Shutdown(exitCode);
            }

        return exitCode;
    }

    private static void SetAppAccent(Stanza.App app, Color accent)
    {
        typeof(Stanza.App).GetField("_accent", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, accent);
        typeof(Stanza.App).GetField("_accentText", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, ArtworkPalette.ContrastOn(accent));
    }

    private static Window CaptureChip(string outDir, Color accent)
    {
        var chip = new ChipView { DemoMode = false };
        chip.SetTaskbarConstraints(isTaskbar: false, targetHeight: 48, refreshDisplay: true);
        chip.ApplyConfig();
        chip.OnAccentChanged(accent);
        chip.UpdateCurrentLyricLine();

        var frame = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#14151B")),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(6, 4, 6, 4),
            Child = chip,
        };

        frame.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        frame.Arrange(new Rect(frame.DesiredSize));
        frame.UpdateLayout();
        int width = Math.Max(1, (int)Math.Ceiling(frame.ActualWidth * 192.0 / 96.0));
        int height = Math.Max(1, (int)Math.Ceiling(frame.ActualHeight * 192.0 / 96.0));
        var rtb = new RenderTargetBitmap(width, height, 192, 192, PixelFormats.Pbgra32);
        rtb.Render(frame);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using (var fs = File.Create(Path.Combine(outDir, "chip-compact.png")))
            encoder.Save(fs);
        return null;
    }

    private static void CapturePopup(PopupWindow popup, string outDir, Color accent)
    {
        typeof(PopupWindow).GetField("_accent", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(popup, accent);
        typeof(PopupWindow).GetMethod("ApplyCollapseLayout", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(popup, new object[] { false });
        typeof(PopupWindow).GetMethod("RefreshAll", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(popup, null);
        typeof(PopupWindow).GetMethod("TickRefresh", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(popup, null);

        var root = (FrameworkElement)popup.Content;
        root.Measure(new Size(380, 560));
        root.Arrange(new Rect(0, 0, 380, 560));
        root.UpdateLayout();
        RenderToPng(root, Path.Combine(outDir, "popup-bilingual.png"), dpi: 192);
    }

    private static void CaptureSettings(SettingsWindow settings, string outDir)
    {
        settings.SelectTab("appearance");
        var root = (FrameworkElement)settings.Content;
        root.Measure(new Size(840, 620));
        root.Arrange(new Rect(0, 0, 840, 620));
        root.UpdateLayout();
        RenderToPng(root, Path.Combine(outDir, "settings-appearance.png"), dpi: 144);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        (typeof(SettingsWindow).GetField("_saveDebounce", flags)?.GetValue(settings) as DispatcherTimer)?.Stop();
        typeof(SettingsWindow).GetField("_dirty", flags)?.SetValue(settings, false);
    }

    private static void PumpRender()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new DispatcherOperationCallback(_ =>
        {
            frame.Continue = false;
            return null;
        }), null);
        Dispatcher.PushFrame(frame);
    }

    private static void RenderToPng(FrameworkElement element, string filePath, double dpi)
    {
        element.UpdateLayout();
        int width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth * dpi / 96.0));
        int height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight * dpi / 96.0));
        var rtb = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(element);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    private static BitmapSource CreateSampleArtwork(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            double ny = (double)y / height;
            for (int x = 0; x < width; x++)
            {
                double nx = (double)x / width;
                double dx = nx - 0.62;
                double dy = ny - 0.36;
                double glow = Math.Exp(-(dx * dx + dy * dy) * 7.5);

                double r = 20 + 25 * (1 - ny) + 195 * glow;
                double g = 46 + 68 * (1 - ny) + 115 * glow;
                double b = 92 + 98 * (1 - nx) + 45 * glow;

                int i = (y * width + x) * 4;
                pixels[i + 0] = (byte)Math.Clamp(b, 0, 255);
                pixels[i + 1] = (byte)Math.Clamp(g, 0, 255);
                pixels[i + 2] = (byte)Math.Clamp(r, 0, 255);
                pixels[i + 3] = 255;
            }
        }
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bmp.Freeze();
        return bmp;
    }
}
