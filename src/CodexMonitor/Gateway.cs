using System.Buffers;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace CodexMonitor;

internal sealed class Gateway(MonitorState state, LocalIdentity identity, int port = Codex.Port, Uri? testUpstream = null, IWebProxy? testProxy = null) : IAsyncDisposable
{
    private const string Prefix = "/backend-api/codex";
    private readonly Uri _target = testUpstream is { IsLoopback: true } ? testUpstream : new Uri("https://chatgpt.com" + Prefix + "/");
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = testUpstream == null || testProxy != null,
        Proxy = testUpstream == null ? HttpClient.DefaultProxy : testProxy,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(30),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        AutomaticDecompression = DecompressionMethods.None
    })
    { Timeout = Timeout.InfiniteTimeSpan };
    private WebApplication? _app;
    private readonly byte[] _access = Encoding.ASCII.GetBytes(identity.AccessKey);
    private static readonly HashSet<string> Hop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host","Connection","Proxy-Connection","Proxy-Authenticate","Proxy-Authorization","Keep-Alive","TE",
        "Trailer","Transfer-Encoding","Upgrade","Expect",LocalIdentity.Header,"Accept-Encoding"
    };

    public int BoundPort => new Uri(_app!.Urls.Single()).Port;

    internal async Task StartAsync(CancellationToken token)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.MaxRequestBodySize = null;
            o.Listen(IPAddress.Loopback, port, l => { l.Protocols = HttpProtocols.Http1AndHttp2; l.UseHttps(identity.Certificate); });
        });
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Run(Handle);
        await _app.StartAsync(token);
        state.SetGateway(true);
    }

    private async Task Handle(HttpContext ctx)
    {
        var req = ctx.Request;
        // A browser cannot borrow the CLI credential. The proxy has no token store and no arbitrary destination.
        if (req.Host.Host != "127.0.0.1" || req.Headers.ContainsKey("Origin") ||
            !req.Headers.TryGetValue(LocalIdentity.Header, out var access) || access.Count != 1 ||
            !CryptographicOperations.FixedTimeEquals(_access, Encoding.ASCII.GetBytes(access.ToString())))
        { ctx.Response.StatusCode = 403; return; }
        if (HttpMethods.IsHead(req.Method) && req.Path == "/monitor/ready")
        {
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        if (!req.Path.StartsWithSegments(Prefix, out var path) || path.Value is not { Length: > 1 } raw ||
            !raw[1..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '/') || raw.StartsWith("//", StringComparison.Ordinal))
        { ctx.Response.StatusCode = 404; return; }

        var upstream = new Uri(_target, raw[1..] + req.QueryString.Value);
        try
        {
            if (ctx.WebSockets.IsWebSocketRequest) await Socket(ctx, upstream);
            else if (req.Method is "GET" or "POST" or "HEAD") await Http(ctx, upstream, raw == "/responses" && req.Method == "POST");
            else ctx.Response.StatusCode = 405;
        }
        catch (Exception)
        {
            if (ctx.Response.HasStarted || ctx.RequestAborted.IsCancellationRequested) ctx.Abort();
            else { ctx.Response.Clear(); ctx.Response.StatusCode = 502; }
        }
    }

    private static bool Skip(string key) => Hop.Contains(key) || key.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase);
    private static void Headers(HttpContext ctx, IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
    {
        foreach (var kv in headers)
            if (!Skip(kv.Key) && !kv.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase))
                ctx.Response.Headers[kv.Key] = kv.Value.ToArray();
    }

    private async Task Http(HttpContext ctx, Uri upstream, bool observe)
    {
        var req = ctx.Request;
        var abort = ctx.RequestAborted;
        var attempt = observe ? state.Begin(Transport.Sse, null) : null;
        try
        {
            using var message = new HttpRequestMessage(new HttpMethod(req.Method), upstream)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            if (HttpMethods.IsPost(req.Method))
                message.Content = new RequestBody(req.Body, req.ContentLength, req.Headers.ContentEncoding.ToString(), attempt);
            foreach (var kv in req.Headers)
            {
                if (Skip(kv.Key) || kv.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                if (!message.Headers.TryAddWithoutValidation(kv.Key, kv.Value.ToArray()))
                    message.Content?.Headers.TryAddWithoutValidation(kv.Key, kv.Value.ToArray());
            }
            message.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, abort);
            ctx.Response.StatusCode = (int)response.StatusCode;
            Headers(ctx, response.Headers);
            Headers(ctx, response.Content.Headers);
            if (!response.IsSuccessStatusCode) attempt?.HttpError((int)response.StatusCode);
            await ctx.Response.StartAsync(abort);
            await using var body = await response.Content.ReadAsStreamAsync(abort);
            if (attempt is not { Done: false } || response.Content.Headers.ContentEncoding.Any(c => c != "identity"))
            {
                await body.CopyToAsync(ctx.Response.Body, abort);
                attempt?.End(Result.Unverified, "响应已压缩");
                return;
            }
            bool json = response.Content.Headers.ContentType?.MediaType?.Equals("application/json", StringComparison.OrdinalIgnoreCase) == true;
            var events = new SseReader(attempt);
            using var single = json ? new MemoryStream() : null;
            var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
            try
            {
                int n;
                while ((n = await body.ReadAsync(buffer.AsMemory(), abort)) != 0)
                {
                    await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, n), abort);
                    if (!json) events.Feed(buffer.AsSpan(0, n));
                    else if (single!.Length <= 4 * 1024 * 1024) single.Write(buffer, 0, n);
                }
                if (!json) events.Finish();
                else if (WireEvent.Parse(single!.GetBuffer().AsMemory(0, (int)single.Length), true) is { } e)
                    attempt.Event(e.Type, e.Id, e.Model, e.ErrorCode, e.Status);
                else attempt.End(Result.Unverified, "未知响应格式");
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, true); }
        }
        catch
        {
            attempt?.End(abort.IsCancellationRequested ? Result.Cancelled : Result.Interrupted,
                abort.IsCancellationRequested ? "客户端取消" : "连接中断");
            throw;
        }
    }

    private sealed class RequestBody(Stream stream, long? size, string compression, Attempt? attempt) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = size ?? 0; return size.HasValue; }
        protected override Task SerializeToStreamAsync(Stream dest, TransportContext? ctx) =>
            SerializeToStreamAsync(dest, ctx, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream dest, TransportContext? ctx, CancellationToken ct)
        {
            if (attempt == null) { await stream.CopyToAsync(dest, ct); return; }
            byte[] prefix = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                int count = 0, read;
                while (count < prefix.Length && (read = await stream.ReadAsync(prefix.AsMemory(count), ct)) > 0)
                {
                    await dest.WriteAsync(prefix.AsMemory(count, read), ct);
                    count += read;
                }
                attempt.SetRequested(WireEvent.RequestModel(prefix, count, compression));
                if (count == prefix.Length) await stream.CopyToAsync(dest, ct);
            }
            finally { ArrayPool<byte>.Shared.Return(prefix, true); }
        }
    }

    private async Task Socket(HttpContext ctx, Uri upstream)
    {
        using var remote = new ClientWebSocket();
        remote.Options.Proxy = _target.IsLoopback ? testProxy : HttpClient.DefaultProxy;
        remote.Options.CollectHttpResponseDetails = true;
        foreach (var kv in ctx.Request.Headers)
            if (!Skip(kv.Key) && !kv.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                remote.Options.SetRequestHeader(kv.Key, kv.Value.ToString());
        foreach (var p in ctx.WebSockets.WebSocketRequestedProtocols) remote.Options.AddSubProtocol(p);
        var uri = new UriBuilder(upstream) { Scheme = upstream.Scheme == "https" ? "wss" : "ws", Port = upstream.Port }.Uri;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        lifetime.CancelAfter(TimeSpan.FromSeconds(35));
        try { await remote.ConnectAsync(uri, lifetime.Token); }
        catch (WebSocketException) when ((int)remote.HttpStatusCode >= 300)
        {
            if (remote.HttpResponseHeaders != null) Headers(ctx, remote.HttpResponseHeaders);
            ctx.Response.Headers.Remove("Content-Length");
            ctx.Response.StatusCode = (int)remote.HttpStatusCode;
            return;
        }
        lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
        if (remote.HttpResponseHeaders != null) Headers(ctx, remote.HttpResponseHeaders);
        using var client = await ctx.WebSockets.AcceptWebSocketAsync(remote.SubProtocol);
        var monitor = new SocketObserver(state);
        var up = Pump(client, remote, monitor, true, lifetime.Token);
        var down = Pump(remote, client, monitor, false, lifetime.Token);
        var first = await Task.WhenAny(up, down);
        bool cancelled = first == up || ctx.RequestAborted.IsCancellationRequested;
        lifetime.CancelAfter(TimeSpan.FromMilliseconds(500));
        try { await Task.WhenAll(up, down); }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException) { }
        finally { monitor.Finish(cancelled); }
    }

    private static async Task Pump(WebSocket from, WebSocket to, SocketObserver observer, bool outgoing, CancellationToken ct)
    {
        const int max = 4 * 1024 * 1024;
        using var packet = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        bool truncated = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var part = await from.ReceiveAsync(buffer.AsMemory(), ct);
                if (part.MessageType == WebSocketMessageType.Close)
                {
                    using var grace = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    grace.CancelAfter(TimeSpan.FromSeconds(1));
                    if (to.State is WebSocketState.Open or WebSocketState.CloseReceived)
                        await to.CloseOutputAsync(from.CloseStatus ?? WebSocketCloseStatus.NormalClosure, from.CloseStatusDescription, grace.Token);
                    return;
                }
                if (!truncated && packet.Length + part.Count <= max) packet.Write(buffer, 0, part.Count);
                else truncated = true;
                // Register the outgoing request before the last fragment can trigger a very fast reply.
                if (part.EndOfMessage)
                {
                    observer.Observe(outgoing, packet.GetBuffer().AsMemory(0, (int)packet.Length), truncated);
                    truncated = false;
                    if (packet.Length > 256 * 1024) { packet.SetLength(0); packet.Capacity = 0; }
                    else packet.SetLength(0);
                }
                await to.SendAsync(buffer.AsMemory(0, part.Count), part.MessageType, part.EndOfMessage, ct);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, true); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_app != null)
        {
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await _app.StopAsync(grace.Token); }
            finally { await _app.DisposeAsync(); }
        }
        _http.Dispose();
    }
}
