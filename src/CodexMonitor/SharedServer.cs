using System.Net.Sockets;

namespace CodexMonitor;

internal static class SharedServer
{
    internal static async Task RunAsync(MonitorState state, string bundle, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var path = Path.Combine(Codex.Home, "app-server-control", "app-server-control.sock");
                if (Encoding.UTF8.GetByteCount(path) >= 108)
                    throw new InvalidOperationException("Codex 主目录路径过长");
                var endpoint = new UnixDomainSocketEndPoint(path);
                if (await OwnerAsync(endpoint, stop) != null)
                    throw new InvalidOperationException("其他 Codex 服务正在运行");
                var start = Codex.StartInfo();
                start.WorkingDirectory = Codex.Home;
                start.Environment["CODEX_CA_CERTIFICATE"] = bundle;
                start.Environment.TryGetValue("NO_PROXY", out var bypass);
                start.Environment["NO_PROXY"] = string.IsNullOrEmpty(bypass) ? "127.0.0.1,localhost" : bypass + ",127.0.0.1,localhost";
                using var server = ProcessSecurity.StartSharedServer(start);
                try
                {
                    using var job = ProcessSecurity.BindLifetime(server);

                    for (int i = 0; i < 150 && !server.HasExited; i++)
                    {
                        if (File.Exists(path) && await OwnerAsync(endpoint, stop) is int pid)
                        {
                            if (pid != server.Id || server.HasExited) break;
                            state.SetGateway(true);
                            await server.WaitForExitAsync(stop);
                            break;
                        }
                        await Task.Delay(100, stop);
                    }
                    throw new IOException();
                }
                finally
                {
                    if (!server.HasExited) server.Kill();
                }
            }
            catch (Exception) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                state.SetGateway(true, ex switch
                {
                    FileNotFoundException => "找不到 Codex CLI",
                    InvalidOperationException e when e.Message.Length <= 28 => e.Message,
                    _ => "共享服务暂不可用"
                });
            }
            await Task.Delay(TimeSpan.FromSeconds(12), stop);
        }
    }

    // Connect without deleting stale sockets. Codex owns the socket and its startup lock.
    private static async Task<int?> OwnerAsync(UnixDomainSocketEndPoint endpoint, CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { await socket.ConnectAsync(endpoint, ct); }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionRefused or SocketError.AddressNotAvailable
            or SocketError.HostNotFound || !File.Exists(endpoint.ToString()))
        { return null; }
        var pid = new byte[sizeof(int)];
        socket.IOControl(0x58000100, null, pid); // SIO_AF_UNIX_GETPEERPID
        return BitConverter.ToInt32(pid);
    }
}
