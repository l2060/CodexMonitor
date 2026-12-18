using System.Buffers;
using System.IO.Compression;
using ZstdSharp;

namespace CodexMonitor;

// No user text, headers or tool arguments are retained by the state model.
internal readonly record struct WireEvent(string Type, string Lane, string? Id, string? Model,
    string? ErrorCode, int? Status, bool Warmup, string? Effort = null, TokenUsage? Usage = null)
{
    public bool Terminal => Type is "response.completed" or "response.failed" or "response.incomplete"
        or "response.cancelled" or "response.canceled" or "error";
    public bool Relevant => Type.StartsWith("response.", StringComparison.Ordinal) || Type == "error";

    public static string? ModelId(string? s) => s is { Length: > 0 and <= 128 } &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':' or '/') ? s : null;

    // Never infer effort from instructions or tool arguments embedded in the request.
    private static (string? Model, string? Effort) RequestInfo(ReadOnlySpan<byte> bytes)
    {
        string? model = null, effort = null;
        try
        {
            var reader = new Utf8JsonReader(bytes, false, default);
            bool reasoning = false;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                if (reader.CurrentDepth == 1) reasoning = reader.ValueTextEquals("reasoning"u8);
                bool isModel = reader.CurrentDepth == 1 && reader.ValueTextEquals("model"u8);
                bool isEffort = (reader.CurrentDepth == 2 && reasoning && reader.ValueTextEquals("effort"u8)) ||
                    (reader.CurrentDepth == 1 && reader.ValueTextEquals("reasoning_effort"u8));
                if ((!isModel && !isEffort) || !reader.Read() || reader.TokenType != JsonTokenType.String ||
                    reader.ValueSpan.Length > 128) continue;
                if (isModel) model = ModelId(reader.GetString());
                else effort = ModelId(reader.GetString());
                if (model != null && effort != null) break;
            }
        }
        catch (JsonException) { }
        return (model, effort);
    }

    // Inspect only unambiguous metadata from an oversized WebSocket message.
    // Never guess the lane from payload strings or a nested tool's "model" property.
    internal static WireEvent? Prefix(ReadOnlySpan<byte> bytes)
    {
        string? type = null, model = null, id = null;
        string lane = "";
        bool warmup = false, response = false;
        try
        {
            var reader = new Utf8JsonReader(bytes, false, default);
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth > 2) continue;
                bool top = reader.CurrentDepth == 1;
                if (top) response = reader.ValueTextEquals("response"u8);
                if (!top && !response) continue;
                if (reader.ValueSpan.Length > 32) continue;
                string? name = reader.GetString();
                if (!reader.Read()) break;
                if (top && name == "generate") warmup = reader.TokenType == JsonTokenType.False;
                if (reader.TokenType != JsonTokenType.String || reader.ValueSpan.Length > 256) continue;
                if (top && name == "type") type = reader.GetString();
                if (top && name == "stream_id") lane = reader.GetString() ?? "";
                if (name == "model") model = ModelId(reader.GetString());
                if ((!top && name == "id") || (top && name == "response_id")) id = reader.GetString();
            }
        }
        catch (JsonException) { return null; }
        return type == null ? null : new(type, lane, id, model, null, null, warmup, warmup || type != "response.create" ? null : RequestInfo(bytes).Effort);
    }

    internal static (string? Model, string? Effort) RequestInfo(byte[] bytes, int length, string compression)
    {
        if (string.IsNullOrEmpty(compression) || compression == "identity") return RequestInfo(bytes.AsSpan(0, length));
        try
        {
            using var src = new MemoryStream(bytes, 0, length, false);
            using Stream? decoded = compression switch
            {
                "zstd" => new DecompressionStream(src),
                "gzip" => new GZipStream(src, CompressionMode.Decompress),
                "br" => new BrotliStream(src, CompressionMode.Decompress),
                "deflate" => new ZLibStream(src, CompressionMode.Decompress),
                _ => null
            };
            if (decoded == null) return default;
            const int limit = 4 * 1024 * 1024;
            byte[] dst = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                int len = 0;
                while (len < limit)
                {
                    if (len == dst.Length)
                    {
                        var meta = RequestInfo(dst.AsSpan(0, len));
                        if (meta.Model != null && meta.Effort != null) return meta;
                        var larger = ArrayPool<byte>.Shared.Rent(Math.Min(limit, len * 2));
                        dst.AsSpan(0, len).CopyTo(larger);
                        ArrayPool<byte>.Shared.Return(dst, true);
                        dst = larger;
                    }
                    int n;
                    try { n = decoded.Read(dst, len, Math.Min(limit, dst.Length) - len); }
                    catch (Exception e) when (e is InvalidDataException or IOException or ZstdException) { break; }
                    if (n == 0) break;
                    len += n;
                }
                return RequestInfo(dst.AsSpan(0, len));
            }
            finally { ArrayPool<byte>.Shared.Return(dst, clearArray: true); }
        }
        catch (Exception e) when (e is InvalidDataException or IOException or ZstdException or ArgumentException) { }
        return default;
    }

    public static WireEvent? Parse(ReadOnlyMemory<byte> bytes, bool nonStreaming = false)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            string? kind = Str(root, "type");
            var r = Child(root, "response");
            if (nonStreaming)
            {
                r = root;
                kind = Str(root, "status") switch
                {
                    "completed" => "response.completed",
                    "failed" => "response.failed",
                    "incomplete" => "response.incomplete",
                    "cancelled" => "response.cancelled",
                    _ => null
                };
            }
            if (kind == null) return null;
            var metadata = kind == "response.create" ? root : r;
            var error = Child(root, "error");
            var status = Child(root, "status");
            return new(kind, Str(root, "stream_id") ?? "", Str(r, "id") ?? Str(root, "response_id"),
                ModelId(Str(metadata, "model")),
                Str(error, "code") ?? Str(Child(r, "error"), "code") ?? Str(error, "type") ?? Str(root, "code"),
                status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out int n) ? n : null,
                Child(root, "generate").ValueKind == JsonValueKind.False,
                ModelId(Str(Child(metadata, "reasoning"), "effort") ?? Str(metadata, "reasoning_effort")),
                TokenUsage.Parse(r));
        }
        catch (JsonException) { return null; }

        static JsonElement Child(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var child) ? child : default;
        static string? Str(JsonElement e, string name)
        {
            var v = Child(e, name);
            return v.ValueKind == JsonValueKind.String && v.GetString() is { Length: <= 256 } text ? text : null;
        }
    }
}

// Handles split UTF-8, CR/LF/CRLF, SSE comments and multiline data. One bounded event at a time.
internal sealed class SseReader(Attempt attempt)
{
    private const int Max = 4 * 1024 * 1024;
    private readonly MemoryStream _line = new(), _data = new();
    private bool _cr, _skipping;
    public void Feed(ReadOnlySpan<byte> block)
    {
        while (!block.IsEmpty && !attempt.Done)
        {
            if (_cr && block[0] == 10) { block = block[1..]; _cr = false; continue; }
            _cr = false;
            int pos = block.IndexOfAny((byte)10, (byte)13);
            var part = pos < 0 ? block : block[..pos];
            if (_line.Length + part.Length > Max) { _skipping = true; attempt.ObservationLost = true; }
            if (!_skipping) _line.Write(part);
            if (pos < 0) return;
            _cr = block[pos] == 13;
            block = block[(pos + 1)..];
            if (_skipping) { _data.SetLength(0); _skipping = false; }
            else Line();
            _line.SetLength(0);
        }
    }
    private void Line()
    {
        var line = _line.GetBuffer().AsSpan(0, (int)_line.Length);
        if (line.StartsWith("\uFEFF"u8)) line = line[3..];
        if (line.IsEmpty) { Dispatch(); return; }
        if (!line.StartsWith("data:"u8)) return;
        line = line[5..];
        if (!line.IsEmpty && line[0] == ' ') line = line[1..];
        if (_data.Length + line.Length > Max) { _data.SetLength(0); attempt.ObservationLost = true; return; }
        if (_data.Length > 0) _data.WriteByte(10);
        _data.Write(line);
    }

    private void Dispatch()
    {
        if (_data.Length == 0 || attempt.Done) return;
        var bytes = _data.GetBuffer().AsMemory(0, (int)_data.Length);
        if (WireEvent.Parse(bytes) is { } e)
        {
            if (e.Relevant) attempt.Event(e);
        }
        else if (!bytes.Span.SequenceEqual("[DONE]"u8)) attempt.ObservationLost = true;
        _data.SetLength(0);
    }

    public void Finish()
    {
        if (_line.Length > 0 && !_skipping) Line();
        Dispatch();
        attempt.End(Result.Interrupted, "缺少结束事件");
    }
}

// A WebSocket may interleave multiple named streams. A lane is FIFO; warmups occupy a slot
// but never contribute a sample. Each direction has its own transport pump.
internal sealed class SocketObserver(MonitorState state)
{
    private sealed class Slot(Attempt? attempt)
    {
        public Attempt? Attempt { get; } = attempt;
        public string? Id;
    }
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Queue<Slot>> _lanes = new(StringComparer.Ordinal);

    internal void Observe(bool outbound, ReadOnlyMemory<byte> packet, bool truncated = false)
    {
        var parsed = truncated ? WireEvent.Prefix(packet.Span) : WireEvent.Parse(packet);
        if (parsed is not { } e)
        {
            lock (_gate)
                foreach (var lane in _lanes.Values)
                    if (lane.TryPeek(out var pending) && pending.Attempt is { } sample) sample.ObservationLost = true;
            return;
        }
        lock (_gate)
        {
            if (outbound)
            {
                if (e.Type != "response.create") return;
                if (!_lanes.TryGetValue(e.Lane, out var queue)) _lanes.Add(e.Lane, queue = new());
                queue.Enqueue(new(e.Warmup ? null : state.Begin(Transport.WebSocket, e.Model, e.Effort)));
                return;
            }
            if (!e.Relevant) return;
            if (!_lanes.TryGetValue(e.Lane, out var seq) || !seq.TryPeek(out var slot)) return;
            if (slot.Id != null && e.Id != null && slot.Id != e.Id)
            {
                if (e.Type != "response.created" || seq.Count < 2) return;
                seq.Dequeue().Attempt?.End(Result.Unverified, "未收到结束事件");
                slot = seq.Peek();
            }
            slot.Id ??= e.Id;
            if (truncated && e.Terminal) slot.Attempt?.End(Result.Unverified, "结束事件过大");
            else slot.Attempt?.Event(e);
            if (e.Terminal)
            {
                seq.Dequeue();
                if (seq.Count == 0) _lanes.Remove(e.Lane);
            }
        }
    }

    internal void Finish(bool cancelled)
    {
        lock (_gate)
        {
            foreach (var slot in _lanes.Values.SelectMany(lane => lane))
                slot.Attempt?.End(cancelled ? Result.Cancelled : Result.Interrupted, cancelled ? "客户端取消" : "连接中断");
            _lanes.Clear();
        }
    }
}
