using System.Windows;

namespace CodexMonitor;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "--codex") return Codex.Run(args[1..]);
        if (args.FirstOrDefault() == "--codex-if-ready") return Codex.Run(args[1..], optional: true);
        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, Codex.ShowName);
        using var single = new Mutex(true, Codex.SingleName, out bool primary);
        if (!primary)
        {
            if (!args.Contains("--background")) signal.Set();
            return 0;
        }

        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, Codex.ReadyName);
        ready.Reset();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var state = new MonitorState();
        var quota = new QuotaService(state);
        using var lifetime = new CancellationTokenSource();
        var stop = lifetime.Token;
        var gateway = Task.Run(() => HostAsync(state, ready, stop));
        var reader = Task.Run(() => quota.RunAsync(stop));
        try
        {
            using var widget = new Widget(state, quota, signal, () => app.Shutdown());
            if (args.Contains("--show")) widget.Show();
            app.Run();
        }
        finally
        {
            ready.Reset();
            lifetime.Cancel();
            try { Task.WhenAll(reader, gateway).Wait(TimeSpan.FromSeconds(5)); }
            catch (AggregateException) when (stop.IsCancellationRequested) { }
            single.ReleaseMutex();
        }
        return 0;
    }

    private static async Task HostAsync(MonitorState state, EventWaitHandle ready, CancellationToken stop)
    {
        try
        {
            using var identity = LocalIdentity.LoadOrCreate();
            await using var gateway = new Gateway(state, identity);
            await gateway.StartAsync(stop);
            ready.Set();
            try { await Task.Delay(Timeout.Infinite, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            state.SetGateway(false, e is IOException ? "本地端口 17890 不可用" : "网关无法启动");
        }
        finally { ready.Reset(); }
    }
}
