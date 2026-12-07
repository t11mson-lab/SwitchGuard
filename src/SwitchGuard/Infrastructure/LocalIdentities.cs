using System.Net.NetworkInformation;
using System.Net.Sockets;
using SwitchGuard.Domain;
namespace SwitchGuard.Infrastructure;

public static class LocalIdentities {
    // Only local OS inventory is read; no packets or name-service queries are sent.
    public static IReadOnlyList<LocalEndpoint> Read() {
        try {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => {
                    var mac = n.GetPhysicalAddress().GetAddressBytes();
                    if (mac.Length != 6) return Enumerable.Empty<LocalEndpoint>();
                    var address = string.Join(":", mac.Select(b => b.ToString("X2")));
                    return n.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(a => new LocalEndpoint(address, Environment.MachineName, a.Address.ToString(), n.Name));
                }).ToList();
        } catch (NetworkInformationException) { return []; }
    }
}
