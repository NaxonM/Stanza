// language: C#, file: Services/RaiseService.cs, runtime: .NET 9, target: Windows 10/11 x64
// Port of PlayerModel.raise() + main.qml activatePlayerWindow: bring the current player's
// window to the foreground. SetForegroundWindow is guarded by the AttachThreadInput trick
// (Windows blocks background processes from stealing focus); when no window exists we
// relaunch the process path — the Windows analogue of the desktop-entry launch fallback.
using System.Runtime.InteropServices;

namespace Stanza.Services;

public static class RaiseService
{
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);

    private const int SW_RESTORE = 9;
    private const int DWMWA_CLOAKED = 14;

    public static void BringToFront(string processName)
    {
        if (string.IsNullOrEmpty(processName)) return;

        var procs = System.Diagnostics.Process.GetProcessesByName(processName);
        try
        {
            IntPtr best = IntPtr.Zero;
            foreach (var p in procs)
            {
                try
                {
                    var h = p.MainWindowHandle;
                    if (h == IntPtr.Zero) continue;
                    bool visible = IsWindowVisible(h);
                    bool cloaked = IsCloaked(h);
                    if (!visible || cloaked)
                    {
                        // Chromium browsers or virtual-desktop-hidden windows may be cloaked,
                        // and minimized windows may report !IsWindowVisible; skip pure tray-hidden
                        // handles so they fall through to the relaunch fallback.
                        if (best == IntPtr.Zero && (cloaked || IsIconic(h)))
                            best = h;
                        continue;
                    }
                    best = h;
                    if (!IsIconic(h)) break;
                }
                catch { }
            }

            if (best != IntPtr.Zero)
            {
                Activate(best);
                return;
            }

            // No live window: relaunch the executable (existing instance usually focuses).
            foreach (var p in procs)
            {
                try
                {
                    var exe = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(exe))
                    {
                        using var launched = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = exe,
                            UseShellExecute = true,
                        });
                        return;
                    }
                }
                catch { /* protected process: cannot read path */ }
            }
        }
        finally
        {
            foreach (var p in procs)
            {
                try { p.Dispose(); } catch { }
            }
        }
    }

    private static void Activate(IntPtr hwnd)
    {
        if (IsIconic(hwnd))
            ShowWindow(hwnd, SW_RESTORE);

        var fg = GetForegroundWindow();
        uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        var me = GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(fgThread, me, true);
        try
        {
            BringWindowToTopSafe(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached)
                AttachThreadInput(fgThread, me, false);
        }
    }

    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    private static void BringWindowToTopSafe(IntPtr h) => BringWindowToTop(h);

    private static bool IsCloaked(IntPtr hwnd)
    {
        try
        {
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, 4) == 0)
                return cloaked != 0;
        }
        catch { }
        return false;
    }
}
