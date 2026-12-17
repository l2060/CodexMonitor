using System.Diagnostics;
using System.IO;
using System.Text;
using CodexMonitor;

internal static partial class Tests
{
    static void ShellRegistration()
    {
        using var temp = new Scratch();
        string path = Path.Combine(temp.Folder, "user's profile.ps1");
        var manager = new PowerShellIntegration(path, Path.Combine(temp.Folder, "missing.exe"));
        foreach (var encoding in new Encoding[] { new UTF8Encoding(false), new UTF8Encoding(true), Encoding.Unicode })
        {
            File.WriteAllText(path, "# 之前的内容\n$sentinel = 123", encoding);
            var original = File.ReadAllBytes(path);
            manager.Set(true);
            var first = File.ReadAllBytes(path);
            manager.Set(true);
            Check(manager.Registered && first.SequenceEqual(File.ReadAllBytes(path)), "idempotent register " + encoding.WebName);
            manager.Set(false);
            manager.Set(false);
            Check(!manager.Registered && original.SequenceEqual(File.ReadAllBytes(path)), "restore exact profile bytes");
        }
        File.Delete(path);
        manager.Set(true);
        File.AppendAllText(path, "\n# user addition");
        var mock = Path.Combine(temp.Folder, "codex.ps1");
        File.WriteAllText(mock, """
            if (($args -join ' ') -ne 'login status') { exit 1 }
            [Console]::Error.WriteLine('Logged in using ChatGPT')
            exit 0
            """);
        var login = new ProcessStartInfo("pwsh.exe") { UseShellExecute = false };
        login.ArgumentList.Add("-NoProfile");
        login.ArgumentList.Add("-File");
        login.ArgumentList.Add(mock);
        login.Environment.Clear();
        login.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        Check(Codex.UsesChatGpt(login), "detect ChatGPT from CLI login status");
        File.WriteAllText(mock, "Write-Output ('native:' + ($args -join '|')); exit 17");
        var pi = new ProcessStartInfo("pwsh.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        pi.StandardOutputEncoding = pi.StandardErrorEncoding = Encoding.UTF8;
        pi.Environment["PROFILE_UNDER_TEST"] = path;
        pi.Environment["PATH"] = temp.Folder;
        pi.ArgumentList.Add("-NoProfile");
        pi.ArgumentList.Add("-Command");
        pi.ArgumentList.Add("""
            $ErrorActionPreference = 'Stop'
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            . $env:PROFILE_UNDER_TEST
            if ((Get-Command codex).CommandType -ne 'Function') {throw 'no function'}
            codex resume --last -C 'D:\my project' '中文'
            exit $LASTEXITCODE
            """);
        using var process = Process.Start(pi)!;
        if (!process.WaitForExit(20000)) { process.Kill(); throw new TimeoutException(); }
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        Check(process.ExitCode == 17 && stdout.Trim() == @"native:resume|--last|-C|D:\my project|中文", "pwsh direct fallback " + stdout + stderr);
        manager.Set(false);
        Check(File.ReadAllText(path) == "\n# user addition", "preserve later user additions");
        manager.Set(true);
        File.WriteAllText(path, File.ReadAllText(path).Replace("--codex-if-ready","changed"));
        try { manager.Set(false); throw new Exception("edited block lost"); }
        catch (InvalidDataException) { Check(File.ReadAllText(path).Contains("changed"),"refuse to erase edited block"); }
    }

    sealed class Scratch : IDisposable
    {
        public string Folder { get; } = Directory.CreateTempSubdirectory("cm-profile-").FullName;
        public void Dispose()
        {
            File.Delete(Path.Combine(Folder,"codex.ps1"));
            File.Delete(Path.Combine(Folder,"user's profile.ps1"));
            Directory.Delete(Folder);
        }
    }
}
