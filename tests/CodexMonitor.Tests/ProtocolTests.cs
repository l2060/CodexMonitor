using CodexMonitor;
using System.Text;
using System.Text.Json;
using ZstdSharp;

internal static partial class Tests
{
    internal static void Unit()
    {
        string[] profile = ["model_provider = \"custom\"", "[model_providers.custom]", "requires_openai_auth=true"];
        string original = string.Join("\n",profile);
        Check(Codex.Provider(original,[])=="custom" && Codex.Provider(original.Replace("custom","office-2"),[])=="office-2"
            && Codex.Provider(original+"\nbase_url='https://example.invalid'",[])==null && Codex.Provider(original,["--profile","work"])==null,
            "provider detection and fallback");
        Check(Codex.Provider("", []) == "openai" &&
            Codex.Provider("model='gpt-6.3-astra'", []) == "openai" &&
            Codex.Provider("", ["exec", "Explain model_provider and openai_base_url"]) == "openai" &&
            Codex.Provider("model_provider='openai'", []) == "openai",
            "default and explicit built-in provider");
        Check(Codex.Provider("[model_providers.codex-monitor]\nenv_key='OTHER_KEY'", []) == null &&
            Codex.Provider("openai_base_url='https://example.invalid'", []) == null &&
            Codex.Provider("chatgpt_base_url='https://example.invalid'", []) == null &&
            Codex.Provider("profile='work'", []) == null &&
            Codex.Provider("", ["-pwork"]) == null &&
            Codex.Provider("", ["--config=model_providers.codex-monitor.base_url='https://example.invalid'"]) == null &&
            Codex.Provider("", ["-cmodel_provider='other'"]) == null &&
            Codex.Provider("", ["-c", "openai_base_url='https://example.invalid'"]) == null &&
            Codex.Provider("", ["--oss"]) == null &&
            Codex.Provider("model_provider='unknown'", []) == null,
            "do not replace alternate endpoints, profiles or existing providers");
        var q = JsonDocument.Parse("""{"rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":18,"windowDurationMins":300,"resetsAt":1900000000},"secondary":{"usedPercent":68,"windowDurationMins":10080,"resetsAt":1900000100}}},"ordinaryUsageAllowed":false}""");
        var parsed = QuotaService.Parse(q.RootElement);
        Check(parsed.Windows.Length == 2 && parsed.Windows[0].Remaining == 32 && parsed.Allowed == false && parsed.Windows[1].Reset?.ToUnixTimeSeconds() == 1900000000, "quota windows / server flag");
        Check(RequestSample.Compare("gpt-a", "gpt-a-2026-10-03") == Match.Alias &&
            RequestSample.Compare("gpt-a", "gpt-a-mini") == Match.Different &&
            RequestSample.Compare(null, null) == Match.Unknown, "model comparison");
        Check(Placement.Fit(1554, 1643, 1032, 1080, 1) is { Width: 85, Height: 44 } && Placement.Fit(1620, 1643, 1032, 1080, 1) == null, "taskbar fit & fallback");
        var s = new MonitorState();
        var sample = s.Begin(Transport.Sse, "gpt-6.3-astra");
        var sse = new SseReader(sample);
        var stream = Encoding.UTF8.GetBytes(": ping\r\n\r\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"中文\"}\n\ndata: {\"type\":\"response.completed\",\r\ndata: \"response\":{\"model\":\"gpt-6.3-sol\"}}\r\n\r\ndata: [DONE]\n\n");
        foreach (byte item in stream) sse.Feed([item]);
        sse.Finish();
        Check(s.Read().Latest is { Comparison: Match.Different, Outcome: Result.Complete, FirstOutput: not null } && s.Read().Health == "100%", "SSE every byte, terminal status independent of model");
        var cut = new SseReader(s.Begin(Transport.Sse, null));
        cut.Feed("data: [DONE]\n\n"u8); cut.Finish();
        Check(s.Read().Latest?.Outcome == Result.Interrupted, "missing terminal event");
        s.Begin(Transport.Sse, "a").End(Result.Cancelled);
        Check(s.Read().Health == "50%", "exclude cancellation");
        var obs = new SocketObserver(s);
        void Send(bool send, string msg) => obs.Observe(send, Encoding.UTF8.GetBytes(msg));
        Send(true, """{"type":"response.create","model":"a","generate":false}""");
        Send(true, """{"type":"response.create","model":"a"}""");
        Send(true, """{"type":"response.create","model":"b","stream_id":"aux"}""");
        Send(false, """{"type":"response.completed","response":{"id":"warm","model":"z"}}""");
        Check(s.Read().Active == 2 && s.Read().History.Length == 3, "ignore warmup");
        Send(false, """{"type":"response.created","stream_id":"aux","response":{"id":"r1","model":"b"}}""");
        Send(false, """{"type":"response.completed","response":{"id":"r2","model":"a"}}""");
        Send(false, """{"type":"error","stream_id":"aux","status":429}""");
        Check(s.Read().Active == 0 && s.Read().History[^2].Comparison == Match.Exact && s.Read().Latest is { Outcome: Result.Limited, Requested: "b", Returned: "b" }, "interleaved WebSocket lanes and rate limit");
        using var compressor = new Compressor();
        var bytes = compressor.Wrap("""{"model":"gpt-x","input":"Hello"}"""u8).ToArray();
        Check(WireEvent.RequestModel(bytes, bytes.Length, "zstd") == "gpt-x", "zstd request metadata");
        Parallel.For(0, 1000, i => s.Begin(Transport.Sse, "model").End(Result.Complete));
        Check(s.Read().Active == 0 && s.Read().History.Length == 20 && s.Read().Completed == 20, "concurrent history capacity");
        using var prev = JsonDocument.Parse("""{"rateLimits":{"primary":{"usedPercent":101,"windowDurationMins":null,"resetsAt":null}}}""");
        Check(QuotaService.Parse(prev.RootElement).Windows.Single() is { Remaining: 0, Reset: null }, "single bucket with no reset");
        var clock = DateTimeOffset.Now;
        Check(Display.TimeLeft(new QuotaWindow(99, 10080, clock.AddDays(1).AddHours(22)), false, clock) == "1d 22h"
              && Display.TimeLeft(new QuotaWindow(99, 10080, clock.AddSeconds(-5)), false, clock) == "待更新",
              "absolute countdown and no invented reset");
        Check(Placement.Fit(1000, 1150, 1000, 1072, 1.5) is { Width: 144, Height: 66 } && Placement.Fit(120, 120, 1, 48, 1) == null,
              "high DPI and no overlap");
        var missing = new SseReader(s.Begin(Transport.Sse, "a"));
        missing.Feed("data: {\"type\":\"response.completed\",\"response\":{\"id\":\"r5\"}}\n\n"u8);
        missing.Finish();
        Check(s.Read().Latest is { Outcome: Result.Complete, Comparison: Match.Unknown }, "missing model never marked as matched");
        var error = new SseReader(s.Begin(Transport.Sse, "b"));
        error.Feed("data: {\"type\":\"response.failed\",\"response\":{\"error\":{\"code\":\"usage_limit_reached\",\"message\":\"secret\"}}}\n\n"u8);
        error.Finish();
        Check(s.Read().Latest is { Outcome: Result.Limited } r && r.Reason?.Contains("secret") == false, "do not retain raw error");
        var invalid = new SseReader(s.Begin(Transport.Sse, "a"));
        invalid.Feed("data: not-json\n\n"u8);
        invalid.Finish();
        Check(s.Read().Latest?.Outcome == Result.Unverified, "malformed stream is unverified");
        Send(true, """{"type":"response.create","model":"b"}""");
        Send(false, """{"type":"response.created","response":{"id":"a1","model":"b"}}""");
        Send(false, """{"type":"response.completed","response":{"id":"a0","model":"d"}}""");
        Check(s.Read().Active == 1, "discard terminal with a different response id");
        obs.Finish(true);
        Check(s.Read().Latest?.Outcome == Result.Cancelled && s.Read().Active == 0, "socket close resolves pending attempts");
        Check(WireEvent.RequestModel("""{"input":[{"model":"trick"}],"model":"real","body":"""u8) == "real", "top-level request model only");
        obs.Observe(true, Encoding.UTF8.GetBytes("""{"type":"response.create","stream_id":"p","model":"big","input":[{"""), true);
        Send(true, """{"type":"response.create","model":"next","stream_id":"p"}""");
        obs.Observe(false, Encoding.UTF8.GetBytes("""{"type":"response.completed","stream_id":"p","response":{"id":"huge","output":["""), true);
        Send(false, """{"type":"response.completed","stream_id":"p","response":{"id":"ok","model":"next"}}""");
        Check(s.Read().Active == 0 && s.Read().History[^2] is { Requested: "big", Outcome: Result.Unverified } &&
            s.Read().Latest is { Requested: "next", Comparison: Match.Exact }, "oversized frames preserve FIFO on the named stream");
        Send(true, """{"type":"response.create","model":"old"}""");
        Send(false, """{"type":"response.created","response":{"id":"prev"}}""");
        Send(true, """{"type":"response.create","model":"new"}""");
        Send(false, """{"type":"response.created","response":{"id":"next"}}""");
        Send(false, """{"type":"response.completed","response":{"id":"next","model":"new"}}""");
        Check(s.Read().Active == 0 && s.Read().History[^2].Outcome == Result.Unverified && s.Read().Latest?.Comparison == Match.Exact,
            "recover next request after missing WS terminal");
    }
}
