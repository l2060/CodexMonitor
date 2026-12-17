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
        // Preserve provider identity, model, login, transport and other provider headers.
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
    // Keep each host's provider ID. Incompatible deployments use the unmodified CLI.
    internal static string? Provider(string config, string[] args)
    {
        if (args.Any(arg => arg is "--oss" or "--profile" or "-p" or "--ignore-user-config"
            || arg.StartsWith("--profile=", StringComparison.Ordinal)
            || arg.Contains("model_provider", StringComparison.Ordinal))) return null;
        var doc = Tomlyn.Toml.Parse(config);
        if (doc.HasErrors) return null;
        var root = doc.ToModel();
        if (!root.TryGetValue("model_provider", out var id) || id is not string name ||
            name.Length == 0 || name == "openai" ||
            !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            !root.TryGetValue("model_providers", out var table) || table is not Tomlyn.Model.TomlTable providers ||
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
            var provider = File.Exists(config) ? Provider(File.ReadAllText(config), args) : null;
            if (provider == null)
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
