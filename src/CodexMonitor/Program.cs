namespace CodexMonitor;

internal static class Program
{
    [STAThread]
    public static int Main()
    {
        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, Codex.ShowName);
        using var single = new Mutex(true, Codex.SingleName, out bool primary);
        if (!primary)
        {
            signal.Set();
            return 0;
        }

        var state = new MonitorState();
        var quota = new QuotaService(state);
        using var lifetime = new CancellationTokenSource();
        var stop = lifetime.Token;
        try { UserRoute.Recover(); }
        catch (Exception)
        {
            Widget.Alert("无法恢复上次的 Codex 设置，请检查 config.toml、用户证书变量及文件权限后重启。", "Codex Monitor");
            return 1;
        }
        var gateway = Task.Run(() => HostAsync(state, stop));
        var reader = Task.Run(() => quota.RunAsync(stop));
        try
        {
            using var widget = new Widget(state, quota, signal);
            widget.Run();
        }
        finally
        {
            lifetime.Cancel();
            try { gateway.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            try { reader.Wait(TimeSpan.FromSeconds(3)); }
            catch (AggregateException) when (stop.IsCancellationRequested) { }
            if (UserRoute.Pending)
                Widget.Alert("退出时未能恢复 Codex 设置。请检查 config.toml 及用户环境变量，并重启 Codex Monitor 以重试恢复。", "Codex Monitor");
            single.ReleaseMutex();
        }
        return 0;
    }

    private static async Task HostAsync(MonitorState state, CancellationToken stop)
    {
        try
        {
            var cli = Codex.StartInfo();
            if (!Codex.UsesChatGpt(cli))
            {
                state.SetGateway(false, "请使用 ChatGPT 登录 Codex");
                return;
            }
            using var identity = LocalIdentity.LoadOrCreate();
            await using var gateway = new Gateway(state, identity, new LocalClient(cli.FileName));
            await gateway.StartAsync(stop);
            stop.ThrowIfCancellationRequested();
            using var route = UserRoute.Enable(identity);
            await SharedServer.RunAsync(state, route.Bundle, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e)
        {
            state.SetGateway(false, e switch
            {
                FileNotFoundException => "找不到 Codex CLI 或证书",
                InvalidDataException when e.Message.Length <= 28 => e.Message,
                UnauthorizedAccessException => "无权访问本地配置或证书",
                IOException { InnerException: Microsoft.AspNetCore.Connections.AddressInUseException } => "本地端口 17890 已占用",
                _ => "网关启动或配置失败"
            });
        }
    }
}
