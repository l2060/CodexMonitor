using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace CodexMonitor;

internal sealed class Surface(Action<DrawingContext, double> render) : FrameworkElement
{
    protected override void OnRender(DrawingContext dc) => render(dc, VisualTreeHelper.GetDpi(this).PixelsPerDip);
}

internal sealed class Widget : IDisposable
{
    private readonly MonitorState _state;
    private readonly QuotaService _quota;
    private Snapshot _data;
    private Palette _palette = new(Palette.IsDark());
    private readonly Window _strip, _card;
    private readonly Surface _compact, _detail;
    private readonly Forms.NotifyIcon _tray = new();
    private readonly Action _exit;
    private readonly DispatcherTimer _tick;
    private readonly EventWaitHandle _show;
    private readonly ContextMenu _menu;
    private bool _disposed, _measuring, _onlyTray;
    private Placement? _place;
    private int _selection = -1, _hot;
    private long _nextMeasure, _nextColor, _copyUntil, _refreshUntil, _lastDraw;
    private string? _hint;
    private string? _iconKey;
    private const string AutoKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public Widget(MonitorState state, QuotaService quota, EventWaitHandle show, Action exit)
    {
        _state = state;
        _quota = quota;
        _data = state.Read();
        _show = show;
        _exit = exit;
        _compact = new Surface(RenderCompact);
        _detail = new Surface((dc, dpi) => Display.DrawCard(dc, _data, _palette, dpi, _selection, _hot,
            Environment.TickCount64 < _copyUntil, Environment.TickCount64 < _refreshUntil));
        _strip = WindowFor(_compact, 84, 44);
        var shadow = new Grid { Margin = new Thickness(13) };
        shadow.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(15),
            Background = Brushes.Black,
            Effect = new DropShadowEffect { BlurRadius = 17, Direction = 270, ShadowDepth = 3, Opacity = .22 }
        });
        shadow.Children.Add(_detail);
        _card = WindowFor(shadow, Display.CardWidth + 26, Display.CardHeight + 26);
        _menu = CreateMenu();
        _tick = Timer(400, Tick);

        _compact.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 2) return;
            e.Handled = true;
            Toggle();
        };
        _compact.MouseRightButtonUp += (_, _) => Menu();
        _detail.MouseMove += (_, e) => PointAt(e.GetPosition(_detail));
        _detail.MouseLeave += (_, _) => PointAt(new Point(-1, -1));
        _detail.MouseLeftButtonUp += (_, e) => Click(e.GetPosition(_detail));
        _detail.MouseRightButtonUp += (_, _) => Menu();
        _tray.MouseDoubleClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) Toggle(); };
        _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Right) Menu(); };
        _tick.Start();
        // Set up UI Automation only when the application dispatcher owns the synchronization context.
        _compact.Dispatcher.InvokeAsync(Tick);
    }

    private static DispatcherTimer Timer(int milliseconds, Action action)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => action();
        return timer;
    }

    private static Window WindowFor(UIElement content, double width, double height)
    {
        var w = new Window
        {
            Title = "Codex Monitor",
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Topmost = true,
            ShowActivated = false,
            Focusable = false,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Content = content,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Width = width,
            Height = height,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        w.SourceInitialized += (_, _) => Taskbar.PreventFocus(w);
        TextOptions.SetTextFormattingMode(w, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(w, TextRenderingMode.Grayscale);
        return w;
    }

    private void RenderCompact(DrawingContext dc, double dpi) =>
        Display.DrawStrip(dc, _data, _palette, _compact.ActualWidth, _compact.ActualHeight, dpi, false);

    private async void Measure()
    {
        _measuring = true;
        Placement? site = null;
        try { site = await Task.Run(Taskbar.Measure); }
        catch (Exception) { /* An Explorer rebuild can invalidate a UIA element. Retry next cycle. */ }
        _measuring = false;
        if (_disposed) return;
        if (site != _place)
        {
            _place = site;
            Arrange();
            if (_card.IsVisible) LocateCard();
        }
        if (_strip.IsVisible && site is { } p && !Taskbar.Covered()) Taskbar.Place(_strip, p);
    }

    private void Tick()
    {
        long now = Environment.TickCount64;
        if (_show.WaitOne(0)) Show();
        if (now >= _nextMeasure && !_measuring && !_onlyTray)
        {
            _nextMeasure = now + 2200;
            Measure();
        }
        bool redraw = false;
        if (now >= _nextColor)
        {
            _nextColor = now + 5000;
            if (Palette.IsDark() != _palette.Dark) { _palette = new(!_palette.Dark); redraw = true; }
        }
        var previous = _data;
        _data = _state.Read();
        redraw |= previous.Latest != _data.Latest || previous.Quota != _data.Quota || previous.QuotaError != _data.QuotaError ||
            previous.History.LastOrDefault() != _data.History.LastOrDefault() || previous.Running != _data.Running ||
            previous.GatewayError != _data.GatewayError || now - _lastDraw >= (_data.Window?.Reset - DateTimeOffset.Now < TimeSpan.FromHours(1) ? 1000 : 10000);
        if (redraw)
        {
            _lastDraw = now;
            _compact.InvalidateVisual();
        }
        if (_card.IsVisible) _detail.InvalidateVisual();
        Arrange();
    }

    private void Arrange()
    {
        bool fallback = _onlyTray || _place == null;
        bool hidden = Taskbar.Covered();
        if (fallback || hidden)
        {
            if (_strip.IsVisible) _strip.Hide();
        }
        else if (_place is { } site)
        {
            if (!_strip.IsVisible || Math.Abs(_strip.Width - site.Width / site.Scale) > .01 || Math.Abs(_strip.Height - site.Height / site.Scale) > .01)
            {
                _strip.Width = site.Width / site.Scale;
                _strip.Height = site.Height / site.Scale;
                _strip.Left = site.X / site.Scale;
                _strip.Top = site.Y / site.Scale;
                _strip.Show();
                Taskbar.Place(_strip, site);
            }
        }
        if (fallback) UpdateTray();
        if (_tray.Visible != fallback) _tray.Visible = fallback;
    }

    private void UpdateTray()
    {
        string value = _data.GatewayError != null ? "!" : _data.Window?.Remaining.ToString() ?? "–";
        var latest = _data.Latest;
        bool alarm = latest?.Comparison == Match.Different || _data.GatewayError != null;
        string key = $"{value}/{alarm}/{_palette.Dark}/{_data.Stale}";
        if (key != _iconKey)
        {
            var old = _tray.Icon;
            _tray.Icon = MakeIcon(value, alarm ? _palette.Bad : _palette.Usage(_data));
            old?.Dispose();
            _iconKey = key;
        }
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    private static System.Drawing.Icon MakeIcon(string text, Brush background)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRoundedRectangle(background, null, new(0, 0, 32, 32), 7, 7);
            var foreground = background is SolidColorBrush b && (b.Color.R * 3 + b.Color.G * 6 + b.Color.B) > 1550 ? Brushes.Black : Brushes.White;
            var fmt = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                text.Length > 2 ? 17 : 23, foreground, 1);
            dc.DrawText(fmt, new((32 - fmt.Width) / 2, (31 - fmt.Height) / 2));
        }
        var img = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        img.Render(visual);
        using var buf = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(img));
        encoder.Save(buf);
        buf.Position = 0;
        using var bitmap = new System.Drawing.Bitmap(buf);
        nint handle = bitmap.GetHicon();
        try { using var icon = System.Drawing.Icon.FromHandle(handle); return (System.Drawing.Icon)icon.Clone(); }
        finally { DestroyIcon(handle); }
    }

    private void LocateCard()
    {
        var area = SystemParameters.WorkArea;
        double anchorX = area.Right, anchorY = area.Bottom;
        if (!_onlyTray && _place is { } pos)
        {
            anchorX = (pos.X + pos.Width) / pos.Scale;
            anchorY = pos.Y / pos.Scale;
        }
        _card.Left = Math.Max(area.Left, Math.Min(area.Right - _card.Width, anchorX - _card.Width + 13));
        _card.Top = Math.Clamp(anchorY - _card.Height + 2, area.Top, Math.Max(area.Top, area.Bottom - _card.Height));
    }

    public void Show()
    {
        LocateCard();
        _card.Show();
        _detail.InvalidateVisual();
    }

    private void Toggle()
    {
        if (_card.IsVisible) HideCard(); else Show();
    }

    private void HideCard()
    {
        _selection = -1; _hot = 0; _hint = null; _detail.ToolTip = null;
        _card.Hide();
    }

    private void Menu()
    {
        _menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        _menu.IsOpen = true;
    }

    private void PointAt(Point pt)
    {
        int pick = -1;
        if (pt.Y is >= Display.BarsY - 4 and < Display.BarsY + 18 && pt.X is >= 20 and < 320)
        {
            int index = (int)((pt.X - 20) / 15) + _data.History.Length - MonitorState.Capacity;
            if (index >= 0 && index < _data.History.Length) pick = index;
        }
        int hot = pt.Y is >= 345 and <= 383 ? pt.X switch { >= 13 and <= 86 => 1, >= 90 and <= 140 => 2, >= 190 and <= 322 => 3, _ => 0 } : 0;
        string? hint = pt.Y is >= 180 and <= 250 && _data.Latest is { } sample ?
            $"请求   {sample.Requested ?? "未知"}\n返回   {sample.Returned ?? "未提供"}\n首事件   {Display.Latency(sample.FirstEvent)}" : null;
        if (_hint != hint) { _detail.ToolTip = hint; _hint = hint; }
        if (pick == _selection && hot == _hot) return;
        _selection = pick; _hot = hot;
        _detail.Cursor = hot > 0 ? Cursors.Hand : Cursors.Arrow;
        _detail.InvalidateVisual();
    }

    private void Click(Point pt)
    {
        PointAt(pt);
        switch (_hot)
        {
            case 1: Refresh(); break;
            case 2: Menu(); break;
            case 3: CopyCommand(); break;
            default: HideCard(); break;
        }
    }

    private void CopyCommand()
    {
        try
        {
            Clipboard.SetText(Codex.LaunchCommand);
            _copyUntil = Environment.TickCount64 + 2000;
            _detail.InvalidateVisual();
        }
        catch (COMException) { MessageBox.Show(Codex.LaunchCommand, "Codex Monitor"); }
    }
    private void Refresh()
    {
        if (Environment.TickCount64 < _refreshUntil) return;
        _refreshUntil = Environment.TickCount64 + 2400;
        _quota.Refresh();
        _detail.InvalidateVisual();
    }

    private ContextMenu CreateMenu()
    {
        var menu = new ContextMenu { Padding = new Thickness(4), FontSize = 13, MinWidth = 178 };
        MenuItem Add(string title, Action click)
        {
            var item = new MenuItem { Header = title, Padding = new Thickness(8, 5, 12, 5) };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
            return item;
        }
        Add("查看详情", () => Show());
        Add("复制启动命令", CopyCommand);
        Add("刷新额度", Refresh);
        menu.Items.Add(new Separator());
        var integration = PowerShellIntegration.Current();
        MenuItem registration = new();
        registration = Add("注册 PowerShell 环境", () =>
        {
            try
            {
                bool enable = registration.IsChecked;
                integration.Set(enable);
                MessageBox.Show(enable
                    ? "已注册。请新开 PowerShell 7 窗口，照常输入 codex。网关未运行时直接使用原版 CLI。"
                    : "已移除集成配置。新开的 PowerShell 7 窗口将直接使用原版 CLI。",
                    "Codex Monitor");
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "未能更改 PowerShell 配置"); }
        });
        registration.IsCheckable = true;
        var mode = Add("仅使用托盘图标", () =>
        {
            _onlyTray = !_onlyTray;
            if (!_onlyTray) { _nextMeasure = 0; _place = null; }
            HideCard(); Arrange();
        });
        var auto = Add("开机启动", () =>
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(AutoKey);
                if (key.GetValue("CodexMonitor") != null) key.DeleteValue("CodexMonitor", false);
                else key.SetValue("CodexMonitor", "\"" + Environment.ProcessPath + "\" --background");
            }
            catch { MessageBox.Show("无法更改当前用户的启动项。", "Codex Monitor"); }
        });
        menu.Items.Add(new Separator());
        Add("退出", () =>
        {
            if (_state.Read().Active > 0 && MessageBox.Show("还有请求正在运行。退出会中断这些请求，仍要退出吗？",
                "Codex Monitor", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            _exit();
        });
        menu.Opened += (_, _) =>
        {
            try
            {
                registration.IsChecked = integration.Registered;
                registration.Header = registration.IsChecked ? "取消注册 PowerShell 环境" : "注册 PowerShell 环境";
                registration.IsEnabled = true;
                registration.ToolTip = "仅修改当前用户的 PowerShell 7 控制台配置";
            }
            catch (Exception ex)
            {
                registration.IsEnabled = false;
                registration.Header = "PowerShell 配置不可用";
                registration.ToolTip = ex.Message;
            }
            mode.IsChecked = _onlyTray;
            try { using var key = Registry.CurrentUser.OpenSubKey(AutoKey); auto.IsChecked = key?.GetValue("CodexMonitor") != null; }
            catch { auto.IsEnabled = false; }
        };
        return menu;
    }

    public void Dispose()
    {
        _disposed = true;
        _tick.Stop();
        _tray.Visible = false;
        _tray.Icon?.Dispose();
        _tray.Dispose();
        _strip.Close();
        _card.Close();
    }
}
