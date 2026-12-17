using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows;

namespace CodexMonitor;

internal readonly record struct Placement(int X, int Y, int Width, int Height, double Scale)
{
    public static Placement? Fit(int endOfButtons, int startOfTray, int top, int bottom, double scale)
    {
        int margin = (int)Math.Ceiling(2 * scale);
        int space = startOfTray - endOfButtons - 2 * margin;
        int height = Math.Min(bottom - top - 2 * margin, (int)Math.Round(44 * scale));
        if (space < Math.Ceiling(58 * scale) || height < Math.Ceiling(35 * scale)) return null;
        int width = Math.Min(space, (int)Math.Round(154 * scale));
        return new(startOfTray - width - margin, top + (bottom - top - height) / 2, width, height, scale);
    }
}

internal static class Taskbar
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint after, string cls, string? name);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint handle, out Bounds rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint handle);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint handle);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint order, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetStyle(nint handle, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetStyle(nint handle, int index, nint value);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    public static void PreventFocus(Window window)
    {
        nint hwnd = new WindowInteropHelper(window).Handle;
        const int WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x8000000;
        SetStyle(hwnd, -20, GetStyle(hwnd, -20) | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
    }

    public static void Place(Window window, Placement p)
    {
        nint handle = new WindowInteropHelper(window).EnsureHandle();
        SetWindowPos(handle, new nint(-1), p.X, p.Y, p.Width, p.Height, 0x0010 | 0x0200);
    }

    internal static bool Covered()
    {
        var taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == 0 || !IsWindowVisible(taskbar) || !GetWindowRect(taskbar, out var r) ||
            r.Top >= GetSystemMetrics(1) - 3 || r.Bottom <= 3) return true;
        var fg = GetForegroundWindow();
        if (fg == 0 || fg == taskbar || fg == FindWindow("Progman", null) || fg == FindWindow("WorkerW", null)) return false;
        return GetWindowRect(fg, out var f) && f.Left <= 0 && f.Top <= 0 && f.Right >= GetSystemMetrics(0) && f.Bottom >= GetSystemMetrics(1);
    }

    // Only inspect button geometry. This runs on a worker, never on the UI dispatcher.
    internal static Placement? Measure()
    {
        nint hwnd = FindWindow("Shell_TrayWnd", null);
        if (hwnd == 0 || !GetWindowRect(hwnd, out var area) || area.Right - area.Left <= area.Bottom - area.Top) return null;
        nint tray = FindWindowEx(hwnd, 0, "TrayNotifyWnd", null);
        if (tray == 0 || !GetWindowRect(tray, out var notif)) return null;
        int start = notif.Left, end = area.Left;
        double scale = GetDpiForWindow(hwnd) / 96d;
        if (scale <= 0 || area.Top < 0 || area.Bottom > GetSystemMetrics(1) + 2) return null;
        var root = AutomationElement.FromHandle(hwnd);
        var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None, TreeScope = TreeScope.Element };
        cache.Add(AutomationElement.BoundingRectangleProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        AutomationElementCollection buttons;
        using (cache.Activate())
            buttons = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
        bool found = false;
        foreach (AutomationElement button in buttons)
        {
            var b = button.Cached;
            var rect = b.BoundingRectangle;
            if (b.IsOffscreen || rect.IsEmpty || rect.Width < 1 || rect.Bottom <= area.Top || rect.Top >= area.Bottom) continue;
            if (b.ClassName.StartsWith("SystemTray.", StringComparison.Ordinal))
                start = Math.Min(start, (int)Math.Floor(rect.Left));
            else if (rect.Left < notif.Left)
            {
                found = true;
                end = Math.Max(end, (int)Math.Ceiling(rect.Right));
            }
        }
        if (!found) return null;
        return Placement.Fit(end, start, area.Top, area.Bottom, scale);
    }
}
