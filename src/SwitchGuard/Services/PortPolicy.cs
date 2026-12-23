using SwitchGuard.Domain;
namespace SwitchGuard.Services;

public static class PortPolicy {
    public static string Protection(Device device, Port port, PortMemory memory, IReadOnlyList<Device>? knownDevices = null) {
        if (memory.Excluded) return "Исключён вручную";
        if (port.IfType != 6) return "Служебный или агрегированный интерфейс";
        if (device.Neighbors.Any(n => n.LocalIfIndex == port.IfIndex)) return "Порт с LLDP-соседом";
        if (InfrastructureLink(device, port, knownDevices)) return "Соединение с сетевым оборудованием";
        if (port.Pvid == 99 || port.TaggedVlans.Contains(99) || port.UntaggedVlans.Contains(99)) return "VLAN управления 99";
        var alias = port.Alias.ToLowerInvariant();
        if (new[] { "uplink", "trunk", "mgmt", "management", "lag", "reserved" }.Any(alias.Contains)) return "Магистральный или зарезервированный порт";
        return ClientPort(device, port) ? "" : "Защищён профилем устройства";
    }
    private static bool ClientPort(Device device, Port port) => device.Profile switch {
        "dlink1250" when device.Model.Contains("DGS-1250-28X", StringComparison.OrdinalIgnoreCase) => port.Number is >= 2 and <= 22,
        "dlink1210" when device.Model.Contains("DGS-1210-10/ME", StringComparison.OrdinalIgnoreCase) => port.Number is >= 1 and <= 6,
        _ => false
    };
    public static string ManualProtection(Device d, Port p, IReadOnlyList<Device>? knownDevices = null) {
        if (!ClientPort(d, p) || p.IfType != 6) return "Магистральный, служебный порт или профиль наблюдения";
        if (p.Pvid == 99 || p.TaggedVlans.Contains(99) || p.UntaggedVlans.Contains(99)) return "VLAN управления 99";
        if (new[] { "uplink", "trunk", "mgmt", "management", "lag", "reserved" }.Any(p.Alias.ToLowerInvariant().Contains)) return "Магистральный или зарезервированный порт";
        if (d.Neighbors.Any(n => n.LocalIfIndex == p.IfIndex && n.RemoteKind is "switch" or "router")) return "Соединение с сетевым оборудованием";
        if (InfrastructureLink(d, p, knownDevices)) return "Соединение с сетевым оборудованием";
        return "";
    }
    // A port where end devices connect directly: not an uplink to known network
    // equipment and not a LLDP link to a switch/router. Phones are edge devices.
    public static bool IsEdgePort(Device d, Port p, IReadOnlyList<Device>? knownDevices = null) =>
        p.IfType == 6 && !d.Neighbors.Any(n => n.LocalIfIndex == p.IfIndex && n.RemoteKind is "switch" or "router") &&
        !new[] { "uplink", "trunk", "lag" }.Any(p.Alias.ToLowerInvariant().Contains) && !InfrastructureLink(d, p, knownDevices) &&
        !d.Neighbors.Any(n => n.LocalIfIndex == p.IfIndex && n.RemoteKind == "neighbor" && knownDevices?.Any(k => k.Name.Equals(n.RemoteName, StringComparison.OrdinalIgnoreCase)) == true);
    private static bool InfrastructureLink(Device device, Port port, IReadOnlyList<Device>? known) {
        if (known is null) return false;
        bool Matches(Neighbor n, Device peer) => n.RemoteKind != "phone" && !n.Description.Contains("Grandstream", StringComparison.OrdinalIgnoreCase) &&
            (n.ChassisId != "" && (n.ChassisId.Equals(peer.ChassisId, StringComparison.OrdinalIgnoreCase) || peer.Ports.Any(p => p.MacAddress.Equals(n.ChassisId, StringComparison.OrdinalIgnoreCase))) ||
             n.RemoteName != "" && n.RemoteName.Equals(peer.Name, StringComparison.OrdinalIgnoreCase));
        return device.Neighbors.Any(n => n.LocalIfIndex == port.IfIndex && (Matches(n, device) && TopologyBuilder.ResolvePort(device, n.RemotePort)?.IfIndex != port.IfIndex || known.Any(peer => peer.Address != device.Address && Matches(n, peer)))) ||
            known.Where(peer => peer.Address != device.Address).Any(peer => peer.Neighbors.Any(n => Matches(n, device) && TopologyBuilder.ResolvePort(device, n.RemotePort, n.RemotePortMac)?.IfIndex == port.IfIndex));
    }
    public static void Observe(Port p, PortMemory memory, DateTimeOffset now, bool successful, TimeSpan? maximumGap = null) {
        if (!successful || p.Admin != "up" || p.Oper != "down") { memory.DownObservations = 0; memory.DownSince = null; memory.LastObservation = successful ? now : null; return; }
        if (maximumGap is { } gap && memory.LastObservation is { } previous && (now - previous > gap || now < previous)) { memory.DownSince = null; memory.DownObservations = 0; }
        memory.DownSince ??= now;
        memory.DownObservations++;
        memory.LastObservation = now;
    }
    public static void Evaluate(Device d, Port p, PortMemory m, Settings s, DateTimeOffset now, IReadOnlyList<Device>? knownDevices = null) {
        p.ManualBlockReason = ManualProtection(d, p, knownDevices); p.ManualAllowed = p.ManualBlockReason == "";
        p.ProtectionReason = Protection(d, p, m, knownDevices); p.Protected = p.ProtectionReason.Length > 0;
        p.DownSince = m.DownSince; p.DownObservations = m.DownObservations; p.ManualUntil = m.ManualUntil;
        p.Quarantined = p.Pvid is { } pvid && pvid == s.QuarantineVlan;
        p.QuarantineFrom = p.Quarantined ? m.OriginalVlan : null;
        p.Candidate = false;
        p.Decision = !d.Complete || d.Status != "online" ? "Нет свежих данных" :
            p.Quarantined ? $"Закрыт · карантин VLAN {s.QuarantineVlan}" :
            p.Protected ? p.ProtectionReason : p.Admin == "down" ? "Уже отключён" :
            p.Admin != "up" || p.Oper == "unknown" ? "Состояние неизвестно" : p.Oper != "down" ? "Линк активен" :
            m.ManualUntil > now ? "Защита после ручного открытия" :
            !d.TopologyComplete ? "Недостаточно данных о соседях и MAC" :
            p.Macs.Count > 0 ? "В MAC-таблице есть устройства" :
            m.DownObservations < s.RequiredDownObservations ? $"Ожидание опросов: {m.DownObservations}/{s.RequiredDownObservations}" :
            m.DownSince is null || now - m.DownSince < TimeSpan.FromMinutes(s.InactiveMinutes) ? "Наблюдение за простоем" : "Кандидат на отключение";
        p.Candidate = p.Decision == "Кандидат на отключение";
    }
}
