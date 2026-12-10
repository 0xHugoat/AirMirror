using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace AirMirror.Services;

/// <summary>Résultat d'une mesure réseau (latence aller-retour, gigue, perte, débit du lien).</summary>
public sealed record NetworkSample(
    string Peer,
    bool IsClient,
    double MinMs,
    double AvgMs,
    double MaxMs,
    double JitterMs,
    double LossPercent,
    double LinkMbps,
    bool Wireless);

/// <summary>
/// Mesure la liaison entre le PC et l'iPhone : ICMP vers l'iPhone quand une
/// session AirPlay est ouverte (adresse lue dans la table TCP du moteur), sinon
/// vers la passerelle par défaut. Le débit du lien est lu dans Windows
/// (<see cref="NetworkInterface.Speed"/>), sans élévation ni permission de
/// localisation.
/// </summary>
public static class QualityProbe
{
    private const int PingCount = 8;
    private const int PingTimeoutMs = 800;

    public static async Task<NetworkSample?> MeasureAsync(int controlPort, CancellationToken ct = default)
    {
        var target = ResolveTarget(controlPort);
        if (target is null)
        {
            return null;
        }

        var (address, isClient) = target.Value;
        var (linkMbps, wireless) = LinkInfo();

        var rtts = new List<double>();
        var lost = 0;
        using var ping = new Ping();

        for (var i = 0; i < PingCount; i++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var reply = await ping.SendPingAsync(address, PingTimeoutMs).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                {
                    rtts.Add(reply.RoundtripTime);
                }
                else
                {
                    lost++;
                }
            }
            catch
            {
                lost++;
            }

            if (i < PingCount - 1)
            {
                await Task.Delay(120, ct).ConfigureAwait(false);
            }
        }

        var jitter = 0.0;
        for (var i = 1; i < rtts.Count; i++)
        {
            jitter += Math.Abs(rtts[i] - rtts[i - 1]);
        }

        if (rtts.Count > 1)
        {
            jitter /= rtts.Count - 1;
        }

        return new NetworkSample(
            address.ToString(),
            isClient,
            rtts.Count > 0 ? rtts.Min() : 0,
            rtts.Count > 0 ? rtts.Average() : 0,
            rtts.Count > 0 ? rtts.Max() : 0,
            jitter,
            lost * 100.0 / PingCount,
            linkMbps,
            wireless);
    }

    /// <summary>
    /// Cible de la mesure : l'iPhone connecté (connexion TCP vers les ports du
    /// moteur), sinon la passerelle par défaut (représentative du Wi-Fi local).
    /// </summary>
    private static (IPAddress Address, bool IsClient)? ResolveTarget(int controlPort)
    {
        try
        {
            var peer = IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpConnections()
                .Where(c => c.LocalEndPoint.AddressFamily == AddressFamily.InterNetwork)
                .Where(c => c.LocalEndPoint.Port >= controlPort && c.LocalEndPoint.Port <= controlPort + 2)
                .Select(c => c.RemoteEndPoint.Address)
                .FirstOrDefault(a => !IPAddress.IsLoopback(a) && !a.Equals(IPAddress.Any));

            if (peer is not null)
            {
                return (peer, true);
            }
        }
        catch
        {
            // Table TCP indisponible : on mesure la passerelle.
        }

        var gateway = Gateway();
        return gateway is null ? null : (gateway, false);
    }

    private static IPAddress? Gateway()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var gateway in nic.GetIPProperties().GatewayAddresses)
                {
                    if (gateway.Address is { } address && address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        return address;
                    }
                }
            }
        }
        catch
        {
            // Pas de passerelle exploitable.
        }

        return null;
    }

    /// <summary>Débit négocié du lien actif (Wi-Fi prioritaire : c'est le chemin de l'iPhone).</summary>
    private static (double Mbps, bool Wireless) LinkInfo()
    {
        var best = 0.0;

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var mbps = nic.Speed / 1_000_000.0;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                {
                    return (mbps, true);
                }

                if (mbps > best)
                {
                    best = mbps;
                }
            }
        }
        catch
        {
            // Débit inconnu : la recommandation se rabattra sur la latence seule.
        }

        return (best, false);
    }
}
