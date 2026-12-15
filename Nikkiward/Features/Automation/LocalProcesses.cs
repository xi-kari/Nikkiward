using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Nikkiward.Features.Automation;

/// <summary>
/// What Windows itself says about this computer's processes: who listens on which TCP port, and which
/// program a process runs. Nothing here contacts the port or touches the process.
/// </summary>
internal static class LocalProcesses
{
    private const int AddressFamilyIPv4 = 2;
    private const int ListenersWithOwner = 3;
    private const uint InsufficientBuffer = 122;
    private const uint Loopback = 0x0100007F;
    private const uint QueryLimitedInformation = 0x1000;

    /// <summary>IPv4 ports that accept connections from this computer, each with the process that owns it.</summary>
    internal static (int Port, int ProcessId)[] Listeners()
    {
        var size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, AddressFamilyIPv4, ListenersWithOwner, 0);
        for (var attempt = 0; attempt < 4 && size > 0; attempt++)
        {
            var table = Marshal.AllocHGlobal(size);
            try
            {
                var status = GetExtendedTcpTable(table, ref size, false, AddressFamilyIPv4, ListenersWithOwner, 0);
                if (status == InsufficientBuffer) continue;
                if (status != 0) return [];
                var rows = new List<(int, int)>();
                for (int i = 0, count = Marshal.ReadInt32(table); i < count; i++)
                {
                    // MIB_TCPROW_OWNER_PID: state, local address, local port, remote address, remote port, owner.
                    var row = table + 4 + i * 24;
                    var address = (uint)Marshal.ReadInt32(row, 4);
                    if (address != Loopback && address != 0) continue;
                    var port = Marshal.ReadInt32(row, 8);
                    rows.Add((((port & 0xFF) << 8) | ((port >> 8) & 0xFF), Marshal.ReadInt32(row, 20)));
                }
                return [.. rows];
            }
            finally
            {
                Marshal.FreeHGlobal(table);
            }
        }
        return [];
    }

    /// <summary>The program file a process runs, or null when Windows will not say: it has exited, or runs with rights above ours.</summary>
    internal static string? ImagePath(int processId)
    {
        var handle = OpenProcess(QueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var path = new StringBuilder(1024);
            var length = path.Capacity;
            return QueryFullProcessImageName(handle, 0, path, ref length) && length > 0 ? path.ToString(0, length) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    internal static string? Name(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Whether a process with this name exists. An elevated process still shows its name.</summary>
    internal static bool Exists(string name)
    {
        var processes = Process.GetProcessesByName(name);
        foreach (var process in processes) process.Dispose();
        return processes.Length > 0;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int tableClass, uint reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
