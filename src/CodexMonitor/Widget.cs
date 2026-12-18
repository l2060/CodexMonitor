using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using static CodexMonitor.Desktop;

namespace CodexMonitor;

internal sealed class Widget : IDisposable
{
    private const string AutoKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const uint ShowMenu = 0x8002;
    private const uint WmActivate = 6, WmClose = 16, WmEndSession = 22, WmCancelMode = 31, WmTimer = 275,
        WmKeyDown = 256, MouseMove = 512, LeftDown = 513, LeftUp = 514, DoubleClick = 515,
        RightDown = 516, RightUp = 517, MiddleDown = 519, CaptureChanged = 533;
    private static Widget? _instance;
    private readonly MonitorState _state;
    private readonly QuotaService _quota;
    private readonly EventWaitHandle _signal;
    private readonly nint _strip, _card, _menu, _hint;
    private readonly uint _explorerRestarted;
    private Snapshot _data;
    private Palette _palette = new(Palette.IsDark());
    private Placement? _place;
    private Placement _cardSite, _menuSite;
    private Task<Placement?>? _measurement;
    private long _nextMeasure, _nextColor, _nextPaint, _refreshUntil, _hintAt;
    private bool _onlyTray, _auto, _menuOpen, _disposed;
    private int _selection = -1, _hot, _menuHot = -1, _pressed = -1;
    private string? _trayKey, _hintText;
    private nint _returnFocus;
    private Point _menuAnchor;
    private Exception? _error;

    internal unsafe Widget(MonitorState state, QuotaService quota, EventWaitHandle signal)
    {
        _state = state;
        _quota = quota;
        _signal = signal;
        _data = state.Read();
        SetProcessDpiAwarenessContext(-4);
        Register((nint)(delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint>)&WindowProc);
        _strip = Create("Codex Monitor", passive: true);
        _card = Create("Codex Monitor");
        _menu = Create("Codex Monitor 菜单");
        _hint = Create("Codex Monitor 提示", passive: true, transparent: true);
        _explorerRestarted = RegisterWindowMessage("TaskbarCreated");
        _instance = this;
    }

    internal static void Alert(string text, string title) => MessageBox(0, text, title, 0x30);

    internal void Run()
    {
        if (SetTimer(_strip, 1, 150, 0) == 0) throw new InvalidOperationException("无法启动界面定时器");
        Tick();
        while (GetMessageW(out var message, 0, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessageW(ref message);
        }
        if (_error != null) Alert("界面错误：" + _error.Message, "Codex Monitor");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint WindowProc(nint window, uint msg, nint w, nint l)
    {
        var self = _instance;
        if (self == null) return DefWindowProcW(window, msg, w, l);
        try { return self.Handle(window, msg, w, l); }
        catch (Exception e)
        {
            // Exceptions must never escape an unmanaged callback.
            self._error = e;
            PostQuitMessage(1);
            return 0;
        }
    }

    private nint Handle(nint window, uint msg, nint w, nint l)
    {
        if (msg == _explorerRestarted)
        {
            _trayKey = null;
            _nextMeasure = 0;
            return 0;
        }
        if (msg == WmTimer && window == _strip) { Tick(); return 0; }
        if (msg == WmEndSession && w != 0) { PostQuitMessage(0); return 0; }
        if (msg == WmClose)
        {
            if (window == _strip) RequestExit();
            else if (window == _menu) CloseMenu();
            else HideCard();
            return 0;
        }
        if (msg == ShowMenu) { OpenMenu(); return 0; }
        if (msg == TrayMessage || window == _strip)
        {
            uint input = msg == TrayMessage ? (uint)l : msg;
            if (input == DoubleClick) { ToggleCard(); return 0; }
            if (input == RightUp) { QueueMenu(); return 0; }
        }
        if (window == _menu && _menuOpen)
        {
            if (msg is WmCancelMode or CaptureChanged || (msg == WmActivate && (w & 0xffff) == 0))
            {
                CloseMenu(restore: false);
                return 0;
            }
            if (msg == WmKeyDown) { MenuKey((int)w); return 0; }
            if (msg is MouseMove or LeftDown or LeftUp or RightDown or MiddleDown)
            {
                var pt = Local(l, _menuSite);
                int index = MenuSkin.Hit(pt);
                if (msg == MouseMove) Highlight(index);
                else if (msg == LeftUp)
                {
                    if (index >= 0 && index == _pressed) Choose(index);
                    _pressed = -1;
                }
                else if (!Inside(pt, _menuSite) || msg != LeftDown) CloseMenu();
                else _pressed = index;
                return 0;
            }
        }
        if (window == _card)
        {
            if (msg == WmActivate && (w & 0xffff) == 0 && l != _menu && !_menuOpen) HideCard();
            if (msg == WmKeyDown && w == 27) { HideCard(); return 0; }
            if (msg == RightUp) { QueueMenu(); return 0; }
            if (msg is MouseMove or LeftUp)
            {
                PointAt(Local(l, _cardSite));
                if (msg == LeftUp)
                {
                    if (_hot == 1) Refresh();
                    if (_hot == 2) QueueMenu();
                    if (_hot == 3) HideCard();
                }
                return 0;
            }
        }
        return DefWindowProcW(window, msg, w, l);
    }

    private static Point Local(nint packed, Placement site) => new(
        (int)Math.Floor((short)packed / site.Scale), (int)Math.Floor((short)(packed >> 16) / site.Scale));

    private static bool Inside(Point point, Placement site) => point.X >= 0 && point.Y >= 0 &&
        point.X < site.Width / site.Scale && point.Y < site.Height / site.Scale;

    private void Tick()
    {
        long now = Environment.TickCount64;
        if (_signal.WaitOne(0)) ShowCard();
        bool redraw = now >= _nextPaint;
        if (now >= _nextColor)
        {
            _nextColor = now + 5000;
            if (_palette.Dark != Palette.IsDark())
            {
                _palette = new(!_palette.Dark);
                if (_menuOpen) DrawMenu();
                redraw = true;
            }
        }

        if (_measurement is { IsCompleted: true } job)
        {
            _measurement = null;
            Placement? next = null;
            try { next = job.GetAwaiter().GetResult(); }
            catch (COMException) { /* Explorer is being rebuilt. */ }
            if (_place != next)
            {
                _place = next;
                redraw = true;
                if (IsWindowVisible(_card)) LocateCard();
            }
            else if (!_menuOpen && IsWindowVisible(_strip) && !Taskbar.Covered()) Raise(_strip);
        }
        if (!_onlyTray && _measurement == null && now >= _nextMeasure)
        {
            _nextMeasure = now + 2200;
            _measurement = Task.Run(Taskbar.Measure);
        }
        var previous = _data;
        _data = _state.Read();
        redraw |= previous.Active != _data.Active || previous.Latest != _data.Latest ||
            previous.Quota != _data.Quota || previous.QuotaError != _data.QuotaError ||
            previous.GatewayError != _data.GatewayError || previous.Running != _data.Running ||
            previous.History.LastOrDefault() != _data.History.LastOrDefault();
        if (redraw) _nextPaint = now + 1000;
        if (_onlyTray || _place == null)
        {
            if (IsWindowVisible(_strip)) ShowWindow(_strip, 0);
            UpdateTray();
        }
        else
        {
            if (_trayKey != null) { Tray(_strip, null, false); _trayKey = null; }
            if (Taskbar.Covered())
            {
                if (IsWindowVisible(_strip)) ShowWindow(_strip, 0);
            }
            else if (redraw || !IsWindowVisible(_strip))
            {
                var p = _place.Value;
                Present(_strip, p, dc => Display.DrawStrip(dc, _data, _palette, p.Width / p.Scale, p.Height / p.Scale, p.Scale));
            }
        }
        if (IsWindowVisible(_card))
        {
            GetCursorPos(out var cursor);
            if (!new Rectangle(_cardSite.X, _cardSite.Y, _cardSite.Width, _cardSite.Height).Contains(cursor))
                PointAt(new Point(-1, -1));
            if (!_menuOpen && _hintText != null && now >= _hintAt && !IsWindowVisible(_hint))
                ShowHint(cursor, _hintText);
            if (redraw || _data.Active > 0 || _data.Account != previous.Account || _data.WebSockets != previous.WebSockets)
                DrawCard();
        }
    }

    private void UpdateTray()
    {
        string value = _data.GatewayError != null ? "!" : _data.Window?.Remaining.ToString() ?? "–";
        bool alarm = _data.Latest?.Comparison == Match.Different || _data.GatewayError != null;
        string key = $"{value}/{alarm}/{_palette.Dark}/{_data.Stale}";
        if (_trayKey == key) return;
        using var icon = Draw(32, 32, 1, dc =>
        {
            var color = alarm ? (_data.GatewayError == null ? _palette.Mismatch : _palette.Bad) : _palette.Usage(_data);
            var g = new Display.Painter(dc);
            g.Box(color, 0, 0, 32, 32, 7);
            var ink = color.GetBrightness() > .55 ? Color.Black : Color.White;
            float size = value.Length > 2 ? 16 : 22;
            using var font = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(ink);
            using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            dc.DrawString(value, font, brush, new PointF(16, 16), fmt);
        });
        _trayKey = Tray(_strip, icon, _trayKey != null) ? key : null;
    }

    private void LocateCard()
    {
        GetCursorPos(out var pt);
        if (!_onlyTray && _place is { } p) pt = new(p.X + p.Width, p.Y - 6);
        _cardSite = Near(pt, (int)Display.CardWidth, (int)Display.CardHeight, true, true);
    }

    private void ToggleCard()
    {
        if (IsWindowVisible(_card)) HideCard(); else ShowCard();
    }

    private void ShowCard()
    {
        LocateCard();
        DrawCard();
        Raise(_card);
        SetForegroundWindow(_card);
        if (_data.Quota?.ReadAt < DateTimeOffset.UtcNow.AddSeconds(-30)) _quota.Refresh();
    }

    private void DrawCard() => Present(_card, _cardSite, dc =>
    {
        Display.DrawCard(dc, _data, _palette, _selection, _hot, Environment.TickCount64 < _refreshUntil);
        if (_hot == 3) new Display.Painter(dc).Box(_palette.Panel, 297, 12, 30, 30, 5);
        using var pen = Display.PenFor(_hot == 3 ? _palette.Text : _palette.Muted, 1.6);
        Display.Line(dc, pen, 307, 22, 317, 32);
        Display.Line(dc, pen, 307, 32, 317, 22);
    });

    private void HideCard()
    {
        _selection = -1;
        _hot = 0;
        _hintText = null;
        ShowWindow(_hint, 0);
        if (IsWindowVisible(_card)) ShowWindow(_card, 0);
    }

    private void PointAt(Point pt)
    {
        int x = pt.X, bodyY = pt.Y - (int)Display.AccountHeight;
        int y = bodyY - Display.UsageHeight;
        int selection = -1;
        if (y is >= (int)Display.BarsY - 4 and < (int)Display.BarsY + 18 && x is >= 20 and < 320)
        {
            int index = (x - 20) / 15 + _data.History.Length - MonitorState.Capacity;
            if (index >= 0 && index < _data.History.Length) selection = index;
        }
        int hot = pt.Y is >= 12 and <= 42 && x is >= 297 and <= 327 ? 3 :
            y is >= 345 and <= 383 ? x switch { >= 13 and <= 86 => 1, >= 90 and <= 140 => 2, _ => 0 } : 0;
        string? hint = pt.Y is >= 43 and < 68 && x is >= 18 and <= 320 ? _data.Account :
            bodyY is >= 180 and <= 250 && _data.Latest is { } sample ?
            $"请求   {sample.Requested ?? "未知"}\n思考强度   {sample.Effort ?? "未提供"}\n首事件   {Display.Latency(sample.FirstEvent)}" +
            (sample.Comparison switch
            {
                Match.Different => $"\n返回   {sample.Returned}",
                Match.Alias => $"\n版本   {sample.Returned}",
                _ => ""
            }) :
            bodyY is >= 256 and <= 355 ? UsageHint(_data.Latest) : null;
        if (hint != _hintText)
        {
            _hintText = hint;
            _hintAt = Environment.TickCount64 + 500;
            ShowWindow(_hint, 0);
        }
        if (hot != 0) SetCursor(LoadCursorW(0, 32649));
        if (hot == _hot && selection == _selection) return;
        _hot = hot;
        _selection = selection;
        DrawCard();
    }

    private static string? UsageHint(RequestSample? sample)
    {
        if (sample?.Usage is not { } usage) return null;
        var price = sample.Returned == null ? null : TokenPrice.For(sample.Returned, usage.Input, usage.Tier);
        string rates = price == null ? "无匹配费率" :
            $"每百万 tokens（美元）  输入 {price.Input} · 缓存 {price.Cached} · 输出 {price.Output}";
        string hits = usage.Cached is int cached && usage.Input > 0 ? $"{100d * cached / usage.Input:0.0}%" : "—";
        return $"{rates}\n缓存命中率  {hits}    写入  {usage.Writes:N0}    推理已包含在输出中\n按 API 公开费率估算，实际费用以账单为准";
    }

    private void ShowHint(Point pt, string text)
    {
        var lines = text.Split('\n');
        int width = Math.Clamp(lines.Max(l => l.Length) * 8 + 42, 160, 640);
        int height = lines.Length * 20 + 12;
        pt.Offset(10, 18);
        Present(_hint, Near(pt, width, height, false, false), dc =>
        {
            var g = new Display.Painter(dc);
            g.Box(_palette.Paper, .5, .5, width - 1, height - 1, 5, _palette.Line);
            for (int i = 0; i < lines.Length; i++)
                g.Text(lines[i], 10, i * 20 + 16, 12,
                    lines[i].StartsWith("返回   ", StringComparison.Ordinal) ? _palette.Mismatch : _palette.Text, 400, width - 20);
        });
    }

    private void Refresh()
    {
        if (Environment.TickCount64 < _refreshUntil) return;
        _refreshUntil = Environment.TickCount64 + 2400;
        _quota.Refresh();
        _nextPaint = 0;
    }

    private void QueueMenu()
    {
        if (_menuOpen) return;
        GetCursorPos(out _menuAnchor);
        // Finish dispatching the original button-up before taking capture.
        PostMessageW(_strip, ShowMenu, 0, 0);
    }

    private void OpenMenu()
    {
        if (_menuOpen) return;
        ShowWindow(_hint, 0);
        _menuSite = Near(_menuAnchor, MenuSkin.Width, MenuSkin.Height, false, false);
        _menuHot = _pressed = -1;
        _returnFocus = Taskbar.GetForegroundWindow();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoKey);
            _auto = key?.GetValue("CodexMonitor") != null;
        }
        catch (UnauthorizedAccessException) { _auto = false; }
        // The menu owns its own activation and capture. The strip stays passive.
        DrawMenu();
        Raise(_menu);
        SetForegroundWindow(_menu);
        SetCapture(_menu);
        _menuOpen = true;
    }

    private void DrawMenu() => Present(_menu, _menuSite,
        dc => MenuSkin.Draw(dc, _palette, _menuHot, _onlyTray, _auto));

    private void Highlight(int index)
    {
        if (_menuHot == index) return;
        _menuHot = index;
        DrawMenu();
    }

    private void MenuKey(int key)
    {
        int count = MenuSkin.Labels.Length;
        switch (key)
        {
            case 27: CloseMenu(); break;
            case 38: Highlight(_menuHot <= 0 ? count - 1 : _menuHot - 1); break;
            case 40: Highlight((_menuHot + 1) % count); break;
            case 13 or 32 when _menuHot >= 0: Choose(_menuHot); break;
        }
    }

    private void CloseMenu(bool restore = true)
    {
        if (!_menuOpen) return;
        _menuOpen = false;
        if (GetCapture() == _menu) ReleaseCapture();
        if (restore && _returnFocus != 0 && Taskbar.GetForegroundWindow() == _menu)
            SetForegroundWindow(_returnFocus);
        ShowWindow(_menu, 0);
        if (!restore && IsWindowVisible(_card) && Taskbar.GetForegroundWindow() != _card) HideCard();
    }

    private void Choose(int index)
    {
        CloseMenu();
        switch (index)
        {
            case 0: ShowCard(); break;
            case 1: Refresh(); break;
            case 2:
                _onlyTray = !_onlyTray;
                _nextMeasure = _nextPaint = 0;
                HideCard();
                Tick();
                break;
            case 3:
                try
                {
                    using var key = Registry.CurrentUser.CreateSubKey(AutoKey);
                    if (_auto) key.DeleteValue("CodexMonitor", false);
                    else key.SetValue("CodexMonitor", "\"" + Environment.ProcessPath + "\"");
                }
                catch { Alert("无法更改当前用户的启动项。", "Codex Monitor"); }
                break;
            case 4: RequestExit(); break;
        }
    }

    private void RequestExit()
    {
        if (_state.Read().Active > 0 && MessageBox(0, "还有请求正在运行。退出会中断这些请求，仍要退出吗？",
            "Codex Monitor", 0x134) != 6) return;
        PostQuitMessage(0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _instance = null;
        if (_trayKey != null) Tray(_strip, null, false);
        DestroyWindow(_hint);
        DestroyWindow(_menu);
        DestroyWindow(_card);
        DestroyWindow(_strip);
    }
}
