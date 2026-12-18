using System.Drawing;
using static CodexMonitor.Display;

namespace CodexMonitor;

internal static class MenuSkin
{
    internal const int Width = 212, Height = 216;
    internal static readonly string[] Labels = ["查看详情", "刷新额度", "仅使用托盘图标", "开机启动", "退出"];
    private static readonly int[] Top = [7, 43, 90, 126, 173];

    internal static int Hit(Point pt)
    {
        if (pt.X is < 7 or >= Width - 7) return -1;
        for (int i = 0; i < Top.Length; i++)
            if (pt.Y >= Top[i] && pt.Y < Top[i] + 36) return i;
        return -1;
    }

    internal static void Draw(Graphics dc, Palette p, int hot, bool tray, bool auto)
    {
        var g = new Painter(dc);
        g.Box(p.Paper, .5, .5, Width - 1, Height - 1, 8, p.Line);
        g.Box(p.Line, 17, 84, Width - 34, 1);
        g.Box(p.Line, 17, 167, Width - 34, 1);
        for (int i = 0; i < Labels.Length; i++)
        {
            int y = Top[i] + 18;
            if (hot == i) g.Box(p.Panel, 7, Top[i], Width - 14, 36, 5);
            g.Text(Labels[i], 45, y, 13, p.Text);
            using var pen = PenFor(hot == i ? p.Accent : p.Muted, 1.45);
            var saved = dc.Save();
            dc.TranslateTransform(17, y - 9);
            switch (i)
            {
                case 0:
                    dc.DrawRoundedRectangle(pen, new RectangleF(2, 2, 14, 14), new SizeF(2, 2));
                    Line(dc, pen, 5, 12, 5, 9);
                    Line(dc, pen, 9, 12, 9, 6);
                    Line(dc, pen, 13, 12, 13, 8);
                    break;
                case 1:
                    dc.DrawArc(pen, 2, 2, 14, 14, 30, 310);
                    Line(dc, pen, 15.5, 3, 15.5, 7);
                    Line(dc, pen, 15.5, 7, 11.5, 7);
                    break;
                case 2:
                    dc.DrawPolygon(pen, new Point[] { new(1,10), new(4,4), new(14,4), new(17,10), new(17,14), new(1,14) });
                    dc.DrawLines(pen, new Point[] { new(1,10), new(6,10), new(8,12), new(10,12), new(12,10), new(17,10) });
                    break;
                case 3:
                    dc.DrawPolygon(pen, new Point[] { new(10,1), new(3,10), new(8,10), new(7,17), new(15,7), new(10,7) });
                    break;
                case 4:
                    Line(dc, pen, 9, 1, 9, 8);
                    dc.DrawArc(pen, 2, 2, 14, 14, -50, 280);
                    break;
            }
            dc.Restore(saved);
            if (i is 2 or 3)
            {
                bool on = i == 2 ? tray : auto;
                g.Box(on ? p.Accent : p.Idle, 165, y - 8.5, 30, 17, 8.5);
                Dot(dc, on ? p.Paper : Color.White, on ? 186.5 : 173.5, y, 6.5);
            }
        }
    }
}
