using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
namespace SwitchGuard.Services;

public static class TopologyBuilder {
    public static Topology Build(List<Device> devices, IReadOnlyList<LocalEndpoint>? localEndpoints = null, IReadOnlyDictionary<string, HostName>? names = null) {
        names ??= new Dictionary<string, HostName>();
        var local = (localEndpoints ?? LocalIdentities.Read()).GroupBy(n => n.MacAddress, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var nodes = devices.Select(d => new TopologyNode(d.Address, d.Name, d.Profile == "router" ? "router" : "switch", d.Address, d.Status, d.Address) { Mac = d.ChassisId, Ip = d.Address, Vendor = d.ChassisId == "" ? "" : Oui.Vendor(d.ChassisId) }).ToDictionary(n => n.Id);
        // IP addresses come only from ARP tables of polled devices (normally the router).
        var arp = devices.SelectMany(d => d.Arp).GroupBy(a => a.Mac, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Select(a => a.Ip).Distinct().First(), StringComparer.OrdinalIgnoreCase);
        var edges = new Dictionary<string, TopologyEdge>();
        var macToId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in devices) {
            if (d.ChassisId != "") macToId.TryAdd(d.ChassisId, d.Address);
            foreach (var p in d.Ports.Where(p => p.MacAddress != "")) macToId.TryAdd(p.MacAddress, d.Address);
        }
        Device? Peer(Device source, Neighbor n) => IsPhone(n) ? null : devices.FirstOrDefault(other =>
            (n.ChassisId != "" && macToId.GetValueOrDefault(n.ChassisId) == other.Address || n.RemoteName != "" && other.Name.Equals(n.RemoteName, StringComparison.OrdinalIgnoreCase)));
        foreach (var d in devices) {
            // RouterOS advertises a physical interface and several VLAN interfaces
            // over the same cable. Group them by local port and remote device identity.
            var groups = d.Neighbors.GroupBy(n => (n.LocalIfIndex, Identity: IsPhone(n) ? PhoneIdentity(n) : n.ChassisId != "" ? n.ChassisId : n.RemoteName != "" ? n.RemoteName : n.RemotePortMac != "" ? n.RemotePortMac : n.RemotePort));
            foreach (var group in groups) {
                var first = group.First(); var peer = Peer(d, first);
                var physical = peer is null ? [] : group.Where(n => ResolvePort(peer, n.RemotePort, n.RemotePortMac) is not null).ToList();
                // Keep every distinct physical port pair. VLAN advertisements
                // over those same ports must not invent additional cables.
                var candidates = physical.Count > 0 ? physical : [first with { RemotePort = string.Join(", ", group.Select(n => n.RemotePort).Distinct()) }];
                var advertisements = candidates.GroupBy(n => peer is null ? n.RemotePort : ResolvePort(peer, n.RemotePort, n.RemotePortMac)?.Name ?? n.RemotePort);
                foreach (var advertisement in advertisements) {
                var n = advertisement.First();
                var remotePort = peer is null ? n.RemotePort : ResolvePort(peer, n.RemotePort, n.RemotePortMac)?.Name ?? n.RemotePort;
                var localPort = d.Ports.FirstOrDefault(p => p.IfIndex == n.LocalIfIndex)?.Name ?? n.LocalPort;
                if (peer == d && (ResolvePort(d, remotePort) is null || localPort == remotePort)) continue;
                var id = peer?.Address ?? "lldp:" + (IsPhone(n) ? PhoneIdentity(n) : n.ChassisId != "" ? n.ChassisId : n.RemotePortMac != "" ? n.RemotePortMac : n.RemoteName + ":" + n.RemotePort);
                if (!nodes.ContainsKey(id)) {
                    var nodeMac = IsPhone(n) && n.RemotePortMac != "" ? n.RemotePortMac : n.ChassisId != "" ? n.ChassisId : n.RemotePortMac;
                    var macs = new[] { n.RemotePortMac, n.ChassisId, nodeMac }.Where(m => m != "").Distinct().ToList();
                    // Windows and most NIC drivers advertise LLDP without a system name: identify the
                    // computer by its own interfaces, the name it reports for itself, or its description.
                    var self = macs.Select(m => local.GetValueOrDefault(m)).FirstOrDefault(x => x is not null);
                    var named = macs.Select(m => names.GetValueOrDefault(m)).FirstOrDefault(x => x is not null);
                    var nodeIp = self?.Address ?? named?.Ip ?? macs.Select(m => arp.GetValueOrDefault(m)).FirstOrDefault(ip => ip is not null) ?? "";
                    var vendor = Oui.Vendor(nodeMac);
                    var computer = self is not null || n.RemoteKind == "station" || LooksLikeComputer(n.Description);
                    var kind = IsPhone(n) ? "phone" : self is not null ? "computer" : computer || named is not null ? "pc" : "neighbor";
                    var hostName = self?.Name ?? (n.RemoteName != "" ? n.RemoteName : named?.Name ?? "");
                    var label = self is not null ? self.Name + " — этот компьютер" : n.RemoteName != "" ? n.RemoteName : named?.Name
                        ?? (n.Description != "" ? Shorten(n.Description) : n.RemotePortDescription != "" ? Shorten(n.RemotePortDescription) : vendor != "" && vendor != Oui.RandomMac ? vendor : computer ? "Компьютер" : "LLDP-устройство");
                    nodes[id] = new(id, label, kind, nodeIp != "" ? nodeIp + " · " + nodeMac : nodeMac, d.Status == "online" ? "online" : "unknown") {
                        Mac = nodeMac, Ip = nodeIp, Vendor = vendor, HostName = hostName,
                        NameSource = self is not null ? "этот компьютер" : n.RemoteName != "" ? "LLDP" : named?.Source ?? (n.Description != "" || n.RemotePortDescription != "" ? "LLDP (описание)" : "") };
                }
                // A phone's own chassis MAC also appears in the FDB of its port; it is the phone, not a new endpoint.
                if (n.ChassisId != "") macToId.TryAdd(n.ChassisId, id);
                if (n.RemotePortMac != "") macToId.TryAdd(n.RemotePortMac, id);
                var a = $"{d.Address}:{localPort}"; var b = $"{id}:{remotePort}";
                var key = string.CompareOrdinal(a, b) < 0 ? $"{a}|{b}" : $"{b}|{a}";
                var localPhysical = d.Ports.FirstOrDefault(p => p.IfIndex == n.LocalIfIndex);
                var remotePhysical = peer is null ? null : ResolvePort(peer, remotePort, n.RemotePortMac);
                var confirmed = d.Status == "online" && (peer is null || peer.Status == "online") &&
                    localPhysical?.Admin != "down" && localPhysical?.Oper != "down" && remotePhysical?.Admin != "down" && remotePhysical?.Oper != "down";
                if (!edges.TryGetValue(key, out var existing) || !existing.Confirmed && confirmed)
                    edges[key] = new(key, d.Address, id, localPort, remotePort, confirmed ? "LLDP" : "LLDP · устаревшие данные", confirmed);
                }
            }
        }
        var sightings = devices.SelectMany(d => d.Ports.SelectMany(p => p.Macs.Select(m => new { Device = d, Port = p, Mac = m }))).GroupBy(x => x.Mac.Address);
        foreach (var group in sightings) {
            if (macToId.ContainsKey(group.Key)) continue;
            var all = group.ToList();
            // FDB observations identify a path, not necessarily a direct cable.
            var leaves = all.Where(x => !x.Device.Neighbors.Any(n => n.LocalIfIndex == x.Port.IfIndex && Peer(x.Device, n) is not null)).ToList();
            var locations = (leaves.Count > 0 ? leaves : all).GroupBy(x => (x.Device.Address, x.Port.IfIndex)).ToList();
            var id = "mac:" + group.Key;
            var known = local.GetValueOrDefault(group.Key);
            var vendor = Oui.Vendor(group.Key);
            var ip = known?.Address ?? arp.GetValueOrDefault(group.Key) ?? "";
            var named = names.GetValueOrDefault(group.Key);
            if (ip == "" && named is not null) ip = named.Ip;
            var label = known is not null ? known.Name + " — этот компьютер" : named is not null ? named.Name : vendor != "" && vendor != Oui.RandomMac ? vendor : "Неизвестное устройство";
            nodes[id] = new(id, label, known is not null ? "computer" : named is not null ? "pc" : "endpoint", ip != "" ? ip + " · " + group.Key : group.Key, locations.Any(g => g.First().Device.Status == "online") ? "online" : "unknown") {
                Mac = group.Key, Ip = ip, Vendor = vendor, HostName = known?.Name ?? named?.Name ?? "", NameSource = known is not null ? "этот компьютер" : named?.Source ?? "" };
            foreach (var g in locations) {
                var x = g.First(); var key = $"{x.Device.Address}:{x.Port.IfIndex}|{id}";
                edges[key] = new(key, x.Device.Address, id, x.Port.Name, string.Join(", ", g.Select(s => s.Mac.Vlan).Where(v => v is not null).Distinct().Select(v => $"VLAN {v}")), locations.Count > 1 ? "MAC · несколько возможных путей" : "MAC · виден за портом", false);
            }
        }
        var graph = new Topology(nodes.Values.ToList(), edges.Values.ToList());
        return graph with { Analysis = TopologyAnalyzer.Analyze(graph, devices) };
    }
    private static bool LooksLikeComputer(string description) =>
        new[] { "Windows", "Microsoft", "Linux", "Ubuntu", "Debian", "Darwin", "macOS", "Mac OS" }.Any(k => description.Contains(k, StringComparison.OrdinalIgnoreCase)) &&
        !new[] { "RouterOS", "Switch", "DGS-", "Cisco IOS" }.Any(k => description.Contains(k, StringComparison.OrdinalIgnoreCase));
    private static string Shorten(string text) { text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); return text.Length > 40 ? text[..39] + "…" : text; }
    private static bool IsPhone(Neighbor n) => n.RemoteKind == "phone" || n.Description.Contains("Grandstream", StringComparison.OrdinalIgnoreCase);
    private static string PhoneIdentity(Neighbor n) => n.RemotePortMac != "" ? n.RemotePortMac : n.RemoteName != "" ? "phone:" + n.RemoteName : "phone:" + n.ChassisId + ":" + n.RemotePort;
    internal static Port? ResolvePort(Device device, string name, string mac = "") {
        var exact = device.Ports.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || mac != "" && p.MacAddress.Equals(mac, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        // Only a bare port number is safe to alias. eth1/0/1 and eth2/0/1
        // are different ports even though their final numbers match.
        if (!int.TryParse(name, out var number) && !name.StartsWith("Port ", StringComparison.OrdinalIgnoreCase)) return null;
        var candidates = device.Ports.Where(p => (p.Number ?? SnmpAdapter.PortNumber(p.Name)) == (SnmpAdapter.PortNumber(name) ?? number)).ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }
}
