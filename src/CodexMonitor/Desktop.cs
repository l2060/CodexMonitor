using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace CodexMonitor;

// The three surfaces use non-taskbar, per-pixel-alpha windows. Only the
// details and menu are activated in response to an explicit user gesture.
internal static unsafe class Desktop
{
    private const string ClassName = "CodexMonitor.Surface";
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowClass
    {
        public uint Style;
        public nint Proc;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background, Menu, Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Message
    {
        public nint Window;
        public uint Id;
        public nint WParam, LParam;
        public uint Time;
        public Point Position;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Explicit, Size = 976)]
    private struct NotifyIcon
    {
        [FieldOffset(0)] public int Size;
        [FieldOffset(8)] public nint Window;
        [FieldOffset(16)] public int Id;
        [FieldOffset(20)] public uint Flags;
        [FieldOffset(24)] public uint Callback;
        [FieldOffset(32)] public nint Icon;
        [FieldOffset(40)] public fixed char Tip[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Screen, Work;
        public uint Flags;
    }
    internal struct Rect { public int Left, Top, Right, Bottom; }
    private const string User = "user32";
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? module);
    [DllImport(User, SetLastError = true)] private static extern ushort RegisterClassW(ref WindowClass definition);
    [DllImport(User, SetLastError = true, CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint ex, string cls, string name, uint style,
        int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport(User)] internal static extern nint DefWindowProcW(nint window, uint msg, nint w, nint l);
    [DllImport(User)] internal static extern bool DestroyWindow(nint window);
    [DllImport(User)] internal static extern int GetMessageW(out Message msg, nint window, uint min, uint max);
    [DllImport(User)] internal static extern bool TranslateMessage(ref Message msg);
    [DllImport(User)] internal static extern nint DispatchMessageW(ref Message msg);
    [DllImport(User)] internal static extern void PostQuitMessage(int status);
    [DllImport(User)] internal static extern bool PostMessageW(nint window, uint msg, nint w, nint l);
    [DllImport(User)] internal static extern nint SetTimer(nint window, nint id, uint interval, nint callback);
    [DllImport(User)] internal static extern bool ShowWindow(nint window, int mode);
    [DllImport(User)] internal static extern bool IsWindowVisible(nint window);
    [DllImport(User)] internal static extern bool SetForegroundWindow(nint window);
    [DllImport(User)] internal static extern nint SetCapture(nint window);
    [DllImport(User)] internal static extern nint GetCapture();
    [DllImport(User)] internal static extern bool ReleaseCapture();
    [DllImport(User)] internal static extern bool GetCursorPos(out Point pos);
    [DllImport(User)] internal static extern nint LoadCursorW(nint instance, nint id);
    [DllImport(User)] internal static extern nint SetCursor(nint cursor);
    [DllImport(User)] internal static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport(User)] private static extern nint MonitorFromPoint(Point pt, uint options);
    [DllImport(User)] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("shcore")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport(User, CharSet = CharSet.Unicode)] internal static extern int MessageBox(nint owner, string message, string title, uint flags);
    [DllImport(User, CharSet = CharSet.Unicode)] internal static extern uint RegisterWindowMessage(string message);
    [DllImport(User)] private static extern bool SetWindowPos(nint window, nint order, int x, int y, int w, int h, uint flags);
    [DllImport(User, SetLastError = true)] private static extern bool UpdateLayeredWindow(nint window, nint dst, ref Point position, ref Size size,
        nint src, ref Point origin, uint colorKey, ref uint blend, uint flags);
    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
    [DllImport("shell32")] private static extern bool Shell_NotifyIconW(uint action, ref NotifyIcon data);
    [DllImport(User)] private static extern bool DestroyIcon(nint icon);

    internal static void Register(nint proc)
    {
        fixed (char* name = ClassName)
        {
            var wc = new WindowClass
            {
                Style = 8, // CS_DBLCLKS
                Proc = proc, Instance = GetModuleHandle(null), Cursor = LoadCursorW(0, 32512), Name = (nint)name
            };
            if (RegisterClassW(ref wc) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    internal static nint Create(string title, bool passive = false, bool transparent = false)
    {
        const uint layeredTool = 0x80000 | 0x80 | 8, popup = 0x80000000;
        var handle = CreateWindowEx(layeredTool | (passive ? 0x08000000u : 0) | (transparent ? 0x20u : 0),
            ClassName, title, popup, 0, 0, 1, 1, 0, 0, GetModuleHandle(null), 0);
        if (handle == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        return handle;
    }

    internal static Placement Near(Point anchor, int width, int height, bool alignRight, bool above)
    {
        var monitor = MonitorFromPoint(anchor, 2);
        var info = new MonitorInfo { Size = sizeof(MonitorInfo) };
        if (!GetMonitorInfoW(monitor, ref info)) throw new Win32Exception();
        double scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 ? dpi / 96d : 1;
        var r = info.Work;
        int w = (int)Math.Round(width * scale), h = (int)Math.Round(height * scale);
        int x = alignRight ? anchor.X - w : anchor.X;
        int y = above || anchor.Y + h > r.Bottom ? anchor.Y - h : anchor.Y;
        return new(Math.Clamp(x, r.Left, Math.Max(r.Left, r.Right - w)),
            Math.Clamp(y, r.Top, Math.Max(r.Top, r.Bottom - h)), w, h, scale);
    }

    internal static Bitmap Draw(int width, int height, double scale, Action<Graphics> paint)
    {
        var image = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(image);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.ScaleTransform((float)scale, (float)scale);
        paint(g);
        return image;
    }

    internal static void Present(nint window, Placement p, Action<Graphics> paint)
    {
        using var image = Draw(p.Width, p.Height, p.Scale, paint);
        nint bitmap = image.GetHbitmap(Color.FromArgb(0)), dc = CreateCompatibleDC(0);
        nint old = SelectObject(dc, bitmap);
        try
        {
            var pt = new Point(p.X, p.Y);
            var size = image.Size;
            Point origin = default;
            uint blend = 0x01FF0000; // AC_SRC_ALPHA, full opacity
            if (!UpdateLayeredWindow(window, 0, ref pt, ref size, dc, ref origin, 0, ref blend, 2))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!IsWindowVisible(window)) Raise(window);
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }

    internal static void Raise(nint window) => SetWindowPos(window, -1, 0, 0, 0, 0, 0x53);

    internal const uint TrayMessage = 0x8001;
    internal static bool Tray(nint owner, Bitmap? icon, bool replace)
    {
        var data = new NotifyIcon { Size = sizeof(NotifyIcon), Window = owner, Id = 1, Flags = 7, Callback = TrayMessage };
        if (icon == null) return Shell_NotifyIconW(2, ref data);
        "Codex Monitor".AsSpan().CopyTo(new Span<char>(data.Tip, 128));
        data.Icon = icon.GetHicon();
        try { return Shell_NotifyIconW(replace ? 1u : 0u, ref data); }
        finally { DestroyIcon(data.Icon); }
    }
}
