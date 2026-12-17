using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CodexMonitor;

internal static class VisualTests
{
    private static Snapshot Example(int mode)
    {
        var now = DateTimeOffset.Now;
        var window = new QuotaWindow(mode == 2 ? 9 : mode == 3 ? 100 : 59, 10080, now.AddHours(116).AddMinutes(40));
        var history = Enumerable.Range(0, 20).Select(i => new RequestSample(i, now.AddMinutes(i - 20), Transport.WebSocket,
            "gpt-6.3-astra", mode == 2 && i == 19 ? "gpt-6.3-sol" : "gpt-6.3-astra", i == 5 ? Result.Failed : Result.Complete,
            TimeSpan.FromSeconds(i == 11 ? 11 : 3.21), TimeSpan.FromMilliseconds(251),
            TimeSpan.FromMilliseconds(i == 11 ? 6120 : 823), null)).ToArray();
        return new(mode == 0 ? [] : history, null, 0, new([window], now, true), null, null, true);
    }

    public static void Export()
    {
        Directory.CreateDirectory("artifacts");
        var now = DateTimeOffset.Now;
        var preview = new DrawingVisual();
        using (var canvas = preview.RenderOpen())
        {
            for (int col = 0; col < 2; col++)
            {
                var style = new Palette(col == 1);
                var sample = Example(col + 1);
                canvas.PushTransform(new TranslateTransform(398 * col, 0));
                Color start = col == 0 ? Color.FromRgb(231, 241, 243) : Color.FromRgb(27, 43, 54);
                Color end = col == 0 ? Color.FromRgb(198, 219, 234) : Color.FromRgb(16, 25, 35);
                canvas.DrawRectangle(new LinearGradientBrush(start, end, 72), null, new(0, 0, 398, 484));
                canvas.PushTransform(new TranslateTransform(30, 25));
                Display.DrawCard(canvas, sample, style, 1, -1, 0, now: now);
                canvas.Pop();
                canvas.DrawRectangle(style.Strip, null, new(0, 436, 398, 48));
                canvas.PushTransform(new TranslateTransform(183, 438));
                Display.DrawStrip(canvas, sample, style, 85, 44, 1, false);
                canvas.Pop();
                var pen = new Pen(style.Muted, 1.35);
                canvas.DrawLine(pen, new(286, 462), new(291, 457));
                canvas.DrawLine(pen, new(291, 457), new(296, 462));
                for (int i = 0; i < 4; i++) canvas.DrawRoundedRectangle(style.Text, null, new(310 + i * 3.6, 463 - i * 2, 2.4, 3 + i * 2), .6, .6);
                var clock = new FormattedText($"{now:HH:mm}\n{now:yyyy/M/d}", System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12, style.Text, 1)
                { TextAlignment = TextAlignment.Right, LineHeight = 15 };
                canvas.DrawText(clock, new(388, 445));
                canvas.Pop();
            }
        }
        Png(preview, 796, 484, "artifacts/preview.png");
        foreach (bool dark in new[] { false, true })
        {
            var p = new Palette(dark);
            var art = new DrawingVisual();
            using (var dc = art.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(dark ? Color.FromRgb(34, 43, 54) : Color.FromRgb(216, 230, 240)), null, new(0, 0, 1090, 506));
                for (int i = 0; i < 3; i++)
                {
                    dc.PushTransform(new TranslateTransform(20 + 356 * i, 16));
                    Display.DrawCard(dc, Example(i), p, 1, -1, 0, now: now);
                    dc.Pop();
                }
                double x = 20;
                for (int i = 0; i < 4; i++)
                    foreach (int w in new[] { 84, 154 })
                    {
                        dc.PushTransform(new TranslateTransform(x, 436));
                        Display.DrawStrip(dc, Example(i), p, w, 44, 1, false);
                        dc.Pop();
                        x += w + 13;
                    }
            }
            Png(art, 1090, 506, "artifacts/" + (dark ? "dark" : "light") + ".png");
        }
        var logo = new DrawingVisual();
        using (var dc = logo.RenderOpen()) Display.Logo(dc, new(false), 0, 0, 256);
        Png(logo, 256, 256, "artifacts/logo.png");
        using var icon = new BinaryWriter(File.Create("artifacts/monitor.ico"));
        icon.Write((short)0);
        icon.Write((short)1);
        var sizes = new[] { 16, 24, 32, 48, 64, 128, 256 };
        icon.Write((short)sizes.Length);
        var buffers = new List<byte[]>();
        int offset = 6 + 16 * sizes.Length;
        foreach (int side in sizes)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) Display.Logo(dc, new(false), 0, 0, side);
            var bytes = Png(visual, side, side, null);
            icon.Write((byte)side); icon.Write((byte)side); icon.Write((short)0);
            icon.Write((short)1); icon.Write((short)32); icon.Write(bytes.Length);
            icon.Write(offset); offset += bytes.Length; buffers.Add(bytes);
        }
        foreach (byte[] bytes in buffers) icon.Write(bytes);
    }

    private static byte[] Png(DrawingVisual visual, int w, int h, string? file)
    {
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        enc.Save(stream);
        if (file != null) File.WriteAllBytes(file, stream.ToArray());
        return stream.ToArray();
    }
}
