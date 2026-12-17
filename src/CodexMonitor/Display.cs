using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace CodexMonitor;

// All coordinates are device-independent. The same renderer is used in the live window and the preview tests.
internal sealed class Palette(bool dark)
{
    public bool Dark => dark;
    public Brush Paper { get; } = Ink(dark ? "#182027" : "#FBFCFD");
    public Brush Panel { get; } = Ink(dark ? "#212C34" : "#EFF4F6");
    public Brush Line { get; } = Ink(dark ? "#344149" : "#DCE4E9");
    public Brush Text { get; } = Ink(dark ? "#F3F7FB" : "#152735");
    public Brush Muted { get; } = Ink(dark ? "#A8BAC7" : "#536878");
    public Brush Accent { get; } = Ink(dark ? "#52E6C1" : "#007765");
    public Brush Good { get; } = Ink(dark ? "#48CDB0" : "#078376");
    public Brush Soft { get; } = Ink(dark ? "#173C38" : "#DDF4EE");
    public Brush Warn { get; } = Ink(dark ? "#FFC673" : "#AE5800");
    public Brush Bad { get; } = Ink(dark ? "#FF8F93" : "#C0374B");
    public Brush Live { get; } = Ink(dark ? "#74B9FF" : "#1766BA");
    public Brush Idle { get; } = Ink(dark ? "#41515E" : "#CDD9DF");
    public Brush Strip { get; } = Ink(dark ? "#94121D24" : "#87FFFFFF");
    public Brush Hover { get; } = Ink(dark ? "#EC25313A" : "#ECFFFFFF");
    public Brush Slot { get; } = Ink(dark ? "#66ACC1CB" : "#52476172");

    public Brush Usage(Snapshot s) => s.Stale ? Muted : s.Quota?.Allowed == false || s.Window?.Remaining <= 10 ? Bad :
        s.Window?.Remaining <= 25 ? Warn : Accent;

    public Brush Health(RequestSample? r) => r?.Outcome switch
    {
        null => Idle,
        Result.Running => Live,
        Result.Complete => r.Slow ? Warn : Good,
        Result.Unverified or Result.Cancelled => Muted,
        Result.Limited or Result.Incomplete => Warn,
        _ => Bad
    };
    public Brush Comparison(RequestSample r) => r.Comparison switch
    {
        Match.Exact => Accent,
        Match.Alias => Live,
        Match.Different => Bad,
        _ => Muted
    };

    private static SolidColorBrush Ink(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    public static bool IsDark()
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 1) is 0; }
        catch { return false; }
    }
}

internal static class Display
{
    private static readonly FontFamily Family = new("Segoe UI, Microsoft YaHei UI");
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("zh-CN");
    public const double CardWidth = 338;
    public const double CardHeight = 390;
    public const double BarsY = 292;

    public static string Percent(Snapshot s) => s.Window is { } w ? $"{w.Remaining}%" : "—";
    public static string TimeLeft(QuotaWindow? w, bool full = false, DateTimeOffset? now = null)
    {
        if (w?.Reset is not { } reset) return full ? "重置时间未知" : "—";
        var t = reset - (now ?? DateTimeOffset.Now);
        if (t <= TimeSpan.Zero) return full ? "等待额度更新" : "待更新";
        if (full)
            return t.TotalDays >= 1 ? $"{t.Days} 天 {t.Hours} 小时 {t.Minutes} 分" :
                t.TotalHours >= 1 ? $"{t.Hours} 小时 {t.Minutes} 分" : $"{t.Minutes} 分 {t.Seconds} 秒";
        return t.TotalDays >= 1 ? $"{t.Days}d {t.Hours}h" :
            t.TotalHours >= 1 ? $"{t.Hours}h {t.Minutes}m" : $"{t.Minutes}m {t.Seconds}s";
    }

    public static string Latency(TimeSpan? t) => t switch
    {
        null => "—", { TotalMilliseconds: < 1000 } v => $"{v.TotalMilliseconds:F0} ms",
        { TotalSeconds: < 60 } v => $"{v.TotalSeconds:F2} s", { } v => $"{(int)v.TotalMinutes}m {v.Seconds}s"
    };

    public static string Verdict(RequestSample r) => r.Comparison switch
    {
        Match.Exact => "模型一致",
        Match.Alias => "版本标识",
        Match.Different => "模型不同",
        _ => r.Outcome == Result.Running ? "校验中" : "未验证"
    };

    public static string Status(RequestSample? r) => r?.Outcome switch
    {
        Result.Complete => r.Slow ? "响应较慢" : "已完成",
        Result.Running => "响应中",
        Result.Limited => "限流",
        Result.Cancelled => "已取消",
        Result.Interrupted => "连接中断",
        Result.Incomplete => "未完成",
        Result.Failed => "失败",
        Result.Unverified => "未确认",
        _ => "等待请求"
    };

    private static string Compact(string model, bool wide)
    {
        string label = model.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase) ? (wide ? "GPT-" : "") + model[4..] : model;
        return label.Replace("-astra", wide ? "-Astra" : " Astra", StringComparison.OrdinalIgnoreCase)
                    .Replace("-sol", wide ? "-Sol" : " Sol", StringComparison.OrdinalIgnoreCase);
    }

    private static void Symbol(DrawingContext dc, Brush ink, double x, double y, Match verdict, bool busy)
    {
        var pen = PenFor(ink, 1.65);
        if (busy)
        {
            dc.DrawEllipse(null, pen, new(x, y), 4.3, 4.3);
            dc.DrawLine(pen, new(x, y), new(x, y - 2.3));
            dc.DrawLine(pen, new(x, y), new(x + 2, y + 1));
        }
        else if (verdict == Match.Exact)
        {
            dc.DrawLine(pen, new(x - 4, y), new(x - 1, y + 3));
            dc.DrawLine(pen, new(x - 1, y + 3), new(x + 4.3, y - 3.5));
        }
        else if (verdict == Match.Different)
        {
            dc.DrawEllipse(ink, null, new(x, y), 5.8, 5.8);
            dc.DrawLine(PenFor(Brushes.White, 1.4), new(x, y - 3.1), new(x, y + .5));
            dc.DrawEllipse(Brushes.White, null, new(x, y + 2.8), .85, .85);
        }
        else if (verdict == Match.Alias)
        {
            dc.DrawLine(pen, new(x - 3, y - 1.7), new(x + 3, y - 1.7));
            dc.DrawLine(pen, new(x - 3, y + 1.7), new(x + 3, y + 1.7));
        }
        else dc.DrawLine(pen, new(x - 3, y), new(x + 3, y));
    }

    private static Pen PenFor(Brush ink, double n) => new(ink, n) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

    private sealed class Painter(DrawingContext dc, double dpi)
    {
        public void Text(string text, double x, double middle, double size, Brush color, int weight = 400,
            double width = 0, bool right = false)
        {
            if (string.IsNullOrEmpty(text)) return;
            var typeface = new Typeface(Family, FontStyles.Normal, FontWeight.FromOpenTypeWeight(weight), FontStretches.Normal);
            bool cjk = text.Any(c => c >= 0x3400 && c <= 0x9fff);
            if (cjk && size >= 10.75 && size <= 12.5) size = Math.Max(12, size + .5);
            var line = new FormattedText(text, Culture, FlowDirection.LeftToRight, typeface, size, color, null,
                cjk ? TextFormattingMode.Ideal : TextFormattingMode.Display, dpi)
            { MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
            if (width > 0 && line.Width > width) line.MaxTextWidth = width;
            dc.DrawText(line, new Point(Math.Round((x - (right ? line.Width : 0)) * dpi) / dpi,
                Math.Round((middle - line.Height / 2) * dpi) / dpi));
        }

        public void Box(Brush brush, double x, double y, double width, double height, double radius = 0, Pen? edge = null)
        {
            dc.DrawRoundedRectangle(brush, edge, new Rect(x, y, width, height), radius, radius);
        }
    }

    public static void DrawStrip(DrawingContext dc, Snapshot s, Palette p, double width, double height, double dpi, bool hover)
    {
        var g = new Painter(dc, dpi);
        var r = s.Latest;
        bool wide = width >= 118, tiny = width < 78;
        double pad = wide ? 9 : tiny ? 4 : 5;
        double right = width - pad;
        g.Box(hover ? p.Hover : p.Strip, 0, 0, width, height, 6);
        double top = height * .237, second = height * .607;
        string percent = Percent(s);
        g.Text(percent, pad, top, wide ? 16 : (percent.Length >= 4 ? (tiny ? 10.5 : 12) : tiny ? 12 : 14), p.Usage(s), 700);
        string left = s.Stale ? "待更新" : TimeLeft(s.Window);
        if (tiny) left = s.Stale ? "!" : left.Split(' ')[0];
        else if (width < 92 && left.Length > 6) left = left.Replace(" ", "");
        g.Text(left, right, top + 0.5, wide ? 12 : tiny ? 10 : 11, s.Stale ? p.Warn : p.Muted, 600,
            width - pad * 2 - (tiny ? 26 : 31), true);

        if (s.GatewayError != null) g.Text("网关离线", pad, second, 11, p.Bad, 600, width - pad * 2);
        else if (r is null)
        {
            g.Text("Codex", pad, second, wide ? 13 : 11.5, p.Text, 600);
            dc.DrawEllipse(s.Running ? p.Good : p.Idle, null, new(right - 3, second + 0.5), 2.7, 2.7);
            if (wide) g.Text(s.Running ? "待机" : "启动中", right - 10, second, 11, p.Muted, 400, 44, true);
        }
        else
        {
            string label = Compact(r.Requested ?? r.Returned ?? "未知", wide);
            if (width < 72) label = label.Replace(" Astra", "A").Replace(" Sol", "S");
            g.Text(label, pad, second, wide ? 12.25 : 11.25, p.Text, 600, width - 2 * pad - 14);
            bool busy = r.Outcome == Result.Running && r.Comparison == Match.Unknown;
            Symbol(dc, busy ? p.Live : p.Comparison(r), right - 5, second + .4, r.Comparison, busy);
        }

        // Align each bar to physical pixels, including fractional desktop scale factors.
        int first = (int)Math.Round(pad * dpi), len = (int)Math.Round(right * dpi) - first;
        int count = Math.Min(MonitorState.Capacity, len / 3);
        for (int i = 0; i < count; i++)
        {
            int index = i + s.History.Length - count;
            var item = index < 0 ? null : s.History[index];
            int l = first + i * (len + 1) / count, end = first + (i + 1) * (len + 1) / count - 1;
            double h = Math.Round((item == null ? 2 : 3) * dpi) / dpi;
            g.Box(item == null ? p.Slot : p.Health(item), l / dpi, Math.Round((height - 4) * dpi) / dpi - h, (end - l) / dpi, h, .55);
        }
    }

    public static void Logo(DrawingContext dc, Palette p, double x, double y, double size)
    {
        dc.PushTransform(new TranslateTransform(x, y));
        dc.PushTransform(new ScaleTransform(size / 28, size / 28));
        dc.DrawRoundedRectangle(p.Accent, null, new(0, 0, 28, 28), 8, 8);
        var pen = PenFor(p.Paper, 2.15);
        dc.DrawLine(pen, new(6.8, 9), new(12, 14));
        dc.DrawLine(pen, new(12, 14), new(6.8, 19));
        dc.DrawLine(pen, new(14.8, 19), new(21, 19));
        dc.Pop(); dc.Pop();
    }

    public static void DrawCard(DrawingContext dc, Snapshot s, Palette p, double dpi, int selected, int hover,
        bool copied = false, bool refreshing = false, DateTimeOffset? now = null)
    {
        var g = new Painter(dc, dpi);
        const double right = CardWidth - 20, full = CardWidth - 40;
        var time = now ?? DateTimeOffset.Now;
        var current = selected >= 0 && selected < s.History.Length ? s.History[selected] : s.Latest;
        g.Box(p.Paper, .5, .5, CardWidth - 1, CardHeight - 1, 15, new Pen(p.Line, 1));
        Logo(dc, p, 20, 15, 26);
        g.Text("Codex Monitor", 55, 27, 15, p.Text, 650);
        dc.DrawEllipse(s.Running ? p.Good : s.GatewayError != null ? p.Bad : p.Idle, null, new(right - 56, 28), 3, 3);
        g.Text(s.Running ? "网关在线" : s.GatewayError != null ? "网关离线" : "启动中", right, 27, 11.5, p.Muted, 500, 50, true);

        var window = s.Window;
        g.Box(p.Panel, 14, 55, 310, 96, 10);
        g.Text(window == null ? "Codex 额度" : $"{window.Label} · 剩余额度", 26, 73, 11.5, p.Muted, 500);
        var reset = window?.Reset;
        string deadline = reset == null ? "重置时间未知" : $"{reset.Value.ToLocalTime():MM/dd HH:mm} 重置";
        if (s.Quota?.Allowed == false) deadline = "常规额度受限";
        g.Text(s.QuotaError ?? deadline, 312, 73, 11.5, s.Stale || s.Quota?.Allowed == false ? p.Warn : p.Muted, 400, 188, true);
        g.Text(Percent(s), 25, 101, 29, p.Usage(s), 650);
        string when = window == null ? s.QuotaError == null ? "正在读取额度" : "等待重试" : TimeLeft(window, true, time);
        g.Text(when, 312, 102, 14, p.Text, 600, 187, true);
        g.Box(p.Idle, 26, 122, 286, 5, 2.5);
        if (window?.Remaining > 0) g.Box(p.Usage(s), 26, 122, 286 * window.Remaining / 100d, 5, 2.5);
        string detail = s.Quota?.Windows.Skip(1).FirstOrDefault() is { } other
            ? $"{other.Label}  ·  剩余 {other.Remaining}%  ·  {TimeLeft(other, false, time)}{(other.Reset > time ? " 后重置" : "")}"
            : s.Quota is { } q ? $"{q.ReadAt:HH:mm} 更新" : "Codex CLI";
        g.Text(detail, 26, 138, 10.75, p.Muted, 400, 280);

        string title = current is null ? "最近请求" :
            $"{(selected >= 0 ? "历史请求" : "最近请求")}   {current.Started:HH:mm:ss}    {(current.Transport == Transport.WebSocket ? "WS" : "SSE")}";
        g.Text(title, 20, 172, 11.5, p.Muted, 500, 210);
        if (current is not null)
        {
            Brush verdict = p.Comparison(current);
            Symbol(dc, verdict, right - 58, 172, current.Comparison, current.Outcome == Result.Running && current.Returned == null);
            g.Text(Verdict(current), right, 172, 11.5, verdict, 600, 55, true);
            g.Text(current.Requested == null ? "请求模型未知" : Compact(current.Requested, true), 20, 195, 16, p.Text, 600, full);
            string received = current.Returned ?? (current.Outcome == Result.Running ? "等待响应" : "未提供模型标识");
            g.Text($"返回   {received}", 20, 216, 11.5, current.Comparison == Match.Different ? p.Bad : p.Muted, 400, full);
            var elapsed = current.Outcome == Result.Running ? time - current.Started : current.Duration;
            g.Text(current.Reason ?? Status(current), 20, 239, 12, p.Health(current), 600, 99);
            g.Text($"首次输出  {Latency(current.FirstOutput)}", 108, 239, 11.5, p.Muted, 500, 115);
            g.Text($"耗时  {Latency(elapsed)}", right, 239, 11.5, p.Muted, 500, 94, true);
        }
        else
        {
            g.Text(s.GatewayError ?? "等待首次请求", 20, 200, 16, s.GatewayError == null ? p.Text : p.Bad, 600, full);
            g.Text(s.GatewayError == null ? "复制下方命令，在 PowerShell 中启动 Codex" : "请检查端口或重新启动监控工具",
                20, 226, 12, p.Muted, 400, full);
        }
        g.Box(p.Line, 20, 257, full, 1);
        g.Text("响应健康度", 20, 276, 12, p.Text, 600);
        string score = s.Total == 0 ? "暂无样本" : $"成功 {s.Completed} / {s.Total}     {s.Health}";
        g.Text(score, right, 276, 12, s.Total == 0 ? p.Muted : p.Text, 600, 195, true);
        for (int i = 0; i < MonitorState.Capacity; i++)
        {
            int j = i + s.History.Length - MonitorState.Capacity;
            var entry = j < 0 ? null : s.History[j];
            bool focus = entry != null && j == selected;
            double h = focus ? 20 : entry == null ? 10 : 14;
            g.Box(p.Health(entry), 20 + i * 15, BarsY + 7 - h / 2, 12.5, h, 3);
        }
        g.Text(selected >= 0 ? "移开鼠标返回最新请求" : "最近 20 次  ·  悬停查看详情", 20, 322, 11, p.Muted, 400, 211);
        g.Text("最新 →", right, 322, 11, p.Muted, 500, 64, true);
        g.Box(p.Line, 20, 339, full, 1);
        if (hover == 1) g.Box(p.Panel, 13, 349, 73, 30, 6);
        if (hover == 2) g.Box(p.Panel, 90, 349, 46, 30, 6);
        g.Text(refreshing ? "刷新中…" : "刷新额度", 21, 364, 12, p.Muted, 500);
        g.Text("菜单", 101, 364, 12, p.Muted, 500);
        g.Box(hover == 3 ? p.Accent : p.Soft, 190, 348, 132, 32, 7);
        var buttonInk = hover == 3 ? p.Paper : p.Accent;
        var pen = PenFor(buttonInk, 1.4);
        dc.DrawRoundedRectangle(null, pen, new(206, 357, 9, 11), 1.5, 1.5);
        dc.DrawRoundedRectangle(hover == 3 ? p.Accent : p.Soft, pen, new(209, 360, 9, 11), 1.5, 1.5);
        g.Text(copied ? "命令已复制" : "复制启动命令", 228, 364, 12, buttonInk, 600, 90);
    }
}
