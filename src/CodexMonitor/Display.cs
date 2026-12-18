using System.Drawing;
using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace CodexMonitor;

// All coordinates are device-independent.
internal sealed class Palette(bool dark)
{
    public bool Dark => dark;
    public Color Paper { get; } = Ink(dark ? "#182027" : "#FBFCFD");
    public Color Panel { get; } = Ink(dark ? "#212C34" : "#EFF4F6");
    public Color Line { get; } = Ink(dark ? "#344149" : "#DCE4E9");
    public Color Text { get; } = Ink(dark ? "#F3F7FB" : "#152735");
    public Color Muted { get; } = Ink(dark ? "#A8BAC7" : "#536878");
    public Color Accent { get; } = Ink(dark ? "#52E6C1" : "#007765");
    public Color Good { get; } = Ink(dark ? "#48CDB0" : "#078376");
    public Color Soft { get; } = Ink(dark ? "#173C38" : "#DDF4EE");
    public Color Warn { get; } = Ink(dark ? "#FFC673" : "#AE5800");
    public Color Mismatch { get; } = Ink(dark ? "#FFDA55" : "#926300");
    public Color Bad { get; } = Ink(dark ? "#FF8F93" : "#C0374B");
    public Color Live { get; } = Ink(dark ? "#74B9FF" : "#1766BA");
    public Color Idle { get; } = Ink(dark ? "#41515E" : "#CDD9DF");
    public Color Strip { get; } = Ink(dark ? "#94121D24" : "#87FFFFFF");
    public Color Slot { get; } = Ink(dark ? "#66ACC1CB" : "#52476172");

    public Color Usage(Snapshot s) => s.Stale ? Muted : s.Quota?.Allowed == false || s.Window?.Remaining <= 10 ? Bad :
        s.Window?.Remaining <= 25 ? Warn : Accent;

    public Color Health(RequestSample? r) => r?.Outcome switch
    {
        null => Idle,
        Result.Running => Live,
        Result.Complete => r.Slow ? Warn : Good,
        Result.Unverified or Result.Cancelled => Muted,
        Result.Limited or Result.Incomplete => Warn,
        _ => Bad
    };
    public Color Comparison(RequestSample r) => r.Comparison switch
    {
        Match.Exact => Accent,
        Match.Alias => Live,
        Match.Different => Mismatch,
        _ => Muted
    };

    private static Color Ink(string hex) => Color.FromArgb(unchecked((int)(Convert.ToUInt32(hex[1..], 16) |
        (hex.Length == 7 ? 0xff000000u : 0u))));

    public static bool IsDark()
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 1) is 0; }
        catch { return false; }
    }
}

internal static class Display
{
    public const double CardWidth = 338;
    public const double AccountHeight = 24;
    public const int UsageHeight = 112;
    public const double CardHeight = 390 + AccountHeight + UsageHeight;
    public const double CardRadius = 9;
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

    private static void Symbol(Graphics dc, Color ink, double x, double y, Match verdict, bool busy)
    {
        using var pen = PenFor(ink, 1.65);
        if (busy)
        {
            dc.DrawEllipse(pen, (float)x - 4.3f, (float)y - 4.3f, 8.6f, 8.6f);
            Line(dc, pen, x, y, x, y - 2.3);
            Line(dc, pen, x, y, x + 2, y + 1);
        }
        else if (verdict == Match.Exact)
        {
            Line(dc, pen, x - 4, y, x - 1, y + 3);
            Line(dc, pen, x - 1, y + 3, x + 4.3, y - 3.5);
        }
        else if (verdict == Match.Different)
        {
            Dot(dc, ink, x, y, 5.8);
            using var white = PenFor(Color.White, 1.4);
            Line(dc, white, x, y - 3.1, x, y + .5);
            Dot(dc, Color.White, x, y + 2.8, .85);
        }
        else if (verdict == Match.Alias)
        {
            Line(dc, pen, x - 3, y - 1.7, x + 3, y - 1.7);
            Line(dc, pen, x - 3, y + 1.7, x + 3, y + 1.7);
        }
        else Line(dc, pen, x - 3, y, x + 3, y);
    }

    internal static Pen PenFor(Color ink, double n) => new(ink, (float)n)
    { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };

    internal static void Line(Graphics dc, Pen pen, double x, double y, double x2, double y2) =>
        dc.DrawLine(pen, (float)x, (float)y, (float)x2, (float)y2);

    internal static void Dot(Graphics dc, Color color, double x, double y, double r)
    {
        using var brush = new SolidBrush(color);
        dc.FillEllipse(brush, (float)(x - r), (float)(y - r), (float)(2 * r), (float)(2 * r));
    }

    internal sealed class Painter(Graphics dc)
    {
        public double Text(string text, double x, double middle, double size, Color color, int weight = 400,
            double width = 0, bool right = false)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            bool cjk = text.Any(c => c is >= '\u3400' and <= '\u9fff');
            if (cjk && size >= 10.75 && size <= 12.5) size = Math.Max(12, size + .5);
            using var font = new Font(cjk ? "Microsoft YaHei UI" : "Segoe UI", (float)size,
                weight >= 600 ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(color);
            using var format = StringFormat.GenericTypographic;
            format.FormatFlags = StringFormatFlags.NoWrap;
            format.Trimming = StringTrimming.EllipsisCharacter;
            format.LineAlignment = StringAlignment.Center;
            var length = dc.MeasureString(text, font, PointF.Empty, format).Width;
            if (width > 0) length = Math.Min(length, (float)width);
            var rect = new RectangleF((float)(right ? x - length : x), (float)(middle-size), length + 1, (float)(size * 2));
            dc.DrawString(text, font, brush, rect, format);
            return length;
        }

        public void Box(Color color, double x, double y, double width, double height, double radius = 0, Color? edge = null)
        {
            if (width <= 0 || height <= 0) return;
            var rect = new RectangleF((float)x, (float)y, (float)width, (float)height);
            using var brush = new SolidBrush(color);
            if (radius <= 0) { dc.FillRectangle(brush, rect); return; }
            float r = (float)Math.Min(radius, Math.Min(width, height) / 2);
            var corner = new SizeF(r, r);
            dc.FillRoundedRectangle(brush, rect, corner);
            if (edge is { } border)
            {
                using var pen = new Pen(border);
                dc.DrawRoundedRectangle(pen, rect, corner);
            }
        }
    }

    public static void DrawStrip(Graphics dc, Snapshot s, Palette p, double width, double height, double dpi)
    {
        var g = new Painter(dc);
        var r = s.Latest;
        bool wide = width >= 118, tiny = width < 78;
        double pad = wide ? 9 : tiny ? 4 : 5;
        double right = width - pad;
        dc.Clear(p.Strip);
        double top = height * .237, second = height * .607;
        string percent = Percent(s);
        double usageWidth = g.Text(percent, pad, top, wide ? 16 : (percent.Length >= 4 ? (tiny ? 10.5 : 12) : tiny ? 12 : 14), p.Usage(s), 700);
        string left = s.Stale ? "待更新" : TimeLeft(s.Window);
        if (tiny) left = s.Stale ? "!" : left.Split(' ')[0];
        else if (width < 92 && left.Length > 6) left = left.Replace(" ", "");
        double resetWidth = g.Text(left, right, top + 0.5, wide ? 12 : tiny ? 10 : 11, s.Stale ? p.Warn : p.Muted, 600,
            width - pad * 2 - (tiny ? 26 : 31), true);

        if (s.Active > 0)
        {
            double gap = right - resetWidth - pad - usageWidth;
            double badge = s.Active < 10 ? 40 : 46;
            if (gap >= badge + 8)
            {
                double x = Math.Round(pad + usageWidth + (gap - badge) / 2);
                g.Box(p.Soft, x, top - 8, badge, 16, 5);
                g.Text(s.Active > 99 ? "并发 99+" : $"并发 {s.Active}", x + 5, top, 10.5, p.Accent, 600, badge - 8);
            }
        }

        if (s.GatewayError != null) g.Text(s.Running ? "服务异常" : "网关离线", pad, second, 11, p.Bad, 600, width - pad * 2);
        else if (r is null)
        {
            g.Text("Codex", pad, second, wide ? 13 : 11.5, p.Text, 600);
            Dot(dc, s.Running ? p.Good : p.Idle, right - 3, second + 0.5, 2.7);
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

    private static void Logo(Graphics dc, Palette p, double x, double y, double size)
    {
        var saved = dc.Save();
        dc.TranslateTransform((float)x, (float)y);
        dc.ScaleTransform((float)size / 28, (float)size / 28);
        new Painter(dc).Box(p.Accent, 0, 0, 28, 28, 8);
        using var pen = PenFor(p.Paper, 2.15);
        Line(dc, pen, 6.8, 9, 12, 14);
        Line(dc, pen, 12, 14, 6.8, 19);
        Line(dc, pen, 14.8, 19, 21, 19);
        dc.Restore(saved);
    }

    private static string Dollars(decimal cost) => cost is > 0 and < .000001m ? "<$0.000001" : $"${cost:0.00####}";

    private static void DrawUsage(Painter g, Palette p, RequestSample? current, UsageTotals totals)
    {
        var usage = current?.Usage;
        g.Box(p.Panel, 14, 256, 310, 99, 6);
        g.Text(usage == null ? "Tokens  —" : $"Tokens  {usage.Total:N0}", 26, 273, 12, p.Text, 600, 144);
        string estimate = current?.Cost is decimal cost ? Dollars(cost) : usage == null ? "—" : "费率未知";
        g.Text($"API 估算  {estimate}", 312, 273, 12, p.Accent, 600, 141, true);
        void Column(int x, string name, int? number)
        {
            g.Text(name, x, 295, 11, p.Muted, 400);
            g.Text(number?.ToString("N0") ?? "—", x, 312, 13, p.Text, 600, 68);
        }
        Column(26, "输入", usage?.Input);
        Column(100, "缓存命中", usage?.Cached);
        Column(177, "输出", usage?.Output);
        Column(251, "推理", usage?.Reasoning);
        g.Box(p.Line, 26, 324, 286, 1);
        g.Text($"本次启动  {totals.Tokens:N0} tokens", 26, 340, 11, p.Muted, 500, 174);
        string sum = totals.Priced == 0 ? "—" : Dollars(totals.Cost);
        string label = totals.Priced < totals.Measured ? "部分估算" : "合计估算";
        g.Text($"{label}  {sum}", 312, 340, 11, p.Muted, 500, 122, true);
    }

    public static void DrawCard(Graphics dc, Snapshot s, Palette p, int selected, int hover,
        bool refreshing = false)
    {
        var g = new Painter(dc);
        const double right = CardWidth - 20, full = CardWidth - 40;
        var time = DateTimeOffset.Now;
        var current = selected >= 0 && selected < s.History.Length ? s.History[selected] : s.Latest;
        g.Box(p.Paper, .5, .5, CardWidth - 1, CardHeight - 1, CardRadius, p.Line);
        Logo(dc, p, 20, 15, 26);
        g.Text("Codex Monitor", 55, 27, 15, p.Text, 650);
        const double statusRight = CardWidth - 50;
        Dot(dc, s.Running ? p.Good : s.GatewayError != null ? p.Bad : p.Idle,
            statusRight - (s.Running ? 103 : 56), 28, 3);
        g.Text(s.Running ? $"WS {s.WebSockets}  ·  并发 {s.Active}" : s.GatewayError != null ? "网关离线" : "启动中",
            statusRight, 27, 11.5, p.Muted, 500, 95, true);

        g.Text("登录账号", 20, 54, 11.5, p.Muted, 500);
        g.Text(s.Account ?? (s.Quota == null && s.QuotaError == null ? "正在读取…" : "暂不可用"),
            right, 54, 12, p.Text, 500, full - 62, true);
        var saved = dc.Save();
        dc.TranslateTransform(0, (float)AccountHeight);
        var window = s.Window;
        g.Box(p.Panel, 14, 55, 310, 96, 6);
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
            Color verdict = p.Comparison(current);
            Symbol(dc, verdict, right - 58, 172, current.Comparison, current.Outcome == Result.Running && current.Returned == null);
            g.Text(Verdict(current), right, 172, 11.5, verdict, 600, 55, true);
            var speed = current.OutputRate;
            g.Text(current.Requested == null ? "请求模型未知" : Compact(current.Requested, true),
                20, 195, 16, p.Text, 600, speed == null ? full : 202);
            if (speed != null) g.Text($"{speed:0.0} tok/s", right, 195, 12, p.Muted, 500, 92, true);
            g.Text($"思考强度  {current.Effort ?? "未提供"}", 20, 216, 12, p.Muted, 500, 129);
            if (current.Comparison == Match.Different)
                g.Text($"返回  {current.Returned}", right, 216, 12, p.Mismatch, 600, 167, true);
            var elapsed = current.Outcome == Result.Running ? time - current.Started : current.Duration;
            g.Text(current.Reason ?? Status(current), 20, 239, 12, p.Health(current), 600, 99);
            g.Text($"首次输出  {Latency(current.FirstOutput)}", 108, 239, 11.5, p.Muted, 500, 115);
            g.Text($"耗时  {Latency(elapsed)}", right, 239, 11.5, p.Muted, 500, 94, true);
        }
        else
        {
            g.Text(s.GatewayError ?? "等待首次请求", 20, 200, 16, s.GatewayError == null ? p.Text : p.Bad, 600, full);
            g.Text(s.GatewayError == null ? "重开终端后输入 codex" : s.Running ? "网关在线，正在重试共享服务" : "检查配置和登录状态后重启监控",
                20, 226, 12, p.Muted, 400, full);
        }
        DrawUsage(g, p, current, s.Totals);
        dc.TranslateTransform(0, UsageHeight);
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
        var status = s.GatewayError != null ? (s.Running ? "服务重试中" : "网关离线") : s.Running ? "网关已就绪" : "正在连接";
        var ink = s.GatewayError != null ? p.Warn : s.Running ? p.Good : p.Muted;
        Dot(dc, ink, 236, 364, 3);
        g.Text(status, right, 364, 12, ink, 600, 76, true);
        dc.Restore(saved);
    }
}
