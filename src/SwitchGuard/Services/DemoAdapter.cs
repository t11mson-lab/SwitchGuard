using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
namespace SwitchGuard.Services;

public sealed class DemoAdapter : IDeviceAdapter {
    private readonly Store store;
    private readonly object sync = new();
    private readonly Dictionary<string, Device> devices;
    public DemoAdapter(Store store) {
        this.store = store;
        devices = store.Read<Dictionary<string, Device>>(Key) ?? Seed().ToDictionary(d => d.Address);
    }
    private static IEnumerable<Device> Seed() {
        var sw1 = new Device { Address = "172.30.99.11", Name = "LAB-SW1", Model = "D-Link DGS-1210-10/ME", Profile = "dlink1210", ChassisId = "40:86:CB:69:FC:A0", Complete = true, TopologyComplete = true,
            Ports = Enumerable.Range(1, 10).Select(n => new Port { IfIndex = 100 + n, Number = n, Name = $"{n}", IfType = 6, Admin = "up", Oper = n is 7 or 8 or 9 ? "up" : "down", SpeedMbps = 1000, StpState = n is 7 or 8 or 9 ? "forwarding" : "disabled", Pvid = n == 7 ? 99 : 10, TaggedVlans = n is 8 or 9 ? [10, 20, 30, 99] : [], Alias = n is 8 or 9 ? "uplink" : "" }).ToList(),
            Neighbors = [new(108,"8","LAB-SW2","eth1/0/1","00:1B:11:22:33:40","D-Link DGS-1250-28X"), new(109,"9","LAB-GW","sfp1","D4:01:C3:76:3F:81","MikroTik RB760iGS")], StpAvailable = true };
        var sw2 = new Device { Address = "172.30.99.12", Name = "LAB-SW2", Model = "D-Link DGS-1250-28X", Profile = "dlink1250", ChassisId = "00:1B:11:22:33:40", Complete = true, TopologyComplete = true,
            Ports = Enumerable.Range(1, 28).Select(n => new Port { IfIndex = 500 + n, Number = n, Name = $"eth1/0/{n}", IfType = 6, Admin = n is 10 or 11 ? "down" : "up", Oper = n is 1 or 3 or 5 or 15 or 24 ? "up" : "down", SpeedMbps = n > 24 ? 10000 : 1000,
                StpState = n == 3 ? "blocking" : n is 1 or 5 or 15 or 24 ? "forwarding" : "disabled",
                Pvid = n is 23 or 24 ? 99 : 10, TaggedVlans = n == 1 ? [10, 20, 30, 99] : n is >= 2 and <= 22 ? [20] : [], UntaggedVlans = n is 23 or 24 ? [99] : [10], Alias = n == 1 ? "uplink-LAB-SW1" : n == 3 ? "uplink-MikroTik-ether1" : "",
                Macs = n == 5 ? [new("EC:74:D7:13:1A:98",20),new("84:A9:38:8D:F9:0B",10)] : n == 15 ? [new("38:2C:4A:78:20:10",10)] : [] }).ToList(),
            Neighbors = [new(501,"eth1/0/1","LAB-SW1","8","40:86:CB:69:FC:A0","D-Link DGS-1210-10/ME"),new(503,"eth1/0/3","LAB-GW","ether1","D4:01:C3:76:3F:81","MikroTik RB760iGS"),new(505,"eth1/0/5","Grandstream GXP1620","LAN","EC:74:D7:13:1A:98","Grandstream GXP1620")], StpAvailable = true };
        var gw = new Device { Address = "172.30.99.1", Name = "LAB-GW", Model = "MikroTik RB760iGS", Profile = "router", ChassisId = "D4:01:C3:76:3F:81", Complete = true, TopologyComplete = true,
            Ports = [new() { IfIndex = 1, Number = 1, Name = "ether1", IfType = 6, Admin = "up", Oper = "up", SpeedMbps = 1000 },
                new() { IfIndex = 3, Number = 3, Name = "ether3", IfType = 6, Admin = "up", Oper = "up", SpeedMbps = 1000, Macs = [new("20:7B:D2:60:43:93", null)] },
                new() { IfIndex = 6, Number = null, Name = "sfp1", IfType = 6, Admin = "up", Oper = "up", TaggedVlans = [10,20,30,99], SpeedMbps = 1000 }],
            Neighbors = [new(6,"sfp1","LAB-SW1","9","40:86:CB:69:FC:A0","D-Link DGS-1210-10/ME"), new(1,"ether1","LAB-SW2","eth1/0/3","00:1B:11:22:33:40","D-Link DGS-1250-28X")],
            Arp = [new("20:7B:D2:60:43:93","172.30.99.150",3), new("EC:74:D7:13:1A:98","172.30.99.20",6), new("84:A9:38:8D:F9:0B","172.30.99.101",6), new("38:2C:4A:78:20:10","172.30.99.102",6)] };
        return [sw1, sw2, gw];
    }
    public Task<Device> Read(Target target, Settings settings, CancellationToken ct) { lock (sync) {
        ct.ThrowIfCancellationRequested();
        if (!devices.TryGetValue(target.Address, out var d)) throw new OperationException("В демонстрационном стенде такого адреса нет.");
        if (d.Status == "offline") throw new OperationException("Имитация потери связи со свичом.");
        // Traffic on active ports so rates and counters are visible in the demo.
        for (int i = 0; i < d.Ports.Count; i++) if (d.Ports[i] is { Admin: "up", Oper: "up" } p)
            d.Ports[i] = p with { InOctets = p.InOctets + Random.Shared.Next(2_000_000, 40_000_000), OutOctets = p.OutOctets + Random.Shared.Next(500_000, 9_000_000) };
        // A JSON copy prevents a failed/simulated write from mutating a published snapshot.
        var copy = System.Text.Json.JsonSerializer.Deserialize<Device>(System.Text.Json.JsonSerializer.Serialize(d, Store.Json), Store.Json)!;
        return Task.FromResult(copy with { LastSuccess = DateTimeOffset.UtcNow, Profile = target.Profile });
    } }
    public Task SetAdmin(Device device, Port port, bool open, Settings settings, CancellationToken ct) { lock (sync) {
        var p = devices[device.Address].Ports.Single(p => p.IfIndex == port.IfIndex);
        p.Admin = open ? "up" : "down";
        p.Oper = open && p.Macs.Count > 0 ? "up" : "down";
        Save(); return Task.CompletedTask;
    } }
    public Task<(string Admin, string Oper)?> ReadPortState(Device device, int ifIndex, Settings settings, CancellationToken ct) { lock (sync) {
        if (!devices.TryGetValue(device.Address, out var d) || d.Status == "offline") throw new OperationException("Имитация потери связи со свичом.");
        var p = d.Ports.FirstOrDefault(p => p.IfIndex == ifIndex) ?? throw new OperationException("Порт не найден.");
        return Task.FromResult<(string, string)?>((p.Admin, p.Oper));
    } }
    public Task SetSystemName(Device device, string name, Settings settings, CancellationToken ct) { lock (sync) {
        if (!devices.TryGetValue(device.Address, out var d)) throw new OperationException("Устройство не найдено.");
        devices[device.Address] = d with { Name = name };
        Save(); return Task.CompletedTask;
    } }
    public Task EnsureVlan(Device device, int vlan, string name, Settings settings, CancellationToken ct) => Task.CompletedTask;
    public Task MoveAccessPort(Device device, Port port, int from, int to, Settings settings, CancellationToken ct) { lock (sync) {
        var ports = devices[device.Address].Ports; var i = ports.FindIndex(p => p.IfIndex == port.IfIndex);
        if (i < 0 || ports[i].Pvid != from) throw new OperationException($"Порт не находится в VLAN {from}.");
        ports[i] = ports[i] with { Pvid = to, UntaggedVlans = [to], TaggedVlans = [], Macs = ports[i].Macs.Select(m => m with { Vlan = to }).ToList() };
        Save(); return Task.CompletedTask;
    } }
    public Task<Dictionary<int, PortObservation>?> ObservePorts(Device device, IReadOnlyCollection<int> ifIndexes, int vlan, Settings settings, CancellationToken ct) { lock (sync) {
        if (!devices.TryGetValue(device.Address, out var d) || d.Status == "offline") throw new OperationException("Имитация потери связи со свичом.");
        return Task.FromResult<Dictionary<int, PortObservation>?>(ifIndexes.ToDictionary(i => i, i => d.Ports.FirstOrDefault(p => p.IfIndex == i) is { } p
            ? new PortObservation(p.Oper, p.Macs.Select(m => m.Address).Distinct().ToList()) : new PortObservation("unknown", [])));
    } }
    // Demo load: traffic on active ports; LAB-SW2 port 15 (office PC) has a bad cable and collects CRC errors.
    public Task<Dictionary<int, PortCounters>?> ReadCounters(Device device, IReadOnlyCollection<int> ifIndexes, Settings settings, CancellationToken ct) { lock (sync) {
        if (!devices.TryGetValue(device.Address, out var d) || d.Status == "offline") throw new OperationException("Имитация потери связи со свичом.");
        var result = new Dictionary<int, PortCounters>();
        for (int i = 0; i < d.Ports.Count; i++) {
            var p = d.Ports[i]; if (!ifIndexes.Contains(p.IfIndex)) continue;
            if (p is { Admin: "up", Oper: "up" }) {
                var busy = p.Number == 1 && d.Profile == "dlink1250";
                d.Ports[i] = p = p with { InOctets = p.InOctets + Random.Shared.Next(busy ? 1_000_000_000 : 2_000_000, busy ? 1_200_000_000 : 40_000_000), OutOctets = p.OutOctets + Random.Shared.Next(500_000, 9_000_000),
                    InErrors = p.InErrors + (d.Profile == "dlink1250" && p.Number == 15 ? Random.Shared.Next(2, 9) : 0) };
            }
            result[p.IfIndex] = new(p.InOctets, p.OutOctets, p.InErrors, p.OutErrors, p.Oper, p.InErrors, p.Oper == "up" ? "full" : "");
        }
        return Task.FromResult<Dictionary<int, PortCounters>?>(result);
    } }
    public async Task<CableTest> TestCable(Device device, Port port, Settings settings, CancellationToken ct) {
        await Task.Delay(TimeSpan.FromMilliseconds(600), ct);
        List<CablePair> pairs = port.Oper == "up"
            ? device.Profile == "dlink1250" && port.Number == 15 ? [new(1, "ok", 23), new(2, "open", 7), new(3, "ok", 23), new(4, "ok", 24)] : [new(1, "ok", 12), new(2, "ok", 12), new(3, "ok", 13), new(4, "ok", 12)]
            : port.Number is { } n && n % 3 == 0 ? [new(1, "open", 4), new(2, "open", 4), new(3, "open", 4), new(4, "open", 4)] : [new(1, "no-cable", null), new(2, "no-cable", null), new(3, "no-cable", null), new(4, "no-cable", null)];
        return CableDiagnostics.Describe(device, port, port.Oper == "up", pairs, "Демо");
    }
    public Task<List<Target>> Discover(Settings settings, CancellationToken ct) => Task.FromResult(devices.Keys.Where(ip => !settings.Targets.Any(t => t.Address == ip)).Select(ip => new Target(ip)).ToList());
    public void SetLink(string address, int index, bool up) { lock (sync) {
        var p = devices[address].Ports.Single(p => p.IfIndex == index);
        if (p.Admin != "up" && up) throw new OperationException("Сначала включите порт.");
        p.Oper = up ? "up" : "down";
        p.Macs.Clear(); if (up) p.Macs.Add(new("02:11:22:33:44:55", p.Pvid));
        Save();
    } }
    public void SetOnline(string address, bool online) { lock (sync) { devices[address].Status = online ? "online" : "offline"; Save(); } }
    // v2 adds STP, ARP and the MikroTik ether1 ↔ LAB-SW2 port 3 cable of the real stand.
    private const string Key = "demo-devices-v2";
    private void Save() => store.Save(Key, devices);
    // Demo answers as NetBIOS (Windows PC) and mDNS (Linux laptop) would.
    public Task<Dictionary<string, HostName>> ResolveNames(IReadOnlyList<ArpEntry> hosts, Settings settings, CancellationToken ct) {
        var known = new Dictionary<string, (string Name, string Source)>(StringComparer.OrdinalIgnoreCase) {
            ["38:2C:4A:78:20:10"] = ("PC-OFFICE-02", "NetBIOS"), ["20:7B:D2:60:43:93"] = ("ThinkPad", "mDNS") };
        return Task.FromResult(hosts.Where(h => known.ContainsKey(h.Mac)).ToDictionary(h => h.Mac, h => new HostName(known[h.Mac].Name, known[h.Mac].Source, h.Ip, DateTimeOffset.UtcNow) {
            Workgroup = known[h.Mac].Source == "NetBIOS" ? "LAB" : "", Os = known[h.Mac].Source == "NetBIOS" ? "Windows" : "" }, StringComparer.OrdinalIgnoreCase));
    }
    // Demo: the office PC has the Windows SNMP service enabled, the other clients do not.
    public Task<HostInventory?> ReadHost(string ip, Settings settings, CancellationToken ct) => Task.FromResult<HostInventory?>(ip != "172.30.99.102" ? null : new HostInventory {
        Ip = ip, At = DateTimeOffset.UtcNow, SysName = "PC-OFFICE-02",
        Description = "Hardware: Intel64 Family 6 Model 154 Stepping 3 AT/AT COMPATIBLE - Software: Windows Version 6.3 (Build 22631 Multiprocessor Free)",
        UptimeSeconds = 3 * 86400 + 5 * 3600 + 17 * 60, MemoryBytes = 16L * 1024 * 1024 * 1024, CpuLoad = 14, Users = 1, Processes = 212,
        Processors = Enumerable.Repeat("Intel(R) Core(TM) i5-12400", 6).ToList(),
        Disks = [new(@"C:\ Label:System  Serial Number 7a1c22e0", 511_000_000_000, 238_400_000_000), new(@"D:\ Label:Data  Serial Number 0c55e6b1", 1_000_000_000_000, 612_000_000_000)],
        SoftwareCount = 6, Software = ["1C:Предприятие 8.3", "7-Zip 24.08", "Google Chrome", "Kaspersky Endpoint Security", "Microsoft Office LTSC 2024", "Яндекс Браузер"] });
    public Task<string> SaveConfig(Device device, Settings settings, CancellationToken ct) { lock (sync) {
        ct.ThrowIfCancellationRequested();
        if (!devices.TryGetValue(device.Address, out var d) || d.Status == "offline") throw new OperationException("Имитация: свич недоступен для сохранения.");
        if (SnmpAdapter.SaveCommand(device) is null) throw new OperationException("Для этого профиля сохранение конфигурации не поддерживается.");
        return Task.FromResult("Демо: конфигурация записана в NV-RAM");
    } }
}
