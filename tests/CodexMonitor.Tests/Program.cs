using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using CodexMonitor;

internal static partial class Tests
{
    internal static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException("FAILED " + name);
        Console.WriteLine("OK   " + name);
    }

    [STAThread]
    private static int Main(string[] args)
    {
        Unit();
        ShellRegistration();
        if (args.Contains("--gateway")) Integration(args.Contains("--cli")).GetAwaiter().GetResult();
        if (args.Contains("--visual")) VisualTests.Export();
        if (args.Contains("--desktop"))
        {
            var sw = Stopwatch.StartNew();
            var position = Taskbar.Measure();
            Console.WriteLine($"Taskbar {position}, covered: {Taskbar.Covered()}, {sw.ElapsedMilliseconds} ms.");
            sw.Restart();
            Console.WriteLine($"Again {Taskbar.Measure()}, {sw.ElapsedMilliseconds} ms.");
            var q = QuotaService.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine($"Quota {q.Windows[0].Remaining}% {q.Windows[0].Label}, {Display.TimeLeft(q.Windows[0])}");
        }
        return 0;
    }
}
