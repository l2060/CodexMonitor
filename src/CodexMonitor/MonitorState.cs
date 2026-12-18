namespace CodexMonitor;

internal enum Result { Running, Complete, Incomplete, Failed, Limited, Interrupted, Cancelled, Unverified }
internal enum Match { Unknown, Exact, Alias, Different }
internal enum Transport { Sse, WebSocket }

internal sealed record RequestSample(long Number, DateTimeOffset Started, Transport Transport,
    string? Requested, string? Returned, Result Outcome, TimeSpan Duration, TimeSpan? FirstEvent,
    TimeSpan? FirstOutput, string? Reason, string? Effort = null, TokenUsage? Usage = null)
{
    public decimal? Cost { get; init; }
    public double? OutputRate => Duration.TotalSeconds > 0 && Usage != null ? Usage.Output / Duration.TotalSeconds : null;
    internal Match Comparison => Compare(Requested, Returned);
    internal bool Slow => Outcome == Result.Complete && (FirstOutput ?? FirstEvent) >= TimeSpan.FromSeconds(5);
    internal bool Counted => Outcome is not (Result.Cancelled or Result.Running or Result.Unverified);

    internal static Match Compare(string? sent, string? received)
    {
        if (string.IsNullOrWhiteSpace(sent) || string.IsNullOrWhiteSpace(received)) return Match.Unknown;
        if (sent == received) return Match.Exact;
        if (received.Length == sent.Length + 11 && received.StartsWith(sent + "-", StringComparison.Ordinal)
            && DateOnly.TryParseExact(received.AsSpan(sent.Length + 1), "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
            return Match.Alias;
        return Match.Different;
    }
}

internal sealed record QuotaWindow(int Remaining, int? Minutes, DateTimeOffset? Reset)
{
    public string Label => Minutes switch
    {
        null or <= 0 => "当前周期",
        int n when n % 1440 == 0 => $"{n / 1440} 天",
        int n when n % 60 == 0 => $"{n / 60} 小时",
        int n => $"{n} 分钟"
    };
}

internal sealed record QuotaSnapshot(QuotaWindow[] Windows, DateTimeOffset ReadAt, bool? Allowed);
internal sealed record Snapshot(RequestSample[] History, RequestSample? Current, int Active,
    QuotaSnapshot? Quota, string? QuotaError, string? GatewayError, bool Running, int WebSockets, string? Account, UsageTotals Totals)
{
    public RequestSample? Latest => Current ?? History.LastOrDefault();
    public int Total => History.Count(s => s.Counted);
    public int Completed => History.Count(s => s.Outcome == Result.Complete);
    public string Health => Total == 0 ? "—" : $"{Math.Round(Completed * 100d / Total)}%";
    public QuotaWindow? Window => Quota?.Windows.FirstOrDefault();
    public bool Stale => QuotaError != null || Window?.Reset <= DateTimeOffset.UtcNow ||
                         Quota?.ReadAt < DateTimeOffset.UtcNow.AddMinutes(-10);
}

internal sealed class MonitorState
{
    internal const int Capacity = 20;
    private readonly Lock _gate = new();
    private readonly Queue<RequestSample> _history = new(Capacity);
    private readonly Dictionary<long, RequestSample> _pending = [];
    private long _lastId;
    private QuotaSnapshot? _quota;
    private string? _quotaError, _gatewayError, _account;
    private bool _running;
    private int _webSockets;
    private UsageTotals _totals;

    public void SocketOpened() { lock (_gate) _webSockets++; }
    public void SocketClosed() { lock (_gate) _webSockets--; }

    public Snapshot Read()
    {
        lock (_gate)
            return new(_history.ToArray(), _pending.Values.MaxBy(r => r.Number), _pending.Count,
                _quota, _quotaError, _gatewayError, _running, _webSockets, _account, _totals);
    }

    public void SetAccount(string? account)
    {
        lock (_gate)
        {
            if (_account != account)
            {
                _quota = null;
                _quotaError = null;
            }
            _account = account;
        }
    }

    public void SetQuota(QuotaSnapshot quota)
    {
        lock (_gate) { _quota = quota; _quotaError = null; }
    }

    public void QuotaFailed(string error)
    {
        lock (_gate) _quotaError = error;
    }

    public void SetGateway(bool running, string? error = null)
    {
        lock (_gate) { _running = running; _gatewayError = error; }
    }

    public Attempt Begin(Transport transport, string? model, string? effort = null)
    {
        RequestSample sample;
        lock (_gate)
        {
            sample = new(++_lastId, DateTimeOffset.Now, transport, model, null, Result.Running,
                TimeSpan.Zero, null, null, null, effort);
            _pending.Add(sample.Number, sample);
        }
        return new(this, sample);
    }

    internal void Update(RequestSample sample)
    {
        lock (_gate)
        {
            if (!_pending.ContainsKey(sample.Number)) return;
            if (sample.Outcome == Result.Running) _pending[sample.Number] = sample;
            else
            {
                _pending.Remove(sample.Number);
                if (_history.Count == Capacity) _history.Dequeue();
                _history.Enqueue(sample);
                _totals = _totals.Add(sample);
            }
        }
    }
}

internal sealed class Attempt(MonitorState owner, RequestSample initial)
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private RequestSample _sample = initial;
    public string? Id { get; private set; }
    public bool Done => _sample.Outcome != Result.Running;
    public bool ObservationLost { get; set; }

    public void SetRequested(string? model, string? effort)
    {
        if (Done) return;
        _sample = _sample with { Requested = model, Effort = effort };
        owner.Update(_sample);
    }

    public void Event(WireEvent e)
    {
        if (Done) return;
        var (kind, _, id, model, code, status, _, effort, usage) = e;
        if (Id != null && id != null && Id != id) { ObservationLost = true; return; }
        Id ??= id;
        if (usage != null || (_sample.Effort == null && effort != null))
            _sample = _sample with { Usage = usage ?? _sample.Usage, Effort = _sample.Effort ?? effort };
        bool output = kind is "response.output_text.delta" or "response.function_call_arguments.delta"
            or "response.reasoning_summary_text.delta" or "response.output_item.done" or "response.refusal.delta";
        if (_sample.FirstEvent == null || (output && _sample.FirstOutput == null) ||
            (model != null && model != _sample.Returned))
        {
            var elapsed = Stopwatch.GetElapsedTime(_start);
            _sample = _sample with
            {
                FirstEvent = _sample.FirstEvent ?? elapsed,
                FirstOutput = _sample.FirstOutput ?? (output ? elapsed : null),
                Returned = model ?? _sample.Returned
            };
            owner.Update(_sample);
        }
        switch (kind)
        {
            case "response.completed": End(Result.Complete); break;
            case "response.incomplete": End(Result.Incomplete, "生成未完成"); break;
            case "response.cancelled": case "response.canceled": End(Result.Cancelled, "已取消"); break;
            case "response.failed":
            case "error":
                bool limited = status == 429 || code is "rate_limit_exceeded" or "usage_limit_reached" or "rate_limit_reached" or "insufficient_quota";
                End(limited ? Result.Limited : Result.Failed, limited ? "额度或速率受限" : status > 0 ? $"错误 {status}" : "上游错误");
                break;
        }
    }

    public void HttpError(int status) => End(status == 429 ? Result.Limited : Result.Failed, $"HTTP {status}");

    public void End(Result result, string? reason = null)
    {
        if (Done) return;
        if (ObservationLost && result == Result.Interrupted)
        {
            result = Result.Unverified;
            reason = "事件无法解析";
        }
        _sample = _sample with
        {
            Outcome = result, Duration = Stopwatch.GetElapsedTime(_start), Reason = reason,
            Cost = _sample.Usage?.Estimate(_sample.Returned)
        };
        owner.Update(_sample);
    }
}
