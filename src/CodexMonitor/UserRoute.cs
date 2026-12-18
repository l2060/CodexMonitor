using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Table = System.Collections.Generic.Dictionary<string, object>;

namespace CodexMonitor;

// Keep only the change we own. Codex can edit other settings during the session.
internal sealed class UserRoute : IDisposable
{
    private const string Variable = "CODEX_CA_CERTIFICATE";
    private static readonly string Journal = Path.Combine(LocalIdentity.Folder, "route.bin");
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal sealed record Change(string File, bool Created, string Provider, string Line,
        string OriginalLine, string Endpoint, string Bundle, string? Previous, RegistryValueKind Kind);
    private readonly Change _change;
    public string Bundle => _change.Bundle;

    private UserRoute(Change change) => _change = change;

    internal static UserRoute Enable(LocalIdentity identity)
    {
        string file = Path.Combine(Codex.Home, "config.toml");
        bool created = !File.Exists(file);
        var original = created ? [] : Read(file);
        string text = Decode(original);
        string provider = Codex.Provider(text) ?? throw new InvalidDataException("当前 Codex 提供商或地址不兼容");
        string nl = text.Contains("\r\n") ? "\r\n" : "\n";
        string key = provider == "openai" ? "openai_base_url" : "base_url";
        string line = $"{key} = \"{Codex.Endpoint}\" # CodexMonitor {Guid.NewGuid():N}";
        int offset = 0;
        string previousLine = "";
        if (provider != "openai")
        {
            // Only patch a conventional, unambiguous provider table.
            var section = Regex.Match(text, $@"(?m)^[ \t]*\[model_providers\.{Regex.Escape(provider)}\][ \t]*(?:#[^\n]*)?\r?\n");
            if (!section.Success) throw new InvalidDataException("无法安全修改自定义提供商");
            offset = section.Index + section.Length;
            var body = Regex.Split(text[offset..], @"(?m)^[ \t]*\[")[0];
            var url = Regex.Match(body, @"(?m)^[ \t]*base_url[ \t]*=[^\r\n]*(?:\r?\n|$)");
            if (url.Success) { offset += url.Index; previousLine = url.Value; }
        }
        string updated = text.Remove(offset, previousLine.Length).Insert(offset, line + nl);
        if (!Routed(updated, provider, Codex.Endpoint)) throw new InvalidDataException("无法校验 Codex 配置");

        using var env = Registry.CurrentUser.CreateSubKey("Environment");
        string? previous = Raw(env);
        var kind = previous == null ? RegistryValueKind.String : env.GetValueKind(Variable);
        string? ca = env.GetValue(Variable) as string ?? Environment.GetEnvironmentVariable(Variable) ??
            Environment.GetEnvironmentVariable("SSL_CERT_FILE");
        string bundle = identity.TrustBundle(ca);
        var change = new Change(file, created, provider, line, previousLine, Codex.Endpoint, bundle, previous, kind);
        var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(change, StorageJson.Default.Change), null, DataProtectionScope.CurrentUser);
        var temp = Journal + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temp, Journal);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        try
        {
            if (Raw(env) != previous) throw new IOException("用户证书变量已变更");
            env.SetValue(Variable, bundle, RegistryValueKind.String);
            Notify();
            Replace(file, original, updated, created);
            return new(change);
        }
        catch { Restore(change); throw; }
    }

    private static string? Raw(RegistryKey env) =>
        (string?)env.GetValue(Variable, null, RegistryValueOptions.DoNotExpandEnvironmentNames);

    private static bool Routed(string text, string provider, string endpoint)
    {
        var root = Codex.Settings(text);
        if (provider == "openai") return root.TryGetValue("openai_base_url", out var address) && Equals(address, endpoint);
        return root.TryGetValue("model_providers", out var providers) && providers is Table table &&
            table.TryGetValue(provider, out var item) && item is Table entry &&
            entry.TryGetValue("base_url", out var url) && Equals(url, endpoint);
    }

    private static byte[] Read(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("不自动改写链接配置文件");
        return File.ReadAllBytes(path);
    }

    private static int Bom(byte[] data) => data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
    private static string Decode(byte[] data) => Utf8.GetString(data.AsSpan(Bom(data)));

    private static void Replace(string file, byte[] original, string text, bool create)
    {
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, [.. original.AsSpan(0, Bom(original)), .. Utf8.GetBytes(text)]);
            if (create) File.Move(temp, file);
            else
            {
                if (!original.AsSpan().SequenceEqual(Read(file))) throw new IOException("配置文件已被其他程序修改");
                File.Replace(temp, file, null);
            }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static bool Pending => File.Exists(Journal);

    internal static void Recover()
    {
        if (!Pending) return;
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(Journal), null, DataProtectionScope.CurrentUser);
        Restore(JsonSerializer.Deserialize(bytes, StorageJson.Default.Change) ?? throw new InvalidDataException("无法读取上次的恢复记录"));
    }

    private static void Restore(Change change)
    {
        try
        {
            RestoreConfig(change);
        }
        finally
        {
            // A locked or invalid TOML file must not leave the CA override installed.
            using var env = Registry.CurrentUser.CreateSubKey("Environment");
            if (Raw(env) == change.Bundle)
            {
                if (change.Previous == null) env.DeleteValue(Variable, false);
                else env.SetValue(Variable, change.Previous, change.Kind);
                Notify();
            }
        }
        File.Delete(Journal);
    }

    private static void RestoreConfig(Change change)
    {
        if (File.Exists(change.File))
        {
            var bytes = Read(change.File);
            var text = Decode(bytes);
            var match = Regex.Match(text, @"(?m)^" + Regex.Escape(change.Line) + @"(?:\r?\n|$)");
            if (match.Success)
            {
                string result = text.Remove(match.Index, match.Length).Insert(match.Index, change.OriginalLine);
                if (change.Created && result.Length == 0 && bytes.AsSpan().SequenceEqual(Read(change.File))) File.Delete(change.File);
                else Replace(change.File, bytes, result, false);
            }
            else if (Routed(text, change.Provider, change.Endpoint))
                throw new InvalidDataException("网关配置行已改动，请检查 config.toml");
        }
    }

    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wparam, string lparam,
        uint flags, uint timeout, out nint result);
    private static void Notify() => SendMessageTimeout(0xffff, 0x1A, 0, "Environment", 2, 500, out _);

    public void Dispose() => Restore(_change);
}
