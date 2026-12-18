using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace CodexMonitor;

internal static unsafe class ProcessSecurity
{
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, CharsX, CharsY, Fill, Flags;
        public short Show, ReservedSize;
        public nint ReservedData, Input, Output, Error;
    }

    private struct ProcessInfo
    {
        public nint Process, Thread;
        public int Id, ThreadId;
    }

    private struct SidAttributes
    {
        public byte* Sid;
        public int Attributes;
    }

    [DllImport("advapi32", SetLastError = true)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle source, int flags,
        int count, SidAttributes* disable, int deletes, nint privileges, int restrict, nint sids,
        out SafeAccessTokenHandle result);
    [DllImport("advapi32", SetLastError = true)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int info, void* value, int length);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUser(SafeAccessTokenHandle token, string app, StringBuilder command,
        nint processAttributes, nint threadAttributes, bool inherit, int flags, nint environment,
        string? directory, ref StartupInfo startup, out ProcessInfo result);
    [DllImport("kernel32")]
    private static extern bool CloseHandle(nint handle);

    private static void Check(bool ok)
    {
        if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static byte[] Sid(string value)
    {
        var sid = new SecurityIdentifier(value);
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        return bytes;
    }

    // Keep the WPF dispatcher in the original process. On an elevated desktop
    // a restricted UI cannot enumerate Explorer's taskbar buttons.
    internal static Process StartSharedServer(ProcessStartInfo start)
    {
        start.CreateNoWindow = true;
        start.ArgumentList.Add("app-server");
        start.ArgumentList.Add("--listen");
        start.ArgumentList.Add("unix://");

        using var user = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
            return Process.Start(start) ?? throw new IOException("无法启动共享服务");

        // Codex needs a medium-integrity server for non-elevated terminals.
        // The arguments above are fixed literals without spaces or quotes.
        var command = new StringBuilder($"\"{start.FileName}\" {string.Join(' ', start.ArgumentList)}");
        var environment = new StringBuilder();
        foreach (var entry in start.Environment.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
            if (entry.Value != null)
                environment.Append(entry.Key).Append('=').Append(entry.Value).Append('\0');
        var block = environment.Append('\0').ToString();
        var token = user.AccessToken;

        fixed (byte* admins = Sid("S-1-5-32-544"), medium = Sid("S-1-16-8192"))
        {
            var deny = new SidAttributes { Sid = admins };
            Check(CreateRestrictedToken(token, 1 | 4, 1, &deny, 0, 0, 0, 0, out var limited));
            using (limited)
            {
                var level = new SidAttributes { Sid = medium, Attributes = 0x20 };
                Check(SetTokenInformation(limited, 25, &level, sizeof(SidAttributes) + 12));
                // An unsplit administrator token may grant access to new pipes only
                // through Administrators. Give the current user's SID access instead.
                var acl = new RawSecurityDescriptor($"D:(A;;GA;;;SY)(A;;GA;;;{user.User})").DiscretionaryAcl!;
                var bytes = new byte[acl.BinaryLength];
                acl.GetBinaryForm(bytes, 0);
                fixed (byte* data = bytes)
                {
                    var dacl = data;
                    Check(SetTokenInformation(limited, 6, &dacl, sizeof(nint)));
                }
                var startup = new StartupInfo { Size = sizeof(StartupInfo) };
                const int unicodeEnvironment = 0x400, noWindow = 0x08000000;
                fixed (char* env = block)
                {
                    Check(CreateProcessAsUser(limited, start.FileName, command, 0, 0, false,
                        unicodeEnvironment | noWindow, (nint)env, start.WorkingDirectory, ref startup, out var pi));
                    try { return Process.GetProcessById(pi.Id); }
                    finally
                    {
                        CloseHandle(pi.Thread);
                        CloseHandle(pi.Process);
                    }
                }
            }
        }
    }

    // A private job ties the new server tree to this instance even on abnormal exit.
    [DllImport("kernel32", SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref JobLimits info, int size);

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION on win-x64.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct JobLimits
    {
        [FieldOffset(16)] public uint LimitFlags;
    }

    internal static SafeFileHandle BindLifetime(Process process)
    {
        var job = CreateJobObjectW(0, 0);
        try
        {
            Check(!job.IsInvalid);
            var limits = new JobLimits { LimitFlags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            Check(SetInformationJobObject(job, 9, ref limits, sizeof(JobLimits)));
            Check(AssignProcessToJobObject(job, process.Handle));
            return job;
        }
        catch { job.Dispose(); throw; }
    }
}
