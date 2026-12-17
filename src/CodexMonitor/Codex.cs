using Tomlyn;
using System.Runtime.InteropServices;
using System.Net.Http;
using System.Net;

namespace CodexMonitor;

internal static class Codex
{
    internal const int Port = 17890;
    internal const string ReadyName = @"Local\CodexMonitor.Ready.v1";
    internal const string SingleName = @"Local\CodexMonitor.App.v1";
    internal const string ShowName = @"Local\CodexMonitor.Show.v1";
    internal const string MonitorProvider = "codex-monitor";
    public static string Launcher => Path.Combine(AppContext.BaseDirectory, "codex-mon.cmd");
    public static string LaunchCommand => File.Exists(Launcher) ? "& '" + Launcher.Replace("'", "''") + "'"
        : "Start-Process -NoNewWindow -Wait -FilePath '" + Environment.ProcessPath!.Replace("'", "''") + "' -ArgumentList '--codex'";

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
            // The npm JS shim handles nonstandard package layouts.
            string js = Path.Combine(module, @"bin\codex.js");
            if (File.Exists(js))
            {
                string? node = path.Split(';').Where(d => Path.IsPathFullyQualified(d))
                    .Select(d => Path.Combine(d, "node.exe")).FirstOrDefault(File.Exists);
                if (node == null) continue;
                var pi = new ProcessStartInfo(node) { UseShellExecute = false };
                pi.ArgumentList.Add(js);
                return pi;
            }
        }
        throw new FileNotFoundException("Codex CLI not found");
    }

    internal static void Configure(ProcessStartInfo info, LocalIdentity identity, int port, string provider, string[] args)
    {
        info.Environment["CODEX_CA_CERTIFICATE"] = identity.TrustBundle();
        info.Environment[LocalIdentity.KeyVariable] = identity.AccessKey;
        var noProxy = Environment.GetEnvironmentVariable("NO_PROXY");
        info.Environment["NO_PROXY"] = string.IsNullOrWhiteSpace(noProxy) ? "127.0.0.1,localhost" : noProxy + ",127.0.0.1,localhost";
        info.ArgumentList.Add("--no-daemon");
        // The CLI reserves "openai" and rejects model_providers.openai.* overrides.
        if (provider == "openai")
        {
            provider = MonitorProvider;
            AddConfig($"model_provider=\"{provider}\"");
            AddConfig($"model_providers.{provider}.name=\"OpenAI\"");
            AddConfig($"model_providers.{provider}.requires_openai_auth=true");
            AddConfig($"model_providers.{provider}.wire_api=\"responses\"");
            AddConfig($"model_providers.{provider}.supports_websockets=true");
        }
        AddConfig($"model_providers.{provider}.base_url=\"https://127.0.0.1:{port}/backend-api/codex\"");
        AddConfig($"model_providers.{provider}.env_http_headers.{LocalIdentity.Header}=\"{LocalIdentity.KeyVariable}\"");
        foreach (string arg in args) info.ArgumentList.Add(arg);
        void AddConfig(string val) { info.ArgumentList.Add("-c"); info.ArgumentList.Add(val); }
    }

    [DllImport("kernel32.dll")] private static extern bool AttachConsole(uint pid);

    internal static async Task<bool> IsHealthy(LocalIdentity identity, int port)
    {
        using var handler = new HttpClientHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                cert != null && cert.RawData.AsSpan().SequenceEqual(identity.Certificate.RawData)
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(800) };
        using var request = new HttpRequestMessage(HttpMethod.Head, $"https://127.0.0.1:{port}/monitor/ready");
        request.Headers.Add(LocalIdentity.Header, identity.AccessKey);
        try
        {
            using var result = await http.SendAsync(request).ConfigureAwait(false);
            return result.StatusCode == HttpStatusCode.NoContent;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return false; }
    }

    // Reserved pre-launch status. Once Codex starts, never replay a user command.
    internal const int UseOriginal = 17891;
    // Keep custom provider IDs. Incompatible deployments use the unmodified CLI.
    internal static string? Provider(string config, string[] args)
    {
        for (int i = 0; i < args.Length && args[i] != "--"; i++)
        {
            var arg = args[i];
            if (arg is "--oss" or "--profile" or "--ignore-user-config" ||
                arg.StartsWith("--profile=", StringComparison.Ordinal) ||
                arg.StartsWith("-p", StringComparison.Ordinal)) return null;
            // Only inspect configuration flags, never the user's prompt.
            string? setting = arg switch
            {
                "-c" or "--config" when i + 1 < args.Length => args[++i],
                _ when arg.StartsWith("--config=", StringComparison.Ordinal) => arg[9..],
                _ when arg.StartsWith("-c", StringComparison.Ordinal) => arg[2..].TrimStart('='),
                _ => null
            };
            if (setting?.Split(['.', '='], 2)[0].Trim().Trim('"', '\'') is
                "model_provider" or "model_providers" or "openai_base_url" or "chatgpt_base_url" or "profile")
                return null;
        }
        var doc = Tomlyn.Toml.Parse(config);
        if (doc.HasErrors) return null;
        var root = doc.ToModel();
        if (root.ContainsKey("profile") || root.ContainsKey("chatgpt_base_url") || root.ContainsKey("openai_base_url"))
            return null;
        root.TryGetValue("model_providers", out var table);
        if (!root.TryGetValue("model_provider", out var id) || id is "openai")
        {
            // Avoid merging credentials or headers from a pre-existing provider.
            if (table != null && (table is not Tomlyn.Model.TomlTable entries ||
                entries.ContainsKey(MonitorProvider) || entries.ContainsKey("openai"))) return null;
            return "openai";
        }
        if (id is not string name || name.Length == 0 ||
            !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            table is not Tomlyn.Model.TomlTable providers ||
            !providers.TryGetValue(name, out var value) || value is not Tomlyn.Model.TomlTable provider ||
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

    internal static int Run(string[] args, bool optional = false)
    {
        // Attach to the caller's terminal. With redirected stdin/stdout, keep the
        // inherited pipes; do not allocate a second console or change handles.
        AttachConsole(uint.MaxValue);
        bool launched = false;
        try
        {
            var home = Environment.GetEnvironmentVariable("CODEX_HOME") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            var config = Path.Combine(home, "config.toml");
            var provider = Provider(File.Exists(config) ? File.ReadAllText(config) : "", args);
            if (provider == null || provider == "openai" && !UsesChatGpt(StartInfo()))
            {
                if (optional) return UseOriginal;
                var original = StartInfo();
                foreach (var arg in args) original.ArgumentList.Add(arg);
                using var direct = Process.Start(original)!;
                direct.WaitForExit();
                return direct.ExitCode;
            }
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyName);
            if (!ready.WaitOne(0))
            {
                if (optional) return UseOriginal;
                using var starter = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    Arguments = "--background"
                });
                if (!ready.WaitOne(TimeSpan.FromSeconds(25)))
                {
                    Console.Error.WriteLine("Codex Monitor: local HTTPS gateway unavailable. Check the tray menu or port 17890.");
                    return 2;
                }
            }
            using var identity = LocalIdentity.Read();
            if (optional && !IsHealthy(identity, Port).GetAwaiter().GetResult()) return UseOriginal;
            var info = StartInfo();
            Configure(info, identity, Port, provider, args);
            Console.CancelKeyPress += (_, e) => e.Cancel = true;
            using var process = Process.Start(info) ?? throw new InvalidOperationException();
            launched = true;
            process.WaitForExit();
            return optional && process.ExitCode == UseOriginal ? 1 : process.ExitCode;
        }
        catch (Exception ex)
        {
            if (optional && !launched) return UseOriginal;
            Console.Error.WriteLine(ex is FileNotFoundException ? "Codex CLI not found in PATH." :
                "Codex Monitor: could not launch Codex (" + ex.GetType().Name + ").");
            return 1;
        }
    }
}
