// language: C#, file: UI/ScreenHelper.cs, runtime: .NET 9 (WPF), target: Windows 10/11 x64
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;

namespace Stanza.UI;

public static class ScreenHelper
{
    private const int MDT_EFFECTIVE_DPI = 0;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int L, T, R, B; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref RECT lprc, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    public static (double sx, double sy) GetDpiScaleForMonitor(IntPtr hMonitor)
    {
        if (hMonitor == IntPtr.Zero) return (1.0, 1.0);
        try
        {
            if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dx, out uint dy) == 0 && dx > 0 && dy > 0)
                return (dx / 96.0, dy / 96.0);
        }
        catch { }
        return (1.0, 1.0);
    }

    public static (double sx, double sy) GetDpiScaleAtPhysicalPoint(int px, int py)
    {
        try
        {
            var pt = new POINT { X = px, Y = py };
            return GetDpiScaleForMonitor(MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST));
        }
        catch
        {
            return (1.0, 1.0);
        }
    }

    public static (double sx, double sy) GetDpiScaleForPhysicalRect(Rect physRect)
    {
        if (physRect.IsEmpty || physRect.Width <= 0 || physRect.Height <= 0)
            return (1.0, 1.0);
        try
        {
            var r = new RECT
            {
                L = (int)Math.Round(physRect.Left),
                T = (int)Math.Round(physRect.Top),
                R = (int)Math.Round(physRect.Right),
                B = (int)Math.Round(physRect.Bottom),
            };
            return GetDpiScaleForMonitor(MonitorFromRect(ref r, MONITOR_DEFAULTTONEAREST));
        }
        catch
        {
            return (1.0, 1.0);
        }
    }

    public static (double sx, double sy) GetDpiScaleForScreen(System.Windows.Forms.Screen screen)
    {
        if (screen == null) return (1.0, 1.0);
        var b = screen.Bounds;
        return GetDpiScaleForPhysicalRect(new Rect(b.X, b.Y, b.Width, b.Height));
    }

    public static Rect PhysicalWorkingAreaToDip(System.Drawing.Rectangle wa, double sx, double sy)
    {
        double safeX = sx > 0 ? sx : 1.0;
        double safeY = sy > 0 ? sy : 1.0;
        return new Rect(wa.X / safeX, wa.Y / safeY, wa.Width / safeX, wa.Height / safeY);
    }

    public static Rect GetWorkingAreaDip(Window window, Rect dipRect)
    {
        var (wsx, wsy) = GetDpiScale(window);
        int px = (int)Math.Round(dipRect.X * wsx);
        int py = (int)Math.Round(dipRect.Y * wsy);
        int pw = (int)Math.Max(1, Math.Round(dipRect.Width * wsx));
        int ph = (int)Math.Max(1, Math.Round(dipRect.Height * wsy));

        var screen = System.Windows.Forms.Screen.FromRectangle(
            new System.Drawing.Rectangle(px, py, pw, ph));

        var (ssx, ssy) = GetDpiScaleForScreen(screen);
        return PhysicalWorkingAreaToDip(screen.WorkingArea, ssx, ssy);
    }

    public static Rect GetWorkingAreaDip(Window window, Point dipPoint)
    {
        var (wsx, wsy) = GetDpiScale(window);
        int px = (int)Math.Round(dipPoint.X * wsx);
        int py = (int)Math.Round(dipPoint.Y * wsy);

        var screen = System.Windows.Forms.Screen.FromPoint(
            new System.Drawing.Point(px, py));

        var (ssx, ssy) = GetDpiScaleForScreen(screen);
        return PhysicalWorkingAreaToDip(screen.WorkingArea, ssx, ssy);
    }

    public static Rect GetWorkingAreaDip(Window window)
    {
        double w = window.ActualWidth > 10 ? window.ActualWidth : (window.Width > 10 ? window.Width : 200);
        double h = window.ActualHeight > 10 ? window.ActualHeight : (window.Height > 10 ? window.Height : 40);
        return GetWorkingAreaDip(window, new Rect(window.Left, window.Top, w, h));
    }

    public static Rect GetPrimaryWorkingAreaDip(Window window)
    {
        var screen = System.Windows.Forms.Screen.PrimaryScreen
            ?? System.Windows.Forms.Screen.AllScreens.FirstOrDefault();

        if (screen == null) return SystemParameters.WorkArea;

        var (sx, sy) = GetDpiScaleForScreen(screen);
        return PhysicalWorkingAreaToDip(screen.WorkingArea, sx, sy);
    }

    public static bool IntersectsAnyScreen(Window window, Rect dipRect)
    {
        var screenAreasDip = System.Windows.Forms.Screen.AllScreens.Select(s =>
        {
            var (sx, sy) = GetDpiScaleForScreen(s);
            return PhysicalWorkingAreaToDip(s.WorkingArea, sx, sy);
        });
        return IntersectsAnyDip(screenAreasDip, dipRect);
    }

    public static (double sx, double sy) GetDpiScale(Visual visual)
    {
        if (visual == null) return (1.0, 1.0);
        try
        {
            var dpi = VisualTreeHelper.GetDpi(visual);
            double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
            return (sx, sy);
        }
        catch
        {
            return (1.0, 1.0);
        }
    }

    /// Pure geometry helper for unit testing multi-monitor intersection logic
    public static bool IntersectsAnyDip(IEnumerable<Rect> screenWorkingAreasDip, Rect targetDip)
    {
        foreach (var wa in screenWorkingAreasDip)
        {
            if (wa.IntersectsWith(targetDip))
                return true;
        }
        return false;
    }

    /// Pure geometry helper for EdgeSnap logic
    public static (double left, double top) SnapToEdges(Rect wa, double left, double top, double width, double height, double snapMargin = 18, double padding = 2)
    {
        double newTop = top;
        double newLeft = left;

        if (top < wa.Top + snapMargin)
            newTop = wa.Top + padding;
        else if (top + height > wa.Bottom - snapMargin)
            newTop = wa.Bottom - height - padding;

        if (left < wa.Left + snapMargin)
            newLeft = wa.Left + padding;
        else if (left + width > wa.Right - snapMargin)
            newLeft = wa.Right - width - padding;

        return (newLeft, newTop);
    }

    /// Pure geometry helper for PositionNear logic
    public static (double left, double top) CalculatePositionNear(Rect wa, Rect anchorRect, double popupWidth, double popupHeight)
    {
        bool nearBottom = (anchorRect.Top - wa.Top) > wa.Height * 0.62;
        double left;
        double top;

        if (nearBottom)
        {
            // Taskbar / bottom dock: center horizontally over the anchor
            left = anchorRect.Left + (anchorRect.Width - popupWidth) / 2.0;
            top = anchorRect.Top - popupHeight - 6;
            if (top < wa.Top + 4) top = wa.Top + 4;
        }
        else
        {
            left = anchorRect.Left + anchorRect.Width + 8;
            if (left + popupWidth > wa.Right - 4)
                left = anchorRect.Left - popupWidth - 8;

            top = anchorRect.Top - 4;
            top = Math.Clamp(top, wa.Top + 4, Math.Max(wa.Top + 4, wa.Bottom - popupHeight - 4));
        }

        // Clamp horizontally within screen working area
        left = Math.Clamp(left, wa.Left + 4, Math.Max(wa.Left + 4, wa.Right - popupWidth - 4));

        return (left, top);
    }
}
