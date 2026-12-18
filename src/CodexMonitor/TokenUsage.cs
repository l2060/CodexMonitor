using System.Globalization;

namespace CodexMonitor;

// Cached reads and writes are subsets of input. Reasoning is a subset of output.
internal sealed record TokenUsage(int Input, int Output, int? Cached, int? Reasoning,
    int Writes, int? LongWrites, string? Tier)
{
    public long Total => (long)Input + Output;

    public static TokenUsage? Parse(JsonElement response)
    {
        static JsonElement Field(JsonElement element, string key) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var field) ? field : default;
        static int? Count(JsonElement element, string key)
        {
            var field = Field(element, key);
            return field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out int n) && n >= 0 ? n : null;
        }

        var usage = Field(response, "usage");
        if (Count(usage, "input_tokens") is not int input || Count(usage, "output_tokens") is not int output) return null;
        var details = Field(usage, "input_tokens_details");
        var cached = Count(details, "cached_tokens");
        var reasoning = Count(Field(usage, "output_tokens_details"), "reasoning_tokens");
        var writes = Count(details, "cache_write_tokens") ?? 0;
        var ttl = Field(details, "cache_write_tokens_details");
        int? longWrites = Count(ttl, "ttl_12h_tokens");
        if (longWrites > writes || (longWrites.HasValue && Count(ttl, "ttl_30m_tokens") is int shortWrites &&
            shortWrites != writes - longWrites)) longWrites = null;
        if (writes > input || cached > input - writes || reasoning > output) return null;
        var tier = Field(response, "service_tier");
        return new(input, output, cached, reasoning, writes, longWrites,
            tier.ValueKind == JsonValueKind.String ? tier.GetString() : null);
    }

    public decimal? Estimate(string? returned)
    {
        if (returned == null || (Cached == null && Input > 0) || (Writes > 0 && LongWrites == null)) return null;
        var price = TokenPrice.For(returned, Input, Tier);
        if (price == null) return null;
        int cached = Cached ?? 0, longWrites = LongWrites ?? 0;
        decimal plain = Input - cached - Writes;
        decimal weighted = plain + (Writes - longWrites) * 1.25m + longWrites * 2.5m;
        return (weighted * price.Input + cached * price.Cached + Output * price.Output) / 1_000_000m;
    }
}

// USD per million tokens. Snapshot 2026-12-18, https://developers.openai.com/api/docs/pricing/
internal sealed record TokenPrice(decimal Input, decimal Cached, decimal Output)
{
    public static TokenPrice? For(string model, int input, string? tier)
    {
        if (model.Length > 11 && model[^11] == '-' &&
            DateOnly.TryParseExact(model.AsSpan(model.Length - 10), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _)) model = model[..^11];
        TokenPrice? rate = model switch
        {
            "gpt-6.3-astra" or "gpt-6.2-astra" => new(8, .4m, 40),
            "gpt-6.2-sol" or "gpt-6.1-sol" => new(2, .1m, 10),
            "gpt-6.1-terra" => new(1, .05m, 5),
            "gpt-6-luna" => new(.1m, .01m, .5m),
            "gpt-5.6-luna" => new(.2m, .02m, 1.2m),
            "gpt-5.5" => new(5, .5m, 30),
            "gpt-5.4" => new(2.5m, .25m, 15),
            "gpt-5.4-mini" => new(.75m, .075m, 4.5m),
            "gpt-5.3-codex" => new(1.75m, .175m, 14),
            _ => null
        };
        if (rate == null) return null;
        var speed = tier switch
        {
            null or "default" or "standard" or "auto" => 1m,
            "fast" or "priority" when model is "gpt-6.3-astra" or "gpt-6.2-astra" or "gpt-6.2-sol"
                or "gpt-6.1-terra" or "gpt-6-luna" => 2m,
            _ => 0m
        };
        if (speed == 0) return null;
        bool extended = input > 272_000 && model is not ("gpt-5.4-mini" or "gpt-5.3-codex" or "gpt-5.6-luna");
        decimal factor = speed * (extended ? 2 : 1);
        return new(rate.Input * factor, rate.Cached * factor, rate.Output * speed * (extended ? 1.5m : 1));
    }
}

internal readonly record struct UsageTotals(long Tokens, decimal Cost, long Measured, long Priced)
{
    internal UsageTotals Add(RequestSample sample) => sample.Usage == null ? this :
        new(Tokens + sample.Usage.Total, Cost + (sample.Cost ?? 0), Measured + 1,
            Priced + (sample.Cost.HasValue ? 1 : 0));
}
