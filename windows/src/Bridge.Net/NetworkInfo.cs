using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Bridge.Net;

public static class NetworkInfo
{
    /// <summary>IPv4 addresses on interfaces that are up, excluding loopback, link-local and virtual adapters where obvious.</summary>
    public static IReadOnlyList<string> LanAddresses() =>
        LanInterfaces().Select(x => x.Address.ToString()).Distinct().ToList();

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
                || description.Contains("WSL", StringComparison.OrdinalIgnoreCase))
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
