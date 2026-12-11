using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace AirMirror.Services;

/// <summary>Result of a network measurement (round-trip latency, jitter, loss, link rate).</summary>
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
/// Measures the link between the PC and the iPhone: ICMP to the iPhone when an
/// AirPlay session is open (address read from the engine's TCP table), otherwise
/// to the default gateway. The link rate is read from Windows
/// (<see cref="NetworkInterface.Speed"/>), with no elevation and no location
/// permission.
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
        var sample = await MeasureAddressAsync(address, isClient, linkMbps, wireless, ct).ConfigureAwait(false);

        // Many iPhones simply do not answer ICMP. Measured on the phone, that looks like a
        // dead link (100 % loss) and the automatic mode would downgrade to Eco for nothing:
        // fall back to the router, which is representative of the same Wi-Fi link.
        if (isClient && sample.LossPercent >= 99.5 && Gateway() is { } gateway)
        {
            var fallback = await MeasureAddressAsync(gateway, false, linkMbps, wireless, ct)
                .ConfigureAwait(false);
            return fallback;
        }

        return sample;
    }

    private static async Task<NetworkSample> MeasureAddressAsync(IPAddress address, bool isClient,
        double linkMbps, bool wireless, CancellationToken ct)
    {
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
    /// Measurement target: the connected iPhone (TCP connection to the engine's
    /// ports), otherwise the default gateway (representative of the local Wi-Fi).
    /// </summary>
    private static (IPAddress Address, bool IsClient)? ResolveTarget(int controlPort)
    {
        try
        {
            // IPv4 and IPv6: an iPhone on the same Wi-Fi often connects with an IPv6
            // link-local address (fe80::…%n), which an IPv4-only filter silently ignored —
            // the measurement then fell back to the router instead of the device.
            var peer = IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpConnections()
                .Where(c => c.LocalEndPoint.Port >= controlPort && c.LocalEndPoint.Port <= controlPort + 2)
                .Select(c => c.RemoteEndPoint.Address)
                .FirstOrDefault(a => !IPAddress.IsLoopback(a) &&
                                     !a.Equals(IPAddress.Any) &&
                                     !a.Equals(IPAddress.IPv6Any));

            if (peer is not null)
            {
                return (peer, true);
            }
        }
        catch
        {
            // TCP table unavailable: measure the gateway instead.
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
            // No usable gateway.
        }

        return null;
    }

    /// <summary>Negotiated rate of the active link (Wi-Fi first: that is the iPhone's path).</summary>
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
            // Unknown rate: the recommendation will fall back to latency alone.
        }

        return (best, false);
    }
}
