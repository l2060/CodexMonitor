using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using CodexMonitor;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static partial class Tests
{
    private const string AnswerModel = "gpt-6.3-sol";
    private static readonly List<string> Requests = [];
    private static int _seq;
    private sealed class ProbeProxy : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public int Checks;
        public bool IsBypassed(Uri host) { Interlocked.Increment(ref Checks); return true; }
        public Uri GetProxy(Uri destination) => destination;
    }

    public static async Task Integration(bool cli)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var stop = ct.Token;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        await using var mock = builder.Build();
        mock.Urls.Add("http://127.0.0.1:0");
        mock.UseWebSockets();
        mock.MapGet("/v1/models", () => Results.Json(new { models = Array.Empty<object>() }));
        mock.MapPost("/v1/responses/compact", () => Results.Json(new { output = Array.Empty<object>() }));
        mock.Map("/v1/responses", Reply);
        await mock.StartAsync(stop);
        var state = new MonitorState();
        using var identity = LocalIdentity.LoadOrCreate();
        var proxy = new ProbeProxy();
        await using var gateway = new Gateway(state, identity, 0, new Uri(mock.Urls.Single() + "/v1/"),proxy);
        await gateway.StartAsync(stop);
        Check(await Codex.IsHealthy(identity, gateway.BoundPort), "authenticated gateway probe");
        using (var stalled = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            stalled.Start();
            var timer = Stopwatch.StartNew();
            Check(!await Codex.IsHealthy(identity, ((IPEndPoint)stalled.LocalEndpoint).Port) &&
                timer.Elapsed < TimeSpan.FromSeconds(4), "unresponsive listener times out");
        }
        var target = new Uri($"https://127.0.0.1:{gateway.BoundPort}/backend-api/codex/responses");
        var hash = identity.Certificate.GetCertHashString();
        var handler = new HttpClientHandler { UseProxy = false, ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert?.GetCertHashString() == hash };
        using var http = new HttpClient(handler);
        var denied = await http.GetAsync(target, stop);
        Check(denied.StatusCode == HttpStatusCode.Forbidden, "HTTPS rejects missing local credential");
        http.DefaultRequestHeaders.Add(LocalIdentity.Header, identity.AccessKey);
        http.DefaultRequestHeaders.Add("Authorization", "Bearer synthetic");
        http.DefaultRequestHeaders.Add("ChatGPT-Account-ID", "test");
        var catalog = await http.GetStringAsync(new Uri(target, "models"), stop);
        Check(catalog.Contains("models") && state.Read().History.Length == 0, "model list is not a generation");
        HttpContent Body() => new StringContent("""{"model":"gpt-6.3-astra","input":"synthetic"}""", Encoding.UTF8, "application/json");
        var response = await http.PostAsync(target, Body(), stop);
        string answer = await response.Content.ReadAsStringAsync(stop);
        Check(response.IsSuccessStatusCode && answer.Contains("response.completed") && state.Read().Latest is
        { Transport: Transport.Sse, Outcome: Result.Complete, Comparison: Match.Different, Returned: AnswerModel }, "end-to-end SSE forwarding + mismatch");
        await http.PostAsync(target + "?limited=1", Body(), stop);
        Check(state.Read().Latest?.Outcome == Result.Limited, "HTTP 429");
        await http.PostAsync(target + "?cut=1", Body(), stop);
        Check(state.Read().Latest?.Outcome == Result.Interrupted, "HTTP 200 truncated SSE");
        using var socket = new ClientWebSocket();
        Check(proxy.Checks > 0, "HTTP consulted proxy settings");
        proxy.Checks = 0;
        socket.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => cert?.GetCertHashString() == hash;
        socket.Options.Proxy = null;
        socket.Options.SetRequestHeader(LocalIdentity.Header, identity.AccessKey);
        socket.Options.SetRequestHeader("Authorization", "Bearer synthetic");
        socket.Options.SetRequestHeader("ChatGPT-Account-ID", "test");
        await socket.ConnectAsync(new UriBuilder(target) { Scheme = "wss" }.Uri, stop);
        Check(proxy.Checks > 0, "WebSocket consulted same proxy settings");
        var bytes = Encoding.UTF8.GetBytes("""{"type":"response.create","model":"gpt-6.3-astra","stream_id":"a"}""");
        await socket.SendAsync(bytes.AsMemory(0, 15), WebSocketMessageType.Text, false, stop);
        await socket.SendAsync(bytes.AsMemory(15), WebSocketMessageType.Text, true, stop);
        var last = await ReadMessage(socket, stop);
        while (last != null && !last.Contains("response.completed")) last = await ReadMessage(socket, stop);
        Check(last?.Contains(AnswerModel) == true && state.Read().Latest is
        { Transport: Transport.WebSocket, Outcome: Result.Complete, Comparison: Match.Different, Returned: AnswerModel }, "end-to-end fragmented WS, both directions");
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", stop);
        if (cli) await NativeCli(identity, gateway.BoundPort, state, stop);
        await mock.StopAsync(stop);
    }

    private static async Task<string?> ReadMessage(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var mem = new MemoryStream();
        while (true)
        {
            var msg = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (msg.MessageType == WebSocketMessageType.Close) return null;
            mem.Write(buffer, 0, msg.Count);
            if (msg.EndOfMessage) return Encoding.UTF8.GetString(mem.ToArray());
        }
    }

    private static async Task Reply(HttpContext ctx)
    {
        var stop = ctx.RequestAborted;
        var headers = ctx.Request.Headers;
        if (headers.ContainsKey(LocalIdentity.Header)) { ctx.Response.StatusCode = 403; return; }
        if (headers.Authorization == "Bearer synthetic" && headers["ChatGPT-Account-ID"] != "test")
        { ctx.Response.StatusCode = 401; return; }
        if (ctx.WebSockets.IsWebSocketRequest)
        {
            using var sock = await ctx.WebSockets.AcceptWebSocketAsync();
            while (await ReadMessage(sock, stop) is { } msg)
            {
                foreach (var s in Events(msg, "WS"))
                {
                    byte[] b = Encoding.UTF8.GetBytes(s);
                    await sock.SendAsync(b.AsMemory(0, 3), WebSocketMessageType.Text, false, stop);
                    await sock.SendAsync(b.AsMemory(3), WebSocketMessageType.Text, true, stop);
                }
            }
            if (sock.State == WebSocketState.CloseReceived) await sock.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", stop);
        }
        else
        {
            if (ctx.Request.Query.ContainsKey("limited")) { ctx.Response.StatusCode = 429; return; }
            using var reader = new StreamReader(ctx.Request.Body);
            var input = await reader.ReadToEndAsync(stop);
            ctx.Response.ContentType = "text/event-stream";
            foreach (var s in Events(input, "SSE"))
            {
                await ctx.Response.WriteAsync($"data: {s}\r\n\r\n", stop);
                await ctx.Response.Body.FlushAsync(stop);
                if (ctx.Request.Query.ContainsKey("cut")) break;
            }
        }
    }

    private static IEnumerable<string> Events(string msg, string protocol)
    {
        using var doc = JsonDocument.Parse(msg);
        var root = doc.RootElement;
        bool warm = root.TryGetProperty("generate", out var g) && !g.GetBoolean();
        lock (Requests) Requests.Add(protocol + (warm ? " prewarm" : " generate"));
        var id = "resp_" + Interlocked.Increment(ref _seq);
        var output = new
        {
            type = "message",
            role = "assistant",
            status = "completed",
            id = "msg_test",
            content = new[] { new { type = "output_text", text = "ok", annotations = Array.Empty<object>() } }
        };
        var seq = 0;
        string Frame(string type, string key, object content)
        {
            var evt = new Dictionary<string, object> { ["type"] = type, ["sequence_number"] = seq++, [key] = content };
            if (root.TryGetProperty("stream_id", out var stream)) evt["stream_id"] = stream;
            if (key == "item") evt["output_index"] = 0;
            return JsonSerializer.Serialize(evt);
        }
        yield return Frame("response.created", "response", new { id, model = AnswerModel, status = "in_progress", @object = "response" });
        if (!warm) yield return Frame("response.output_item.done", "item", output);
        yield return Frame("response.completed", "response", new
        {
            id,
            model = AnswerModel,
            status = "completed",
            @object = "response",
            output = warm ? [] : new object[] { output },
            usage = new { input_tokens = 2, output_tokens = 1, total_tokens = 3 }
        });
    }

    private static async Task NativeCli(LocalIdentity identity, int port, MonitorState state, CancellationToken ct)
    {
        string home = Directory.CreateTempSubdirectory("codex-monitor-test-").FullName;
        const string config = """
            model_provider="custom"
            web_search="disabled"
            [model_providers.custom]
            name="My original provider"
            requires_openai_auth=true
            supports_websockets=true
            wire_api="responses"
            [analytics]
            enabled=false
            """;
        await File.WriteAllTextAsync(Path.Combine(home, "auth.json"), "{\"OPENAI_API_KEY\":\"local-test-placeholder\"}", ct);
        ProcessStartInfo IsolatedCli()
        {
            var pi = Codex.StartInfo();
            pi.WorkingDirectory = home;
            foreach (var key in pi.Environment.Keys.ToArray())
                if (key.StartsWith("OPENAI_") || key.StartsWith("CODEX_")) pi.Environment.Remove(key);
            pi.Environment["CODEX_HOME"] = home;
            pi.Environment["CODEX_CI"] = "1";
            pi.Environment["HTTP_PROXY"] = pi.Environment["HTTPS_PROXY"] = pi.Environment["ALL_PROXY"] = "http://127.0.0.1:1";
            pi.Environment["NO_PROXY"] = "127.0.0.1,localhost";
            return pi;
        }
        Check(!Codex.UsesChatGpt(IsolatedCli()), "API key login stays on the original CLI");
        foreach (var (current, websocket) in new[] {
            (config, true), (config.Replace("custom","office-2"), false),
            ("model='gpt-6.3-astra'", true), ("model_provider='openai'", false) })
        {
            await File.WriteAllTextAsync(Path.Combine(home,"config.toml"),current,ct);
            string provider = Codex.Provider(current,[])!;
            string active = provider == "openai" ? Codex.MonitorProvider : provider;
            var pi = IsolatedCli();
            Codex.Configure(pi, identity, port, provider, ["exec","--ephemeral","--skip-git-repo-check","-s","read-only",
                "-c",$"model_providers.{active}.request_max_retries=0","-c",$"model_providers.{active}.stream_max_retries=0",
                ..websocket ? Array.Empty<string>() : new[] { "-c", $"model_providers.{active}.supports_websockets=false" },
                "-m","gpt-6.3-astra","--json","Reply ok"]);
            pi.RedirectStandardOutput = pi.RedirectStandardError = pi.RedirectStandardInput = pi.CreateNoWindow = true;
            int count = state.Read().History.Length;
            using var proc = Process.Start(pi)!;
            proc.StandardInput.Close();
            var stdout = proc.StandardOutput.ReadToEndAsync(ct);
            var stderr = proc.StandardError.ReadToEndAsync(ct);
            try { await proc.WaitForExitAsync(ct); }
            finally { if (!proc.HasExited) proc.Kill(true); }
            string logs = (await stdout) + "\n" + (await stderr);
            var result = state.Read();
            Console.WriteLine($"CLI exit={proc.ExitCode} simulated upstream: {string.Join(", ", Requests)}");
            if (proc.ExitCode != 0 || result.History.Length != count + 1)
                Console.WriteLine(logs.Replace(identity.AccessKey, "<removed>")[..Math.Min(1800, logs.Replace(identity.AccessKey, "<removed>").Length)]);
            Check(proc.ExitCode == 0 && result.History.Length == count + 1 &&
                result.Latest is { Comparison: Match.Different, Outcome: Result.Complete } &&
                result.Latest.Transport == (websocket ? Transport.WebSocket : Transport.Sse),
                "native CLI -> loopback TLS -> fake " + (websocket ? "WS" : "SSE"));
            Check(await File.ReadAllTextAsync(Path.Combine(home, "config.toml"),ct)==current,provider+" config unchanged");
        }
        // Only the randomly created test home is eligible for cleanup.
        if (Path.GetDirectoryName(Path.GetFullPath(home)) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) &&
            Path.GetFileName(home).StartsWith("codex-monitor-test-", StringComparison.Ordinal) &&
            !File.GetAttributes(home).HasFlag(FileAttributes.ReparsePoint))
            Directory.Delete(home, true);
    }
}
