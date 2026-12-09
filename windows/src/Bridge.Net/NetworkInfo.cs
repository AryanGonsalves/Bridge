using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Bridge.Net;

public static class NetworkInfo
{
    /// <summary>IPv4 addresses on interfaces that are up, excluding loopback, link-local and virtual adapters where obvious.</summary>
    public static IReadOnlyList<string> LanAddresses() =>
        LanInterfaces()
            .Select(x => x.Address)
            .Distinct()
            .OrderBy(Rank)
            .Select(a => a.ToString())
            .ToList();

    /// <summary>
    /// Lower is better. Phones on the same Wi-Fi reach RFC 1918 addresses; 100.64.0.0/10 is carrier-grade NAT or a
    /// VPN such as Tailscale, which the phone usually cannot reach unless it is on the same VPN.
    /// </summary>
    internal static int Rank(IPAddress address)
    {
        var b = address.GetAddressBytes();
        if (b[0] == 192 && b[1] == 168) return 0;
        if (b[0] == 10) return 1;
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return 2;
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return 4;
        return 3;
    }

    internal static IEnumerable<(NetworkInterface Interface, IPAddress Address)> LanInterfaces()
    {
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            yield break;
        }

        foreach (var nic in interfaces)
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var description = nic.Description + " " + nic.Name;
            if (description.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                || description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                || description.Contains("VMware", StringComparison.OrdinalIgnoreCase)
                || description.Contains("WSL", StringComparison.OrdinalIgnoreCase)
                || description.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase)
                || description.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                var ip = unicast.Address;
                if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip)) continue;
                var bytes = ip.GetAddressBytes();
                if (bytes[0] == 169 && bytes[1] == 254) continue; // link-local
                yield return (nic, ip);
            }
        }
    }
}
