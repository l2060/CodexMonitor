using System.Security.Cryptography;

namespace CodexMonitor;

internal sealed class PowerShellIntegration(string path, string executable)
{
    private const string Begin = "# >>> Codex Monitor (pwsh) ";
    private const string End = "# <<< Codex Monitor (pwsh)";
    internal static PowerShellIntegration Current() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "PowerShell", "Microsoft.PowerShell_profile.ps1"), Environment.ProcessPath!);

    private static (string Text, Encoding Encoding, int Bom) Decode(byte[] bytes)
    {
        Encoding[] supported = [new UTF8Encoding(true, true), new UnicodeEncoding(false, true, true),
            new UnicodeEncoding(true, true, true)];
        var encoding = supported.FirstOrDefault(e => bytes.AsSpan().StartsWith(e.GetPreamble()))
            ?? new UTF8Encoding(false, true);
        int bom = encoding.GetPreamble().Length;
        return (encoding.GetString(bytes, bom, bytes.Length - bom), encoding, bom);
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static (int Start, int Length)? Locate(string text)
    {
        int first = text.IndexOf(Begin, StringComparison.Ordinal);
        int last = text.IndexOf(End, StringComparison.Ordinal);
        if (first < 0 && last < 0) return null;
        if (first <= 0 || last <= first || first != text.LastIndexOf(Begin, StringComparison.Ordinal)
            || last != text.LastIndexOf(End, StringComparison.Ordinal) || text[first-1] != '\n')
            throw new InvalidDataException("集成标记不完整或重复。已保留原文件。");
        int line = text.IndexOf('\n', first);
        int after = last + End.Length;
        if (line < 0 || line >= last || after < text.Length && text[after] is not ('\r' or '\n')
            || text[(first + Begin.Length)..line].TrimEnd('\r') != Hash(text[(line + 1)..last].ReplaceLineEndings("\n")))
            throw new InvalidDataException("集成块已被编辑。为保护你的修改，未自动覆盖。");
        int start = first >= 2 && text[first-2] == '\r' ? first-2 : first-1;
        return (start, after-start);
    }

    internal bool Registered => File.Exists(path) && Locate(Decode(File.ReadAllBytes(path)).Text) != null;

    internal void Set(bool enable)
    {
        bool existed = File.Exists(path);
        byte[] original = existed ? File.ReadAllBytes(path) : [];
        var (text, encoding, bom) = Decode(original);
        var block = Locate(text);
        if (enable == block.HasValue) return;
        if (text.Contains("# SIG # Begin signature block", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("配置文件已有签名，不能自动修改。");
        if (enable)
        {
            string nl = text.Contains('\n') && !text.Contains("\r\n") ? "\n" : "\r\n";
            string body = Script().ReplaceLineEndings("\n") + "\n";
            text += nl + Begin + Hash(body) + nl + body.ReplaceLineEndings(nl) + End;
        }
        else if (block is { } b) text = text.Remove(b.Start,b.Length);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, [..original.AsSpan(0,bom), ..encoding.GetBytes(text)]);
            if (existed)
            {
                if (!original.AsSpan().SequenceEqual(File.ReadAllBytes(path)))
                    throw new IOException("配置文件刚刚发生变化，请重试。");
                File.Replace(temp,path,null);
            }
            else File.Move(temp,path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // No monitor starts at shell startup. Only interactive invocation can opt into the running gateway.
    private string Script() => $$$"""
        if (-not (Test-Path Function:\codex) -and -not (Test-Path Alias:\codex)) {
            function global:codex {
                $nativeCodex = Get-Command codex -CommandType ExternalScript,Application -ErrorAction Stop | Select-Object -First 1
                if ($MyInvocation.ExpectingInput) {
                    $input | & $nativeCodex @args
                    return
                }
                $monitorPath = '{{{executable.Replace("'", "''")}}}'
                $readyHandle = $null
                $launcher = $null
                try {
                    $readyHandle = [System.Threading.EventWaitHandle]::OpenExisting('{{{Codex.ReadyName}}}')
                    if ($readyHandle.WaitOne(0) -and [IO.File]::Exists($monitorPath) -and
                        [IO.File]::ReadAllText('{{{path.Replace("'", "''")}}}').Contains('# <<< Codex Monitor' + ' (pwsh)')) {
                        $start = [Diagnostics.ProcessStartInfo]::new($monitorPath)
                        $start.UseShellExecute = $false
                        $start.WorkingDirectory = $PWD.ProviderPath
                        $start.ArgumentList.Add('--codex-if-ready')
                        foreach ($item in $args) { $start.ArgumentList.Add([string]$item) }
                        $launcher = [Diagnostics.Process]::Start($start)
                    }
                } catch {
                    # No running monitor or unavailable integration: preserve the stock CLI.
                } finally {
                    if ($null -ne $readyHandle) { $readyHandle.Dispose() }
                }
                if ($null -ne $launcher) {
                    try {
                        $launcher.WaitForExit()
                        $global:LASTEXITCODE = $launcher.ExitCode
                        if ($launcher.ExitCode -ne {{{Codex.UseOriginal}}}) { return }
                    } finally { $launcher.Dispose() }
                }
                & $nativeCodex @args
            }
        }
        """;
}
