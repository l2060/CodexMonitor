using System.Runtime.InteropServices;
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
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint handle);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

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
        return MeasureButtons(hwnd, area, start, end, scale);
    }

    // UIAutomationClient.h, win-x64. Use the native COM interfaces without a
    // reflection-based COM wrapper. Each acquired interface owns one reference.
    [DllImport("ole32")] private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32")] private static extern void CoUninitialize();
    [DllImport("ole32")] private static extern int CoCreateInstance(in Guid cls, nint outer, uint mode, in Guid iid, out nint obj);
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Variant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public int Int32;
    }

    private static unsafe nint Method(nint obj, int slot) => (*(nint**)obj)[slot];
    private static unsafe void Release(nint obj)
    {
        if (obj != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Method(obj, 2))(obj);
    }

    private static unsafe Placement? MeasureButtons(nint hwnd, Bounds area, int start, int end, double scale)
    {
        var cls = new Guid("ff48dba4-60ef-4201-aa87-54103eef594e");
        var iid = new Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
        if (CoInitializeEx(0, 0) < 0) return null;
        nint ui = 0, root = 0, condition = 0, buttons = 0;
        try
        {
            if (CoCreateInstance(cls, 0, 1, iid, out ui) < 0) return null;
            // IUIAutomation.ElementFromHandle / CreatePropertyCondition, UIA_ButtonControlTypeId
            var buttonType = new Variant { Type = 3, Int32 = 50000 };
            if (((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Method(ui, 6))(ui, hwnd, &root) < 0 || root == 0 ||
                ((delegate* unmanaged[Stdcall]<nint, int, Variant, nint*, int>)Method(ui, 23))(ui, 30003, buttonType, &condition) < 0)
                return null;
            // IUIAutomationElement.FindAll(TreeScope_Descendants), IUIAutomationElementArray.Length
            int count;
            if (((delegate* unmanaged[Stdcall]<nint, int, nint, nint*, int>)Method(root, 6))(root, 4, condition, &buttons) < 0 ||
                buttons == 0 || ((delegate* unmanaged[Stdcall]<nint, int*, int>)Method(buttons, 3))(buttons, &count) < 0) return null;
            int tray = start;
            for (int i = 0; i < count; i++)
            {
                nint button = 0, name = 0;
                try
                {
                    if (((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)Method(buttons, 4))(buttons, i, &button) < 0 || button == 0) continue;
                    // CurrentIsOffscreen, CurrentBoundingRectangle and CurrentClassName
                    int hidden;
                    Bounds rect;
                    if (((delegate* unmanaged[Stdcall]<nint, int*, int>)Method(button, 38))(button, &hidden) < 0 || hidden != 0 ||
                        ((delegate* unmanaged[Stdcall]<nint, Bounds*, int>)Method(button, 43))(button, &rect) < 0 ||
                        rect.Right <= rect.Left || rect.Bottom <= area.Top || rect.Top >= area.Bottom ||
                        ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(button, 30))(button, &name) < 0) continue;
                    if (name != 0 && Marshal.PtrToStringBSTR(name).StartsWith("SystemTray.", StringComparison.Ordinal))
                        start = Math.Min(start, rect.Left);
                    else if (rect.Left < tray) end = Math.Max(end, rect.Right);
                }
                finally { if (name != 0) Marshal.FreeBSTR(name); Release(button); }
            }
            return end == area.Left ? null : Placement.Fit(end, start, area.Top, area.Bottom, scale);
        }
        finally
        {
            Release(buttons); Release(condition); Release(root); Release(ui);
            CoUninitialize();
        }
    }
}
