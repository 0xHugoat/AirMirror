using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace AirMirror.Services;

/// <summary>
/// Checks that the engine really opened the sockets it announces.
/// An uxplay that "runs" without mDNS (UDP 5353) is invisible to the iPhone:
/// a silent failure, visible nowhere but in this check.
/// Sockets are read by owner (PID): knowing that *some* port 5353 is listening
/// proves nothing, another program may well be holding it.
/// </summary>
public static class PortCheck
{
    private const int AfInet = 2;
    private const int UdpTableOwnerPid = 1;
    private const int TcpTableOwnerPidListener = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct UdpRow
    {
        public uint LocalAddress;
        public uint LocalPort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRow
    {
        public uint State;
        public uint LocalAddress;
        public uint LocalPort;
        public uint RemoteAddress;
        public uint RemotePort;
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(IntPtr buffer, ref int size, bool sort,
        int addressFamily, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr buffer, ref int size, bool sort,
        int addressFamily, int tableClass, uint reserved);

    /// <summary>True if the engine is listening on the requested TCP port.</summary>
    public static bool TcpListening(int processId, int port)
    {
        var rows = TcpListeners();
        return rows.Length == 0
            ? FallbackTcp(port) // table unavailable: global check, no owner
            : rows.Any(row => row.Port == port && Owned(row.Pid, processId));
    }

    /// <summary>True if the engine holds an mDNS socket (UDP 5353).</summary>
    public static bool MdnsBound(int processId) =>
        UdpEndpoints().Any(row => row.Port == 5353 && Owned(row.Pid, processId));

    private static bool Owned(uint owner, int processId) =>
        processId == 0 ? owner != 0 : owner == (uint)processId;

    /// <summary>
    /// Log-friendly summary, and true if the receiver can be announced.
    /// uxplay only keeps the control port (base + 1) listening all the time:
    /// the other two open only when a client connects, so reporting them as
    /// missing would raise a false alarm.
    /// </summary>
    public static (bool Ok, string Text) Describe(int processId, int basePort)
    {
        var control = TcpListening(processId, basePort + 1);
        var mdns = MdnsBound(processId);
        var ok = control && mdns;

        return (ok, $"Network check: TCP {basePort + 1} {(control ? "✓" : "✗")} " +
                    $"• mDNS (UDP 5353) {(mdns ? "✓" : "✗")}");
    }

    /// <summary>Programs already holding port 5353 (they get in the way of the announcement).</summary>
    public static string MdnsOwners(int processId)
    {
        var names = UdpEndpoints()
            .Where(row => row.Port == 5353 && !Owned(row.Pid, processId))
            .Select(row => row.Pid)
            .Distinct()
            .Select(pid =>
            {
                try
                {
                    return $"{Process.GetProcessById((int)pid).ProcessName} ({pid})";
                }
                catch
                {
                    return $"PID {pid}";
                }
            });

        var list = string.Join(", ", names);
        return list.Length == 0 ? "unknown" : list;
    }

    /// <summary>Explanation shown when the check fails.</summary>
    public const string FailureHint =
        "The engine did not open all its ports: reception is incomplete, the iPhone will not " +
        "see this PC. Restart reception; if mDNS stays missing, another program is holding " +
        "port 5353 (browser or editor with mDNS, Apple tools): close it.";

    private static (int Port, uint Pid)[] UdpEndpoints() => Read((buffer, count, rowSize) =>
    {
        var rows = new List<(int, uint)>(count);
        for (var i = 0; i < count; i++)
        {
            var row = Marshal.PtrToStructure<UdpRow>(IntPtr.Add(buffer, 4 + i * rowSize));
            rows.Add((PortOf(row.LocalPort), row.OwningPid));
        }

        return rows.ToArray();
    }, isTcp: false);

    private static (int Port, uint Pid)[] TcpListeners() => Read((buffer, count, rowSize) =>
    {
        var rows = new List<(int, uint)>(count);
        for (var i = 0; i < count; i++)
        {
            var row = Marshal.PtrToStructure<TcpRow>(IntPtr.Add(buffer, 4 + i * rowSize));
            rows.Add((PortOf(row.LocalPort), row.OwningPid));
        }

        return rows.ToArray();
    }, isTcp: true);

    private delegate (int Port, uint Pid)[] Reader(IntPtr buffer, int count, int rowSize);

    private static (int Port, uint Pid)[] Read(Reader read, bool isTcp)
    {
        var rowSize = isTcp ? Marshal.SizeOf<TcpRow>() : Marshal.SizeOf<UdpRow>();
        var classId = isTcp ? TcpTableOwnerPidListener : UdpTableOwnerPid;
        var size = 0;

        uint Query(IntPtr table, ref int tableSize) => isTcp
            ? GetExtendedTcpTable(table, ref tableSize, false, AfInet, classId, 0)
            : GetExtendedUdpTable(table, ref tableSize, false, AfInet, classId, 0);

        Query(IntPtr.Zero, ref size);
        if (size <= 0)
        {
            return Array.Empty<(int, uint)>();
        }

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            var result = Query(buffer, ref size);

            if (result != 0)
            {
                return Array.Empty<(int, uint)>();
            }

            var count = Marshal.ReadInt32(buffer);
            return count <= 0 ? Array.Empty<(int, uint)>() : read(buffer, count, rowSize);
        }
        catch
        {
            return Array.Empty<(int, uint)>();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>The port is stored in network order in the low 16 bits.</summary>
    private static int PortOf(uint raw)
    {
        var network = (ushort)(raw & 0xFFFF);
        return (network >> 8) | ((network & 0xFF) << 8);
    }

    private static bool FallbackTcp(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Any(endpoint => endpoint.Port == port);
        }
        catch
        {
            return false;
        }
    }
}
