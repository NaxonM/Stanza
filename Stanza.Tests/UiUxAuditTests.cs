using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Stanza.Models;
using Stanza.Services;
using Stanza.UI;
using Xunit;

namespace Stanza.Tests;

[Collection("LyricsService")]
public class UiUxAuditTests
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

        Exception? captured = null;
        _staDispatcher!.Invoke(() =>
        {
            try { action(); }
            catch (Exception ex) { captured = ex; }
        });
        if (captured != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
    }

    private static void EnsureAppResources()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var res = app.Resources;
        if (!res.Contains("SliderFill")) res["SliderFill"] = new SliderFillConverter();
        if (!res.Contains("AccentFallback")) res["AccentFallback"] = new SolidColorBrush(Colors.DodgerBlue);
        if (!res.Contains("AccentBrush")) res["AccentBrush"] = new SolidColorBrush(Colors.DodgerBlue);
        if (!res.Contains("AccentBlue")) res["AccentBlue"] = new SolidColorBrush(Colors.DodgerBlue);
        if (!res.Contains("Fg")) res["Fg"] = new SolidColorBrush(Colors.White);
        if (!res.Contains("FlatButton")) res["FlatButton"] = new Style(typeof(Button));
        if (!res.Contains("FillIcon")) res["FillIcon"] = new Style(typeof(System.Windows.Shapes.Path));
        if (!res.Contains("StrokeIcon")) res["StrokeIcon"] = new Style(typeof(System.Windows.Shapes.Path));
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

        foreach (var iconKey in new[]
        {
            "IcPlay", "IcPause", "IcPrev", "IcNext", "IcShuffle",
            "IcRepeatAll", "IcRepeatOne", "IcRepeatOff",
            "IcVolumeBase", "IcVolLow", "IcVolMed", "IcVolHigh", "IcVolMute",
            "IcEdit", "IcPin", "IcCheck", "IcNote",
            "IcBrush", "IcLyrics", "IcTranslate", "IcSystem"
        })
        {
            if (!res.Contains(iconKey))
                res[iconKey] = Geometry.Parse("M0,0 L10,5 L0,10 Z");
        }
    }

    [Fact]
    public void App_EnforceClickThroughTrayGuard_ForcesTrayInFloatingMode()
    {
        var floating = new AppConfig { chipMode = "floating", clickThrough = true, showTrayIcon = false };
        App.EnforceClickThroughTrayGuard(floating);
        Assert.True(floating.showTrayIcon);

        var taskbar = new AppConfig { chipMode = "taskbar", clickThrough = true, showTrayIcon = false };
        App.EnforceClickThroughTrayGuard(taskbar);
        Assert.False(taskbar.showTrayIcon);
    }

    [Fact]
    public void ChipView_LightTaskbarDetection_MatchesEffectiveModes()
    {
        Assert.True(ChipView.IsEffectiveBackgroundLight(
            new AppConfig { chipMode = "taskbar", taskbarBlend = true }, isWindowsTaskbarLight: true));
        Assert.True(ChipView.IsEffectiveBackgroundLight(
            new AppConfig { chipMode = "floating", transparentBackground = true }, isWindowsTaskbarLight: true));
        Assert.False(ChipView.IsEffectiveBackgroundLight(
            new AppConfig { chipMode = "floating", transparentBackground = false }, isWindowsTaskbarLight: true));
        Assert.False(ChipView.IsEffectiveBackgroundLight(
            new AppConfig { chipMode = "taskbar", taskbarBlend = true }, isWindowsTaskbarLight: false));
    }

    [Fact]
    public void ChipView_LineRow_AppliesEdgeFadeOnlyOnOverflow()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            App.Config = new AppConfig();
            var chip = new ChipView { DemoMode = true };
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var titleRow = (UIElement)typeof(ChipView).GetField("_titleRow", flags)!.GetValue(chip)!;
            var startMethod = titleRow.GetType().GetMethod("StartForwardScroll")!;
            var stopMethod = titleRow.GetType().GetMethod("StopHorizontalDrift")!;

            // Fits cleanly -> no OpacityMask
            startMethod.Invoke(titleRow, new object[] { 200.0, 120.0, -1.0, "Segoe UI" });
            Assert.Null(titleRow.OpacityMask);

            // Overflows -> dual-edge horizontal LinearGradientBrush OpacityMask mapped to frame width
            startMethod.Invoke(titleRow, new object[] { 120.0, 260.0, -1.0, "Segoe UI" });
            var mask = Assert.IsType<LinearGradientBrush>(titleRow.OpacityMask);
            Assert.Equal(4, mask.GradientStops.Count);
            Assert.Equal(BrushMappingMode.Absolute, mask.MappingMode);
            Assert.Equal(120.0, mask.EndPoint.X);

            // Stopping drift clears OpacityMask
            stopMethod.Invoke(titleRow, null);
            Assert.Null(titleRow.OpacityMask);
        });
    }

    [Fact]
    public void PopupWindow_HeaderDrag_IgnoresButtonsAndAlbumArt()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            var bigArt = new Border();
            var artInner = new Grid();
            bigArt.Child = artInner;

            var btn = new Button();
            var btnText = new TextBlock { Text = "Pin" };
            btn.Content = btnText;

            var headerBg = new Grid();
            var titleText = new TextBlock { Text = "Track" };
            headerBg.Children.Add(bigArt);
            headerBg.Children.Add(btn);
            headerBg.Children.Add(titleText);

            Assert.False(PopupWindow.ShouldAllowHeaderDrag(bigArt, bigArt));
            Assert.False(PopupWindow.ShouldAllowHeaderDrag(artInner, bigArt));
            Assert.False(PopupWindow.ShouldAllowHeaderDrag(btn, bigArt));
            Assert.False(PopupWindow.ShouldAllowHeaderDrag(btnText, bigArt));
            Assert.True(PopupWindow.ShouldAllowHeaderDrag(titleText, bigArt));
            Assert.True(PopupWindow.ShouldAllowHeaderDrag(headerBg, bigArt));
        });
    }

    [Fact]
    public void SettingsWindow_FourTabs_PopupToggles_ClickThroughGuard_And_TwoClickClearTranslations()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            App.Config = new AppConfig
            {
                chipMode = "floating",
                clickThrough = false,
                showTrayIcon = false,
                popupBlurredBackdrop = true,
                popupArtworkAccent = false,
                aiTranslateEnabled = false,
            };

            var win = new SettingsWindow { Left = -5000, Top = -5000 };
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;

            try
            {
                // Option A 4-tab navigation + legacy tab alias compatibility
                win.SelectTab("lyrics");
                Assert.Equal(Visibility.Visible, ((UIElement)win.FindName("pageLyrics")!).Visibility);
                win.SelectTab("about");
                Assert.Equal(Visibility.Visible, ((UIElement)win.FindName("pageSystem")!).Visibility);
                win.SelectTab("appearance");
                Assert.Equal(Visibility.Visible, ((UIElement)win.FindName("pageWidget")!).Visibility);

                // AI body collapsed when aiTranslateEnabled == false, expands when enabled
                var aiEnabled = (ToggleButton)win.FindName("aiTranslateEnabled")!;
                var aiBody = (UIElement)win.FindName("aiBodyPanel")!;
                var aiHint = (UIElement)win.FindName("aiDisabledHint")!;
                Assert.Equal(Visibility.Collapsed, aiBody.Visibility);
                Assert.Equal(Visibility.Visible, aiHint.Visibility);
                aiEnabled.IsChecked = true;
                Assert.Equal(Visibility.Visible, aiBody.Visibility);
                Assert.Equal(Visibility.Collapsed, aiHint.Visibility);

                // UX-10: popupBlurredBackdrop & popupArtworkAccent toggles
                var blurred = (ToggleButton)win.FindName("popupBlurredBackdrop")!;
                var tint = (ToggleButton)win.FindName("popupArtworkAccent")!;
                Assert.True(blurred.IsChecked);
                Assert.False(tint.IsChecked);
                blurred.IsChecked = false;
                tint.IsChecked = true;
                Assert.False(App.Config.popupBlurredBackdrop);
                Assert.True(App.Config.popupArtworkAccent);

                // UX-03: enabling clickThrough forces showTrayIcon on & locks it
                var clickThrough = (ToggleButton)win.FindName("clickThrough")!;
                var showTray = (ToggleButton)win.FindName("showTrayIcon")!;
                clickThrough.IsChecked = true;
                Assert.True(showTray.IsChecked);
                Assert.False(showTray.IsEnabled);

                // UX-17: two-click confirmation for Clear AI translations
                var btnClearTrans = (Button)win.FindName("btnClearTranslations")!;
                var clickHandler = typeof(SettingsWindow).GetMethod("ClearTranslations_Click", flags)!;
                clickHandler.Invoke(win, new object[] { btnClearTrans, new RoutedEventArgs() });
                Assert.Equal("Click again to confirm", btnClearTrans.Content);
                Assert.True((bool)typeof(SettingsWindow).GetField("_confirmClearTranslations", flags)!.GetValue(win)!);
            }
            finally
            {
                (typeof(SettingsWindow).GetField("_saveDebounce", flags)!.GetValue(win) as DispatcherTimer)?.Stop();
                typeof(SettingsWindow).GetField("_dirty", flags)!.SetValue(win, false);
                App.Config = null!;
                win.Close();
            }
        });
    }

    [Fact]
    public void AppContextMenu_CreatesUnifiedWpfMenu_WithSubmenusAndResetCallback()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            App.Config = new AppConfig();
            bool resetCalled = false;
            var menu = AppContextMenu.Create(() => resetCalled = true);

            var headers = new List<string>();
            MenuItem? windowItem = null;
            foreach (var item in menu.Items)
            {
                if (item is MenuItem mi && mi.Header is string s)
                {
                    headers.Add(s);
                    if (s == "Window") windowItem = mi;
                }
            }

            Assert.Contains("Mode", headers);
            Assert.Contains("Display", headers);
            Assert.Contains("Window", headers);
            Assert.Contains("Chip lyrics", headers);
            Assert.Contains(Strings.TraySettings, headers);
            Assert.Contains(Strings.TrayExit, headers);

            Assert.NotNull(windowItem);
            MenuItem? resetItem = null;
            foreach (var sub in windowItem!.Items)
            {
                if (sub is MenuItem mi && Equals(mi.Header, Strings.ResetPosition))
                    resetItem = mi;
            }
            Assert.NotNull(resetItem);
            resetItem!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.True(resetCalled);
            App.Config = null!;
        });
    }

    [Fact]
    public void PopupWindow_Editor_SpansAllRows_IsScrollable_And_SelectAllWorks()
    {
        RunSta(() =>
        {
            EnsureAppResources();
            App.Config = new AppConfig();
            var popup = new PopupWindow();
            try
            {
                var editor = (Grid)popup.FindName("editor")!;
                var followBtn = (Button)popup.FindName("btnFollowLyric")!;
                var lyricsCard = (Border)popup.FindName("lyricsCard")!;
                var editorBody = (TextBox)popup.FindName("editorBody")!;
                var btnSave = (Button)popup.FindName("btnEditorSave")!;

                Assert.Equal(3, Grid.GetRowSpan(editor));
                Assert.Equal(2, Grid.GetRow(followBtn));

                popup.Width = 380;
                popup.Height = 560;
                var toolbar = (UIElement)popup.FindName("lyricsToolbar")!;
                var viewport = (UIElement)popup.FindName("lyricsViewport")!;
                toolbar.Visibility = Visibility.Collapsed;
                viewport.Visibility = Visibility.Collapsed;
                editor.Visibility = Visibility.Visible;

                editorBody.Text = string.Join("\n", Enumerable.Range(1, 50).Select(i => $"Line {i}: Touch it, bring it, pay it, watch it"));
                var root = (FrameworkElement)popup.Content;
                root.Measure(new Size(380, 560));
                root.Arrange(new Rect(0, 0, 380, 560));
                root.UpdateLayout();

                Assert.True(editor.ActualHeight <= lyricsCard.ActualHeight + 0.5);
                Assert.True(editorBody.ExtentHeight > editorBody.ViewportHeight);
                var saveBottom = btnSave.TranslatePoint(new Point(0, btnSave.ActualHeight), lyricsCard).Y;
                Assert.True(saveBottom <= lyricsCard.ActualHeight + 0.5);

                editorBody.Select(0, 0);
                editorBody.SelectAll();
                Assert.Equal(editorBody.Text.Length, editorBody.SelectionLength);
                Assert.True(editorBody.SelectionOpacity >= 0.4);
            }
            finally
            {
                App.Config = null!;
                popup.ForceClose();
            }
        });
    }
}
