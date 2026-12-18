namespace CodexMonitor;

internal sealed class QuotaService(MonitorState state)
{
    private readonly SemaphoreSlim _wake = new(0, 1);
    internal void Refresh()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            TimeSpan delay = TimeSpan.FromMinutes(4);
            try
            {
                var quota = await ReadAsync(stop);
                state.SetQuota(quota);
                foreach (var window in quota.Windows)
                {
                    if (window.Reset is not { } reset) continue;
                    var due = reset - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
                    if (due < delay) delay = due < TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : due;
                }
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                state.QuotaFailed(ex switch
                {
                    FileNotFoundException => "找不到 Codex CLI",
                    OperationCanceledException => "额度查询超时",
                    InvalidDataException => "暂无额度信息，请检查 Codex 登录",
                    _ => "额度暂不可用"
                });
                delay = TimeSpan.FromSeconds(90);
            }
            await _wake.WaitAsync(delay, stop);
        }
    }

    // Use Codex's signed-in session without opening its credentials file.
    private async Task<QuotaSnapshot> ReadAsync(CancellationToken stop)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stop);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = budget.Token;
        var info = Codex.StartInfo();
        info.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        info.ArgumentList.Add("app-server");
        info.ArgumentList.Add("--stdio");
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardOutputEncoding = Encoding.UTF8;
        info.StandardInputEncoding = new UTF8Encoding(false);
        info.CreateNoWindow = true;
        using var proc = Process.Start(info) ?? throw new FileNotFoundException();
        var discard = proc.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
        try
        {
            await Send("""{"id":1,"method":"initialize","params":{"clientInfo":{"name":"codex_monitor","title":"Codex Monitor","version":"1.0.0"}}}""");
            using var init = await Receive(1);
            await Send("""{"method":"initialized","params":{}}""");
            await Send("""{"id":2,"method":"account/read","params":{"refreshToken":false}}""");
            try
            {
                using var account = await Receive(2);
                state.SetAccount(AccountName(account.RootElement.GetProperty("result")));
            }
            catch (InvalidDataException)
            {
                // Older servers can still provide quota even if account/read is unavailable.
                state.SetAccount(null);
            }
            await Send("""{"id":3,"method":"account/rateLimits/read","params":{"excludeResetCreditDetails":true}}""");
            using var limits = await Receive(3);
            return Parse(limits.RootElement.GetProperty("result"));
        }
        finally
        {
            try { proc.StandardInput.Close(); } catch (IOException) { }
            using var grace = new CancellationTokenSource(1500);
            try { await proc.WaitForExitAsync(grace.Token); }
            catch (OperationCanceledException) { if (!proc.HasExited) proc.Kill(true); }
            budget.Cancel();
            try { await discard; } catch (Exception e) when (e is IOException or OperationCanceledException) { }
        }

        Task Send(string message) => proc.StandardInput.WriteLineAsync(message.AsMemory(), ct);
        async Task<JsonDocument> Receive(int id)
        {
            while (await proc.StandardOutput.ReadLineAsync(ct) is string line)
            {
                var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.TryGetProperty("id", out var got) && got.ValueKind == JsonValueKind.Number && got.TryGetInt32(out int n) && n == id)
                {
                    if (root.TryGetProperty("result", out _)) return doc;
                    doc.Dispose();
                    throw new InvalidDataException();
                }
                doc.Dispose();
            }
            throw new InvalidDataException();
        }
    }

    private static string? AccountName(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("account", out var account)) return null;
        if (account.ValueKind == JsonValueKind.Null) return "未登录";
        if (account.ValueKind != JsonValueKind.Object) return null;
        if (account.TryGetProperty("email", out var email) && email.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(email.GetString())) return email.GetString()!.Trim();
        return account.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            ? type.GetString() switch
            {
                "apiKey" => "API Key",
                "chatgpt" => "ChatGPT（未提供邮箱）",
                "amazonBedrock" => "Amazon Bedrock",
                _ => null
            } : null;
    }

    internal static QuotaSnapshot Parse(JsonElement result)
    {
        JsonElement bucket;
        if (!(result.TryGetProperty("rateLimitsByLimitId", out var all) && all.ValueKind == JsonValueKind.Object &&
              all.TryGetProperty("codex", out bucket)) && !result.TryGetProperty("rateLimits", out bucket))
            throw new InvalidDataException();

        var windows = new List<QuotaWindow>(2);
        foreach (string key in new[] { "primary", "secondary" })
        {
            if (!bucket.TryGetProperty(key, out var w) || w.ValueKind != JsonValueKind.Object ||
                !w.TryGetProperty("usedPercent", out var u) || u.ValueKind != JsonValueKind.Number ||
                !u.TryGetDouble(out var used) || !double.IsFinite(used)) continue;
            int? minutes = w.TryGetProperty("windowDurationMins", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out int n) ? n : null;
            DateTimeOffset? reset = w.TryGetProperty("resetsAt", out var t) && t.ValueKind == JsonValueKind.Number &&
                t.TryGetInt64(out long seconds) && seconds is > 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
            windows.Add(new((int)Math.Round(Math.Clamp(100 - used, 0, 100)), minutes, reset));
        }
        if (windows.Count == 0) throw new InvalidDataException();
        bool? allowed = result.TryGetProperty("ordinaryUsageAllowed", out var value) &&
            value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
        return new(windows.OrderBy(w => w.Remaining).ToArray(), DateTimeOffset.Now, allowed);
    }
}
