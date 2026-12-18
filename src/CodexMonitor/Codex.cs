using Tomlyn;
using Tomlyn.Syntax;
using Table = System.Collections.Generic.Dictionary<string, object>;

namespace CodexMonitor;

internal static class Codex
{
    internal const int Port = 17890;
    internal const string SingleName = @"Local\CodexMonitor.App.v1";
    internal const string ShowName = @"Local\CodexMonitor.Show.v1";
    internal const string MonitorProvider = "codex-monitor";
    internal static string Home => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.GetEnvironmentVariable("CODEX_HOME") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")));
    internal static string Endpoint => $"https://127.0.0.1:{Port}{LocalClient.Prefix}";

    internal static ProcessStartInfo StartInfo()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string part in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string dir = part.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            string native = Path.Combine(dir, "codex.exe");
            if (File.Exists(native)) return new(native) { UseShellExecute = false };
            if (!File.Exists(Path.Combine(dir, "codex.cmd")) && !File.Exists(Path.Combine(dir, "codex.ps1"))) continue;
            var module = Path.Combine(dir, @"node_modules\@openai\codex");
            foreach (string root in new[] { Path.Combine(module, @"node_modules\@openai\codex-win32-x64"), module, Path.Combine(dir, @"node_modules\@openai\codex-win32-x64") })
            {
                foreach (string bin in new[] { @"bin\codex.exe", @"codex\codex.exe" })
                {
                    var exe = Path.Combine(root, @"vendor\x86_64-pc-windows-msvc", bin);
                    if (!File.Exists(exe)) continue;
                    var pi = new ProcessStartInfo(exe) { UseShellExecute = false };
                    pi.Environment["CODEX_MANAGED_BY_NPM"] = "1";
                    pi.Environment["CODEX_MANAGED_PACKAGE_ROOT"] = module;
                    pi.Environment["PATH"] = Path.Combine(root, @"vendor\x86_64-pc-windows-msvc\codex-path") + Path.PathSeparator + path;
                    return pi;
                }
            }
        }
        throw new FileNotFoundException("Codex CLI not found");
    }

    // Read only scalar settings and table boundaries. Tomlyn's reflection-based
    // object mapper cannot be trimmed safely for a native executable.
    internal static Table Settings(string text)
    {
        var doc = Toml.Parse(text);
        if (doc.HasErrors) throw new InvalidDataException("Codex 配置无法解析");
        var root = new Table();
        foreach (var pair in doc.KeyValues) Add(root, pair);
        foreach (var section in doc.Tables)
        {
            if (section is TableArraySyntax) continue;
            var table = Child(root, Name(section.Name!.Key));
            foreach (var part in section.Name.DotKeys) table = Child(table, Name(part.Key));
            foreach (var pair in section.Items) Add(table, pair);
        }
        return root;

        static string Name(BareKeyOrStringValueSyntax? value) => value switch
        {
            BareKeySyntax key => key.Key!.Text!,
            StringValueSyntax quoted => quoted.Value!,
            _ => throw new InvalidDataException("无效的配置键名")
        };
        static Table Child(Table parent, string name)
        {
            if (!parent.TryGetValue(name, out var value)) parent[name] = value = new Table();
            return value as Table ?? throw new InvalidDataException("配置表冲突");
        }
        static void Add(Table table, KeyValueSyntax entry)
        {
            string key = Name(entry.Key!.Key);
            foreach (var part in entry.Key.DotKeys)
            {
                table = Child(table, key);
                key = Name(part.Key);
            }
            if (entry.Value is InlineTableSyntax inline)
            {
                var child = Child(table, key);
                foreach (var item in inline.Items) Add(child, item.KeyValue!);
            }
            else table[key] = entry.Value switch
            {
                StringValueSyntax str => str.Value!,
                BooleanValueSyntax b => b.Value,
                _ => entry.Value!
            };
        }
    }

    // Keep custom provider IDs. Incompatible deployments use the unmodified CLI.
    internal static string? Provider(string config)
    {
        var root = Settings(config);
        if (root.ContainsKey("profile") || root.ContainsKey("chatgpt_base_url") || root.ContainsKey("openai_base_url"))
            return null;
        root.TryGetValue("model_providers", out var table);
        if (!root.TryGetValue("model_provider", out var id) || id is "openai")
        {
            // Avoid merging credentials or headers from a pre-existing provider.
            if (table != null && (table is not Table entries ||
                entries.ContainsKey(MonitorProvider) || entries.ContainsKey("openai"))) return null;
            return "openai";
        }
        if (id is not string name || name.Length == 0 ||
            !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            table is not Table providers ||
            !providers.TryGetValue(name, out var value) || value is not Table provider ||
            !provider.TryGetValue("requires_openai_auth", out var auth) || auth is not true) return null;
        foreach (var key in provider.Keys)
        {
            if (key == "base_url" && provider[key] is string u &&
                u.TrimEnd('/') == "https://chatgpt.com/backend-api/codex") continue;
            if (key is not ("name" or "requires_openai_auth" or "wire_api" or "supports_websockets"
                or "request_max_retries" or "stream_max_retries" or "stream_idle_timeout_ms"
                or "websocket_connect_timeout_ms")) return null;
        }
        return name;
    }

    // The built-in provider also supports API keys. Only route ChatGPT sessions
    // to the ChatGPT backend, without opening the user's credential file.
    internal static bool UsesChatGpt(ProcessStartInfo info)
    {
        foreach (var key in new[] { "OPENAI_BASE_URL", "OPENAI_API_KEY", "CODEX_API_KEY" })
            if (info.Environment.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)) return false;
        info.ArgumentList.Add("login");
        info.ArgumentList.Add("status");
        info.CreateNoWindow = info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        using var process = Process.Start(info) ?? throw new InvalidOperationException();
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(3000))
        {
            process.Kill(true);
            return false;
        }
        return process.ExitCode == 0 && (IsChatGpt(stderr.Result) || IsChatGpt(stdout.Result));

        static bool IsChatGpt(string output) => output.Split('\n').Any(line => line.Trim() == "Logged in using ChatGPT");
    }
}
