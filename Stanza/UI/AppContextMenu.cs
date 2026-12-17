// language: C#, file: UI/AppContextMenu.cs, runtime: .NET 9 (WPF), target: Windows 10/11 x64
// Shared WPF ContextMenu builder used identically by both the desktop/taskbar chip
// and the Windows notification area (tray) icon so design language and items match 1:1.
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Stanza.Models;
using Stanza.Services;

namespace Stanza.UI;

public static class AppContextMenu
{
    public static ContextMenu Create(Action resetPosition)
    {
        var menu = new ContextMenu();
        bool dirty = false;

        var miPlay = ActionItem(Strings.Play, () => MediaService.Instance.TogglePlayback());
        var miPrev = ActionItem(Strings.Previous, () => MediaService.Instance.Previous());
        var miNext = ActionItem(Strings.Next, () => MediaService.Instance.Next());
        var miOpen = ActionItem(Strings.TrayOpenPopup, () => App.Instance?.OpenPopup());
        var miRaise = ActionItem(Strings.TrayRaisePlayer, () => MediaService.Instance.Raise());
        var miCopy = ActionItem("Copy track info", () =>
        {
            var m = MediaService.Instance;
            var text = string.IsNullOrWhiteSpace(m.Artist)
                ? (m.Track ?? "")
                : $"{m.Artist} - {m.Track}";
            if (!string.IsNullOrWhiteSpace(text))
            {
                try
                {
                    Clipboard.SetDataObject(text, true);
                }
                catch (ExternalException ex)
                {
                    Logger.Log($"Clipboard copy failed: {ex.Message}");
                }
            }
        });

        menu.Items.Add(miPlay);
        menu.Items.Add(miPrev);
        menu.Items.Add(miNext);
        menu.Items.Add(new Separator());
        menu.Items.Add(miOpen);
        menu.Items.Add(miRaise);
        menu.Items.Add(miCopy);
        menu.Items.Add(new Separator());

        var modeMenu = new MenuItem { Header = "Mode" };
        static void ApplyQuickMode(Action<AppConfig> apply)
        {
            if (App.Config == null) return;
            apply(App.Config);
            App.Config.Save();
            App.Instance?.ConfigChangedReload();
        }

        var miModeTaskbar = new MenuItem { Header = "Taskbar", IsCheckable = true };
        miModeTaskbar.Click += (_, _) => ApplyQuickMode(c =>
        {
            c.chipMode = "taskbar";
            c.chipOrientation = "horizontal";
        });
        var miModeCompact = new MenuItem { Header = "Floating — Compact", IsCheckable = true };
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
        var miModeLyrics = new MenuItem { Header = "Floating — Lyrics", IsCheckable = true };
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
        var miModeMinimal = new MenuItem { Header = "Floating — Minimal", IsCheckable = true };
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
        var miModeKaraoke = new MenuItem { Header = "Floating — Karaoke (Vertical)", IsCheckable = true };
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
        modeMenu.Items.Add(new Separator());
        modeMenu.Items.Add(miModeCompact);
        modeMenu.Items.Add(miModeLyrics);
        modeMenu.Items.Add(miModeMinimal);
        modeMenu.Items.Add(miModeKaraoke);
        menu.Items.Add(modeMenu);

        MenuItem ToggleItem(string header, Func<bool> get, Action<bool> set)
        {
            var mi = new MenuItem { Header = header, IsCheckable = true, IsChecked = get() };
            mi.Click += (_, _) =>
            {
                set(mi.IsChecked);
                dirty = true;
            };
            return mi;
        }

        var miArt = ToggleItem(Strings.ShowAlbumArt, () => App.Config?.showAlbumCover ?? true, v => { if (App.Config != null) App.Config.showAlbumCover = v; });
        var miTitle = ToggleItem("Show track title", () => App.Config?.showTitle ?? true, v => { if (App.Config != null) App.Config.showTitle = v; });
        var miArtist = ToggleItem(Strings.ShowArtistName, () => App.Config?.showArtist ?? true, v => { if (App.Config != null) App.Config.showArtist = v; });
        var miLyrics = ToggleItem("Show lyrics", () => App.Config?.showLyrics ?? true, v => { if (App.Config != null) App.Config.showLyrics = v; });
        var miTransparent = ToggleItem("Transparent chip", () => App.Config?.transparentBackground ?? false, v => { if (App.Config != null) App.Config.transparentBackground = v; });
        var miBlend = ToggleItem(Strings.BlendIntoTaskbar, () => App.Config?.taskbarBlend ?? false, v => { if (App.Config != null) App.Config.taskbarBlend = v; });
        var miAutoFit = ToggleItem(Strings.AutoFitPlacement, () => App.Config?.taskbarAutoFit ?? true, v => { if (App.Config != null) App.Config.taskbarAutoFit = v; });

        var displayMenu = new MenuItem { Header = "Display" };
        displayMenu.Items.Add(miArt);
        displayMenu.Items.Add(miTitle);
        displayMenu.Items.Add(miArtist);
        displayMenu.Items.Add(miLyrics);
        displayMenu.Items.Add(new Separator());
        displayMenu.Items.Add(miTransparent);
        displayMenu.Items.Add(miBlend);
        displayMenu.Items.Add(miAutoFit);
        menu.Items.Add(displayMenu);

        var miAlwaysOnTop = ToggleItem("Always on top", () => App.Config?.alwaysOnTop ?? true, v => { if (App.Config != null) App.Config.alwaysOnTop = v; });
        var miClickThrough = ToggleItem("Click-through", () => App.Config?.clickThrough ?? false, v =>
        {
            if (App.Config == null) return;
            App.Config.clickThrough = v;
            if (v) App.Config.showTrayIcon = true;
        });
        var miAutostart = ToggleItem(Strings.Autostart, () => App.Config?.autostart ?? false, v => { if (App.Config != null) App.Config.autostart = v; });

        var windowMenu = new MenuItem { Header = "Window" };
        windowMenu.Items.Add(miAlwaysOnTop);
        windowMenu.Items.Add(miClickThrough);
        windowMenu.Items.Add(miAutostart);
        windowMenu.Items.Add(new Separator());
        windowMenu.Items.Add(ActionItem(Strings.ResetPosition, () => resetPosition?.Invoke()));
        menu.Items.Add(windowMenu);

        var chipLyricsMenu = new MenuItem { Header = "Chip lyrics" };
        static void SetChipLyricsMode(string chipMode)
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
        var miChipOrig = new MenuItem { Header = "Original", IsCheckable = true };
        miChipOrig.Click += (_, _) => SetChipLyricsMode("original");
        var miChipBoth = new MenuItem { Header = "Bilingual (Original + Translation)", IsCheckable = true };
        miChipBoth.Click += (_, _) => SetChipLyricsMode("bilingual");
        var miChipTrans = new MenuItem { Header = "Translated", IsCheckable = true };
        miChipTrans.Click += (_, _) => SetChipLyricsMode("translated");
        var miChipFollow = new MenuItem { Header = "Follow Popup", IsCheckable = true };
        miChipFollow.Click += (_, _) => SetChipLyricsMode("follow");
        chipLyricsMenu.Items.Add(miChipOrig);
        chipLyricsMenu.Items.Add(miChipBoth);
        chipLyricsMenu.Items.Add(miChipTrans);
        chipLyricsMenu.Items.Add(new Separator());
        chipLyricsMenu.Items.Add(miChipFollow);
        menu.Items.Add(chipLyricsMenu);

        menu.Items.Add(new Separator());
        menu.Items.Add(ActionItem(Strings.TraySettings, () => App.Instance?.ShowSettings()));
        menu.Items.Add(ActionItem(Strings.TrayExit, () => App.Instance?.ExitApp()));

        menu.Opened += (_, _) =>
        {
            var m = MediaService.Instance;
            miPlay.Header = m.Playing ? Strings.Pause : Strings.Play;
            miPlay.IsEnabled = m.Ready;
            miPrev.IsEnabled = m.CanGoPrevious;
            miNext.IsEnabled = m.CanGoNext;
            miRaise.IsEnabled = m.CanRaise;
            miCopy.IsEnabled = m.Ready && !string.IsNullOrWhiteSpace(m.Track);

            var cfg = App.Config ?? new AppConfig();
            bool isTaskbar = cfg.chipMode == "taskbar";
            bool isVert = string.Equals(cfg.chipOrientation, "vertical", StringComparison.OrdinalIgnoreCase);
            miModeTaskbar.IsChecked = isTaskbar;
            miModeKaraoke.IsChecked = !isTaskbar && isVert;
            miModeMinimal.IsChecked = !isTaskbar && !isVert && !cfg.showAlbumCover && !cfg.showTitle && !cfg.showArtist;
            miModeLyrics.IsChecked = !isTaskbar && !isVert && cfg.showAlbumCover && !cfg.showTitle && !cfg.showArtist;
            miModeCompact.IsChecked = !isTaskbar && !isVert && (cfg.showTitle || cfg.showArtist);

            miArt.IsChecked = cfg.showAlbumCover;
            miTitle.IsChecked = cfg.showTitle;
            miArtist.IsChecked = cfg.showArtist;
            miLyrics.IsChecked = cfg.showLyrics;
            miTransparent.IsChecked = cfg.transparentBackground;
            miTransparent.IsEnabled = !isTaskbar || !cfg.taskbarBlend;
            miBlend.IsChecked = cfg.taskbarBlend;
            miBlend.IsEnabled = isTaskbar;
            miBlend.Visibility = isTaskbar ? Visibility.Visible : Visibility.Collapsed;
            miAutoFit.IsChecked = cfg.taskbarAutoFit;
            miAutoFit.IsEnabled = isTaskbar;
            miAutoFit.Visibility = isTaskbar ? Visibility.Visible : Visibility.Collapsed;

            miAlwaysOnTop.IsChecked = cfg.alwaysOnTop;
            miAlwaysOnTop.IsEnabled = !isTaskbar;
            miClickThrough.IsChecked = cfg.clickThrough;
            miClickThrough.IsEnabled = !isTaskbar;
            miAutostart.IsChecked = cfg.autostart;

            string curChipMode = cfg.aiTranslateEnabled ? (cfg.aiTranslateChipMode ?? "original") : "original";
            miChipOrig.IsChecked = curChipMode == "original";
            miChipBoth.IsChecked = curChipMode == "bilingual";
            miChipTrans.IsChecked = curChipMode == "translated";
            miChipFollow.IsChecked = cfg.aiTranslateEnabled && curChipMode == "follow";
        };

        menu.Closed += (_, _) =>
        {
            if (dirty && App.Config != null)
            {
                dirty = false;
                App.Config.Save();
                App.Instance?.ConfigChangedReload();
            }
        };

        return menu;
    }

    private static MenuItem ActionItem(string header, Action action)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += (_, _) => action();
        return mi;
    }
}
