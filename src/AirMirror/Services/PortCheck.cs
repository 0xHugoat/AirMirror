using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace AirMirror.Services;

/// <summary>
/// Vérifie que le moteur a réellement ouvert les sockets qu'il annonce.
/// Un uxplay qui « tourne » sans mDNS (UDP 5353) est indétectable par l'iPhone :
/// c'est un échec silencieux, visible nulle part ailleurs que dans ce contrôle.
/// Les sockets sont lues par propriétaire (PID) : savoir qu'« un » port 5353
/// écoute ne prouve rien, un autre logiciel peut très bien le tenir.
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

    /// <summary>Vrai si le moteur écoute le TCP demandé.</summary>
    public static bool TcpListening(int processId, int port)
    {
        var rows = TcpListeners();
        return rows.Length == 0
            ? FallbackTcp(port) // table inaccessible : contrôle global, sans propriétaire
            : rows.Any(row => row.Port == port && Owned(row.Pid, processId));
    }

    /// <summary>Vrai si le moteur détient un socket mDNS (UDP 5353).</summary>
    public static bool MdnsBound(int processId) =>
        UdpEndpoints().Any(row => row.Port == 5353 && Owned(row.Pid, processId));

    private static bool Owned(uint owner, int processId) =>
        processId == 0 ? owner != 0 : owner == (uint)processId;

    /// <summary>
    /// Résumé lisible pour le journal, et vrai si le récepteur est annonçable.
    /// Seul le port de contrôle (base + 1) écoute en permanence chez uxplay :
    /// les deux autres ne sont ouverts qu'à la connexion d'un client, les
    /// afficher comme manquants donnerait une fausse alerte.
    /// </summary>
    public static (bool Ok, string Text) Describe(int processId, int basePort)
    {
        var control = TcpListening(processId, basePort + 1);
        var mdns = MdnsBound(processId);
        var ok = control && mdns;

        return (ok, $"Contrôle réseau : TCP {basePort + 1} {(control ? "✓" : "✗")} " +
                    $"• mDNS (UDP 5353) {(mdns ? "✓" : "✗")}");
    }

    /// <summary>Logiciels qui détiennent déjà le port 5353 (ils gênent l'annonce).</summary>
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
        return list.Length == 0 ? "inconnu" : list;
    }

    /// <summary>Explication à afficher quand le contrôle échoue.</summary>
    public const string FailureHint =
        "Le moteur n'a pas ouvert tous ses ports : la réception est incomplète, l'iPhone ne " +
        "verra pas ce PC. Relancez la réception ; si le mDNS reste absent, un autre logiciel " +
        "occupe le port 5353 (navigateur ou éditeur avec mDNS, outil Apple) : fermez-le.";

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

    /// <summary>Le port est stocké en ordre réseau dans les 16 bits de poids faible.</summary>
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
