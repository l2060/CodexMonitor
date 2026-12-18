using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Principal;
using Microsoft.AspNetCore.Http;

namespace CodexMonitor;

// Direct launches have no monitor-supplied headers. Authenticate the Windows
// loopback peer by its actual executable and user, never by process name alone.
internal sealed class LocalClient(string executable)
{
    internal static readonly string Prefix = "/monitor/openai/" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private readonly SecurityIdentifier _user = CurrentUser();

    private static SecurityIdentifier CurrentUser()
    {
        using var current = WindowsIdentity.GetCurrent();
        return current.User!;
    }

    [DllImport("kernel32")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder path, ref int size);
    [DllImport("advapi32")]
    private static extern bool OpenProcessToken(SafeProcessHandle process, int access, out SafeAccessTokenHandle token);
    [DllImport("advapi32")]
    private static extern unsafe bool GetTokenInformation(SafeAccessTokenHandle token, int info, void* value, int length, out int used);

    internal bool Authorized(ConnectionInfo connection)
    {
        if (!IPAddress.Loopback.Equals(connection.RemoteIpAddress)) return false;
        try
        {
            var rows = Connections();
            int peer = Find(rows, connection.RemotePort, connection.LocalPort);
            if (peer <= 0) return false;
            if (IsCodex(peer)) return true;

            // Some Windows clients tunnel HTTPS to 127.0.0.1 via their local
            // proxy. Require the per-run URL and a live Codex connection to
            // the configured proxy process. A proxy PID alone is insufficient.
            var proxy = HttpClient.DefaultProxy.GetProxy(Gateway.Target);
            if (proxy is not { IsLoopback: true }) return false;
            foreach (ref readonly var row in rows)
            {
                if (!row.Loopback || row.Pid != peer || row.Local != proxy.Port) continue;
                int source = Find(rows, row.Remote, row.Local);
                if (source > 0 && IsCodex(source)) return true;
            }
            return false;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private unsafe bool IsCodex(int pid)
    {
        using var process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process.IsInvalid) return false;
        var file = new StringBuilder(1024);
        int size = file.Capacity;
        if (!QueryFullProcessImageName(process, 0, file, ref size) ||
            !string.Equals(file.ToString(), executable, StringComparison.OrdinalIgnoreCase)) return false;
        if (!OpenProcessToken(process, 8, out var token)) return false; // TOKEN_QUERY
        using (token)
        {
            byte* data = stackalloc byte[128];
            return GetTokenInformation(token, 1, data, 128, out _) &&
                _user.Equals(new SecurityIdentifier(*(nint*)data));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRow
    {
        public uint State, LocalAddress, LocalPort, RemoteAddress, RemotePort;
        public int Pid;
        public readonly int Local => BinaryPrimitives.ReverseEndianness((ushort)LocalPort);
        public readonly int Remote => BinaryPrimitives.ReverseEndianness((ushort)RemotePort);
        public readonly bool Loopback => State == 5 && LocalAddress == 0x0100007F && RemoteAddress == 0x0100007F;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable([Out] byte[] table, ref int size, bool sort,
        int addressFamily, int tableClass, int reserved);

    private static int Find(ReadOnlySpan<TcpRow> rows, int local, int remote)
    {
        foreach (ref readonly var row in rows)
            if (row.Loopback && row.Local == local && row.Remote == remote) return row.Pid;
        return 0;
    }

    private static ReadOnlySpan<TcpRow> Connections()
    {
        const int ipv4 = 2, ownerPidConnections = 4, insufficientBuffer = 122;
        int size = 16384;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var table = new byte[size];
            uint result = GetExtendedTcpTable(table, ref size, false, ipv4, ownerPidConnections, 0);
            if (result == insufficientBuffer) continue;
            if (result != 0) break;
            int count = BitConverter.ToInt32(table);
            var rows = MemoryMarshal.Cast<byte, TcpRow>(table.AsSpan(sizeof(int)));
            return rows[..count];
        }
        return [];
    }
}
