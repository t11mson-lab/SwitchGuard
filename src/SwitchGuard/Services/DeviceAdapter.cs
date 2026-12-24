using System.Text.RegularExpressions;
using System.Net;
using Lextm.SharpSnmpLib;
using OperationException = SwitchGuard.Domain.OperationException;
using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
namespace SwitchGuard.Services;

public interface IDeviceAdapter {
    Task<Device> Read(Target target, Settings settings, CancellationToken ct);
    Task SetAdmin(Device device, Port port, bool open, Settings settings, CancellationToken ct);
    // Admin and link state of one port in a single request, for fast port commands.
    // null: the adapter cannot do it and the caller falls back to a full Read.
    Task<(string Admin, string Oper)?> ReadPortState(Device device, int ifIndex, Settings settings, CancellationToken ct) => Task.FromResult<(string, string)?>(null);
    // Writes the device's own system name (SNMPv2-MIB sysName.0).
    Task SetSystemName(Device device, string name, Settings settings, CancellationToken ct) => throw new OperationException("Переименование не поддерживается для этого устройства.");
    // Quarantine: create the isolated VLAN, move an access port between VLANs, and watch
    // quarantined ports (link and MACs learned in the quarantine VLAN).
    Task EnsureVlan(Device device, int vlan, string name, Settings settings, CancellationToken ct) => throw new OperationException("Закрытие через карантинный VLAN не поддерживается для этого устройства.");
    Task MoveAccessPort(Device device, Port port, int from, int to, Settings settings, CancellationToken ct) => throw new OperationException("Закрытие через карантинный VLAN не поддерживается для этого устройства.");
    Task<Dictionary<int, PortObservation>?> ObservePorts(Device device, IReadOnlyCollection<int> ifIndexes, int vlan, Settings settings, CancellationToken ct) => Task.FromResult<Dictionary<int, PortObservation>?>(null);
    // Live load: traffic and error counters, link state and duplex of the given ports in a few GETs.
    Task<Dictionary<int, PortCounters>?> ReadCounters(Device device, IReadOnlyCollection<int> ifIndexes, Settings settings, CancellationToken ct) => Task.FromResult<Dictionary<int, PortCounters>?>(null);
    // The switch's built-in cable diagnostics (TDR) of one copper port.
    Task<CableTest> TestCable(Device device, Port port, Settings settings, CancellationToken ct) => throw new OperationException("Проверка кабеля не поддерживается для этого устройства.");
    Task<List<Target>> Discover(Settings settings, CancellationToken ct);
    Task<List<Target>> Discover(Settings settings, IProgress<int> progress, CancellationToken ct) => Discover(settings, ct);
    // Persist the running configuration (survives a switch reboot). Returns a short device response.
    Task<string> SaveConfig(Device device, Settings settings, CancellationToken ct) => throw new OperationException("Сохранение конфигурации не поддерживается.");
    // Ask the hosts themselves for their names. Key: MAC.
    Task<Dictionary<string, HostName>> ResolveNames(IReadOnlyList<ArpEntry> hosts, Settings settings, CancellationToken ct) => Task.FromResult(new Dictionary<string, HostName>());
    // HOST-RESOURCES-MIB of a client computer; null when it has no SNMP agent.
    Task<HostInventory?> ReadHost(string ip, Settings settings, CancellationToken ct) => Task.FromResult<HostInventory?>(null);
    // One GET of sysName with exactly the stored community (no "public" fallback).
    Task<string> TestAccess(string address, bool write, Settings settings, CancellationToken ct) => Task.FromResult("Демо: проверка не нужна");
}
public sealed class SnmpAdapter(CredentialStore credentials, Func<string, Settings, bool, SnmpClient>? clientFactory = null) : IDeviceAdapter {
    private const string IfTable = "1.3.6.1.2.1.2.2.1";
    private const string IfX = "1.3.6.1.2.1.31.1.1.1";
    private const string Lldp = "1.0.8802.1.1.2.1";
    private SnmpClient Client(string address, Settings s, bool write = false) {
        if (clientFactory is not null) return clientFactory(address, s, write);
        var c = credentials.Read(); return SnmpClient.Create(s, address, write ? c.WriteCommunity : c.ReadCommunity == "" && s.AutomaticReadAccess ? "public" : c.ReadCommunity);
    }
    public async Task<Device> Read(Target target, Settings settings, CancellationToken ct) {
        var client = Client(target.Address, settings);
        var system = await client.Get(["1.3.6.1.2.1.1.1.0", "1.3.6.1.2.1.1.5.0"], ct);
        var description = SnmpClient.Text(system[0].Data);
        var name = SnmpClient.Text(system[1].Data);
        var warnings = new List<string>();
        var table = await client.Walk(IfTable, ct);
        var ifx = await Optional(IfX);
        var bridge = await Optional("1.3.6.1.2.1.17.1.4.1.2");
        var pvids = await Optional("1.3.6.1.2.1.17.7.1.4.5.1.1");
        var vlans = await Optional("1.3.6.1.2.1.17.7.1.4.2.1");
        var locPorts = await Optional(Lldp + ".3.7.1");
        bool lldpOk = true, fdbOk = true;
        var remotes = await Optional(Lldp + ".4.1.1", () => lldpOk = false);
        // STP and ARP are informational: their absence (e.g. RouterOS without
        // BRIDGE-MIB STP) must not add warnings or block port policy.
        var stp = await Quiet("1.3.6.1.2.1.17.2.15.1.3");
        var arpTable = await Quiet("1.3.6.1.2.1.4.22.1.2");
        string chassis = "";
        try {
            var localLldp = await client.Get([Lldp + ".3.1.0", Lldp + ".3.2.0"], ct);
            if (localLldp.Count != 2 || localLldp[0].Data is not Integer32 || locPorts.Count == 0) lldpOk = false;
            chassis = SnmpClient.Mac(localLldp[1].Data);
        }
        catch (OperationException) { lldpOk = false; warnings.Add("LLDP chassis ID недоступен"); }
        if (!lldpOk) warnings.Add("Поддержка LLDP не подтверждена; автоматическое отключение заблокировано");
        var bridgeMap = bridge.ToDictionary(v => Last(v.Id.ToString()), v => SnmpClient.Int(v.Data));
        var vlanFdb = vlans.Where(v => v.Id.ToString().StartsWith("1.3.6.1.2.1.17.7.1.4.2.1.3.", StringComparison.Ordinal))
            .GroupBy(v => SnmpClient.Int(v.Data)).ToDictionary(g => g.Key, g => g.Select(v => Last(v.Id.ToString())).Distinct().ToList());
        List<Variable> fdb;
        bool qbridge = true;
        try { fdb = await client.Walk("1.3.6.1.2.1.17.7.1.2.2.1.2", ct); }
        catch (OperationException) {
            qbridge = false;
            fdb = await Optional("1.3.6.1.2.1.17.4.3.1.2", () => fdbOk = false);
            warnings.Add("MAC-таблица без информации о VLAN (BRIDGE-MIB)");
        }
        var ports = new List<Port>();
        foreach (var index in table.Where(v => v.Id.ToString().StartsWith(IfTable + ".1.", StringComparison.Ordinal)).Select(v => Last(v.Id.ToString()))) {
            var type = Value(table, IfTable + $".3.{index}");
            // Keep physical Ethernet and LAGs, never address a logical VLAN as a cable port.
            if (SnmpClient.Int(type ?? new Integer32(0)) is not (6 or 161 or 117)) continue;
            var ifname = String(ifx, IfX + $".1.{index}");
            var descr = String(table, IfTable + $".2.{index}");
            if (string.IsNullOrWhiteSpace(ifname)) ifname = descr;
            var number = PortNumber(ifname) ?? PortNumber(descr);
            var bridgePorts = bridgeMap.Where(kv => kv.Value == index).Select(kv => kv.Key).ToList();
            var portMacs = new List<MacEntry>();
            foreach (var entry in fdb.Where(v => bridgePorts.Contains(SnmpClient.Int(v.Data)))) {
                var parts = entry.Id.ToString().Split('.').Select(int.Parse).ToArray();
                var mac = NativeMac.Parse(string.Join(":", parts.TakeLast(6).Select(x => x.ToString("X2"))));
                if (mac is null) continue;
                var associatedVlans = qbridge ? vlanFdb.GetValueOrDefault(parts[^7]) : null;
                if (associatedVlans is { Count: > 0 }) portMacs.AddRange(associatedVlans.Select(v => new MacEntry(mac, v)));
                else portMacs.Add(new(mac, null));
            }
            int? pvid = bridgePorts.Select(b => Value(pvids, "1.3.6.1.2.1.17.7.1.4.5.1.1." + b)).Where(v => v is not null).Select(v => (int?)SnmpClient.Int(v!)).FirstOrDefault();
            var tagged = new List<int>(); var untagged = new List<int>();
            foreach (var vlan in vlans.Where(v => v.Id.ToString().StartsWith("1.3.6.1.2.1.17.7.1.4.2.1.4.", StringComparison.Ordinal))) {
                int vid = Last(vlan.Id.ToString());
                bool egress = bridgePorts.Any(b => Bitmap(vlan.Data, b));
                var untag = Value(vlans, vlan.Id.ToString().Replace(".1.4.2.1.4.", ".1.4.2.1.5.", StringComparison.Ordinal));
                if (egress) { if (untag is not null && bridgePorts.Any(b => Bitmap(untag, b))) untagged.Add(vid); else tagged.Add(vid); }
            }
            var stpState = bridgePorts.Select(b => Value(stp, "1.3.6.1.2.1.17.2.15.1.3." + b)).Where(v => v is not null).Select(v => StpName(SnmpClient.Int(v!))).FirstOrDefault() ?? "";
            long.TryParse(Value(ifx, IfX + $".15.{index}")?.ToString(), out var highSpeed);
            long.TryParse(Value(table, IfTable + $".5.{index}")?.ToString(), out var speed);
            ports.Add(new() {
                IfIndex = index, Number = number, Name = ifname, Alias = String(ifx, IfX + $".18.{index}"), IfType = SnmpClient.Int(type!),
                MacAddress = Value(table, IfTable + $".6.{index}") is { } physical ? SnmpClient.Mac(physical) : "",
                Admin = Admin(Value(table, IfTable + $".7.{index}")), Oper = Oper(Value(table, IfTable + $".8.{index}")),
                SpeedMbps = highSpeed > 0 ? highSpeed : speed / 1000000, Pvid = pvid, StpState = stpState,
                InOctets = Counter(ifx, IfX + $".6.{index}") ?? Counter(table, IfTable + $".10.{index}") ?? 0,
                OutOctets = Counter(ifx, IfX + $".10.{index}") ?? Counter(table, IfTable + $".16.{index}") ?? 0,
                InErrors = Counter(table, IfTable + $".14.{index}") ?? 0, OutErrors = Counter(table, IfTable + $".20.{index}") ?? 0,
                Macs = portMacs.Distinct().ToList(), TaggedVlans = tagged.Distinct().ToList(), UntaggedVlans = untagged.Distinct().ToList()
            });
        }
        if (ports.Count == 0 || ports.Any(p => p.Admin == "unknown" || p.Oper == "unknown")) throw new OperationException("Неполные данные состояния физических портов.");
        var neighbors = new List<Neighbor>();
        foreach (var row in remotes.Where(v => v.Id.ToString().StartsWith(Lldp + ".4.1.1.9.", StringComparison.Ordinal))) {
            var suffix = row.Id.ToString()[(Lldp + ".4.1.1.9.").Length..];
            var idx = suffix.Split('.'); if (idx.Length != 3) continue;
            var localNumber = int.Parse(idx[1]);
            var localId = Value(locPorts, Lldp + $".3.7.1.3.{localNumber}");
            var localDescr = String(locPorts, Lldp + $".3.7.1.4.{localNumber}");
            var localName = localId is null ? "" : SnmpClient.Text(localId);
            var localMac = localId is not null && Value(locPorts, Lldp + $".3.7.1.2.{localNumber}") is { } localType && SnmpClient.Int(localType) == 3 ? SnmpClient.Mac(localId) : "";
            var port = ports.FirstOrDefault(p => string.Equals(p.Name, localName, StringComparison.OrdinalIgnoreCase))
                ?? ports.FirstOrDefault(p => localMac != "" && p.MacAddress == localMac)
                ?? ports.FirstOrDefault(p => p.Number is not null && p.Number == (PortNumber(localName) ?? PortNumber(localDescr)));
            if (port is null) { lldpOk = false; warnings.Add($"Не удалось сопоставить LLDP-порт {localNumber} с ifIndex"); continue; }
            var remoteChassis = Value(remotes, Lldp + ".4.1.1.5." + suffix);
            var remotePort = Value(remotes, Lldp + ".4.1.1.7." + suffix);
            var portSubtype = Value(remotes, Lldp + ".4.1.1.6." + suffix);
            var remotePortMac = remotePort is not null && portSubtype is not null && SnmpClient.Int(portSubtype) == 3 ? SnmpClient.Mac(remotePort) : "";
            var remotePortName = remotePortMac != "" ? remotePortMac : remotePort is null ? "?" : SnmpClient.Text(remotePort);
            var remotePortDescription = String(remotes, Lldp + ".4.1.1.8." + suffix);
            if (remotePortMac != "" && remotePortDescription != "") remotePortName = remotePortDescription;
            var capabilities = Value(remotes, Lldp + ".4.1.1.12." + suffix) as OctetString;
            var bits = capabilities?.GetRaw().FirstOrDefault() ?? 0;
            // LLDP capability BITS: 0x20 bridge, 0x08 router, 0x04 telephone, 0x01 station only.
            var kind = (bits & 4) != 0 ? "phone" : (bits & 40) != 0 ? "switch" : (bits & 1) != 0 ? "station" : "neighbor";
            neighbors.Add(new(port.IfIndex, port.Name, SnmpClient.Text(row.Data), remotePortName,
                remoteChassis is null ? "" : SnmpClient.Mac(remoteChassis),
                WebUtility.HtmlDecode(String(remotes, Lldp + ".4.1.1.10." + suffix)), remotePortMac, kind, remotePortDescription));
        }
        if (bridgeMap.Count == 0) { fdbOk = false; warnings.Add("Нет соответствия bridge port → ifIndex"); }
        var arp = new List<ArpEntry>();
        foreach (var row in arpTable) {
            // ipNetToMediaPhysAddress.<ifIndex>.<a>.<b>.<c>.<d>
            var parts = row.Id.ToString()["1.3.6.1.2.1.4.22.1.2.".Length..].Split('.');
            if (parts.Length != 5 || !int.TryParse(parts[0], out var arpIf)) continue;
            var mac = SnmpClient.Mac(row.Data);
            if (mac != "" && mac != "00:00:00:00:00:00") arp.Add(new(mac, string.Join('.', parts[1..]), arpIf));
        }
        return new() { Address = target.Address, Name = string.IsNullOrWhiteSpace(name) ? target.Address : name, Model = description, Profile = target.Profile,
            ChassisId = chassis, LastSuccess = DateTimeOffset.UtcNow, Complete = true, TopologyComplete = lldpOk && fdbOk,
            Ports = ports, Neighbors = neighbors, Arp = arp.Take(4096).ToList(), StpAvailable = ports.Any(p => p.StpState != ""), Warnings = warnings.Distinct().ToList() };
        async Task<List<Variable>> Optional(string root, Action? failed = null) {
            try { return await client.Walk(root, ct); }
            catch (OperationException) { failed?.Invoke(); warnings.Add($"Таблица {root} недоступна"); return []; }
        }
        async Task<List<Variable>> Quiet(string root) {
            try { return await client.Walk(root, ct); } catch (OperationException) { return []; }
        }
    }
    public async Task SetAdmin(Device device, Port port, bool open, Settings settings, CancellationToken ct) {
        if (!settings.NetworkWritesEnabled) throw new OperationException("Изменение реальных портов выключено в настройках.");
        if (credentials.Read().WriteCommunity == "" && clientFactory is null)
            throw new OperationException("Не задана SNMP community для записи. В настройках укажите community свича с правом Read-Write; пароль администратора не подходит.");
        try { await Client(device.Address, settings, true).SetAdmin(port.IfIndex, open, ct); }
        catch (OperationException ex) when (ex.Message.StartsWith("Нет ответа SNMP")) {
            throw new OperationException("Свич не ответил на SNMP SET. Возможны неверная community записи, ограничения доступа или потеря связи. Команда не повторяется; обновите состояние порта перед следующей попыткой.");
        }
    }
    private VlanControl Vlans(Device device, Settings settings) {
        if (!settings.NetworkWritesEnabled) throw new OperationException("Изменение реальных портов выключено в настройках.");
        if (credentials.Read().WriteCommunity == "" && clientFactory is null) throw new OperationException("Не задана SNMP community для записи.");
        return new(Client(device.Address, settings), Client(device.Address, settings, true));
    }
    public async Task SetSystemName(Device device, string name, Settings settings, CancellationToken ct) {
        if (!settings.NetworkWritesEnabled) throw new OperationException("Разрешите изменение реальных устройств в настройках.");
        if (credentials.Read().WriteCommunity == "" && clientFactory is null) throw new OperationException("Не задана SNMP community для записи.");
        const string SysName = "1.3.6.1.2.1.1.5.0";
        try { await Client(device.Address, settings, true).Set([new(new ObjectIdentifier(SysName), new OctetString(name))], ct); }
        catch (OperationException ex) {
            throw new OperationException(device.Profile == "router"
                ? "MikroTik не принял имя по SNMP (обычно запись SNMP на нём выключена). Задайте имя в его терминале: /system identity set name=" + name
                : "Свич не принял новое имя: " + ex.Message);
        }
        var check = await Client(device.Address, settings).Get([SysName], ct);
        if (check.Count == 0 || SnmpClient.Text(check[0].Data) != name) throw new OperationException("Свич ответил, но имя не изменилось.");
    }
    public Task EnsureVlan(Device device, int vlan, string name, Settings settings, CancellationToken ct) => Vlans(device, settings).EnsureVlan(vlan, name, ct);
    public Task MoveAccessPort(Device device, Port port, int from, int to, Settings settings, CancellationToken ct) => Vlans(device, settings).MoveAccessPort(port.IfIndex, from, to, ct);
    public async Task<Dictionary<int, PortObservation>?> ObservePorts(Device device, IReadOnlyCollection<int> ifIndexes, int vlan, Settings settings, CancellationToken ct) =>
        await new VlanControl(Client(device.Address, settings), Client(device.Address, settings)).Observe(ifIndexes, vlan, ct);
    public async Task<(string Admin, string Oper)?> ReadPortState(Device device, int ifIndex, Settings settings, CancellationToken ct) {
        var values = await Client(device.Address, settings).Get([$"{IfTable}.7.{ifIndex}", $"{IfTable}.8.{ifIndex}"], ct);
        return values.Count == 2 ? (Admin(values[0].Data), Oper(values[1].Data)) : null;
    }
    private const string Dot3 = "1.3.6.1.2.1.10.7.2.1";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> noDot3 = new();
    // Nine columns per port, four ports per GET: well under the PDU size every agent accepts.
    public async Task<Dictionary<int, PortCounters>?> ReadCounters(Device device, IReadOnlyCollection<int> ifIndexes, Settings settings, CancellationToken ct) {
        var client = Client(device.Address, settings); var result = new Dictionary<int, PortCounters>();
        foreach (var chunk in ifIndexes.Chunk(4)) {
            List<string> Oids(bool dot3) => chunk.SelectMany(i => new[] { $"{IfX}.6.{i}", $"{IfX}.10.{i}", $"{IfTable}.10.{i}", $"{IfTable}.16.{i}", $"{IfTable}.14.{i}", $"{IfTable}.20.{i}", $"{IfTable}.8.{i}" }
                .Concat(dot3 ? [$"{Dot3}.3.{i}", $"{Dot3}.19.{i}"] : [])).ToList();
            List<Variable> values;
            bool dot3 = !noDot3.ContainsKey(device.Address);
            try { values = (await client.Get(Oids(dot3), ct)).ToList(); }
            // RouterOS answers EtherLike-MIB with an integer the SNMP parser rejects; read without it from then on.
            catch (OperationException ex) when (dot3 && ex.Message.StartsWith("Получен некорректный ответ", StringComparison.Ordinal)) {
                noDot3[device.Address] = true;
                values = (await client.Get(Oids(false), ct)).ToList();
            }
            foreach (var i in chunk) {
                long? Num(string oid) => values.FirstOrDefault(v => v.Id.ToString() == oid) is { } v && v.Data.TypeCode is SnmpType.Counter32 or SnmpType.Counter64 or SnmpType.Gauge32 or SnmpType.Integer32 && ulong.TryParse(v.Data.ToString(), out var n) ? (long)Math.Min(n, long.MaxValue) : null;
                var oper = values.FirstOrDefault(v => v.Id.ToString() == $"{IfTable}.8.{i}")?.Data;
                var duplex = Num($"{Dot3}.19.{i}") switch { 2 => "half", 3 => "full", _ => "" };
                result[i] = new(Num($"{IfX}.6.{i}") ?? Num($"{IfTable}.10.{i}") ?? 0, Num($"{IfX}.10.{i}") ?? Num($"{IfTable}.16.{i}") ?? 0,
                    Num($"{IfTable}.14.{i}") ?? 0, Num($"{IfTable}.20.{i}") ?? 0, Oper(oper), Num($"{Dot3}.3.{i}"), duplex);
            }
        }
        return result;
    }
    public Task<CableTest> TestCable(Device device, Port port, Settings settings, CancellationToken ct) {
        if (!settings.NetworkWritesEnabled) throw new OperationException("Тест кабеля запускается командой SNMP SET: разрешите изменение реальных устройств в настройках.");
        if (credentials.Read().WriteCommunity == "" && clientFactory is null) throw new OperationException("Не задана SNMP community для записи.");
        return CableDiagnostics.Run(device, port, Client(device.Address, settings), Client(device.Address, settings, true), ct);
    }
    public async Task<string> SaveConfig(Device device, Settings settings, CancellationToken ct) {
        if (!settings.NetworkWritesEnabled) throw new OperationException("Изменение реальных устройств выключено в настройках.");
        var command = SaveCommand(device) ?? throw new OperationException("Для этого профиля сохранение конфигурации не поддерживается.");
        var c = credentials.Read();
        if (c.AdminUser == "") throw new OperationException("Для сохранения конфигурации укажите логин администратора свича в настройках.");
        var local = System.Net.IPAddress.Parse(settings.LocalAddress);
        NetworkScope.ValidateBinding(settings);
        var remote = NetworkScope.TargetAddress(device.Address, settings.DiscoveryCidr);
        return await TelnetCli.Run(local, remote, c.AdminUser, c.AdminPassword, command, ct);
    }
    // Commands verified on the lab stand 04.12.2026 (DGS-1210-10/ME 6.14, DGS-1250-28X 2.04).
    public static TelnetCli.Command? SaveCommand(Device d) => d.Profile switch {
        "dlink1210" when d.Model.Contains("DGS-1210-10/ME", StringComparison.OrdinalIgnoreCase) => new("save", null),
        "dlink1250" when d.Model.Contains("DGS-1250-28X", StringComparison.OrdinalIgnoreCase) => new("copy running-config startup-config", "[y/n]"),
        _ => null
    };
    public async Task<Dictionary<string, HostName>> ResolveNames(IReadOnlyList<ArpEntry> hosts, Settings settings, CancellationToken ct) {
        var nic = NetworkScope.ValidateBinding(settings);
        var local = IPAddress.Parse(settings.LocalAddress); var index = nic.GetIPProperties().GetIPv4Properties()?.Index;
        var found = new System.Collections.Concurrent.ConcurrentDictionary<string, HostName>();
        await Parallel.ForEachAsync(hosts.Where(h => NetworkScope.IsPrivateHost(h.Ip)).Take(64), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (h, token) => {
            if (await HostNames.Resolve(local, IPAddress.Parse(h.Ip), index, token) is { } r)
                found[h.Mac] = new(r.Name, r.Source, h.Ip, DateTimeOffset.UtcNow) { Workgroup = r.Workgroup, Model = r.Model, Os = r.Os };
        });
        return new(found);
    }
    public async Task<string> TestAccess(string address, bool write, Settings settings, CancellationToken ct) {
        var c = credentials.Read(); var community = write ? c.WriteCommunity : c.ReadCommunity;
        if (community == "" && !write && settings.AutomaticReadAccess) community = "public";
        if (community == "") throw new OperationException(write ? "Не задана SNMP community для записи. Укажите community с правом Read-Write в настройках; пароль администратора не подходит." : "Не задана SNMP community для чтения.");
        var client = clientFactory?.Invoke(address, settings, write) ?? SnmpClient.Create(settings, address, community);
        var reply = await client.Get(["1.3.6.1.2.1.1.5.0"], ct);
        return "принята для чтения, устройство " + SnmpClient.Text(reply[0].Data) + (write ? ". Право записи не проверялось: SET не отправлялся." : "");
    }
    private const string Hr = "1.3.6.1.2.1.25";
    public async Task<HostInventory?> ReadHost(string ip, Settings settings, CancellationToken ct) {
        var c = credentials.Read();
        // Any computer on a client port can capture what we send it, so it only ever
        // receives the dedicated host community (default "public"), never the switch one.
        var community = c.HostCommunity != "" ? c.HostCommunity : "public";
        var client = clientFactory?.Invoke(ip, settings, false) ?? SnmpClient.CreateForHost(settings, ip, community);
        IList<Variable> basic;
        try { basic = await client.Get(["1.3.6.1.2.1.1.1.0", "1.3.6.1.2.1.1.5.0", Hr + ".1.1.0", Hr + ".2.2.0", Hr + ".1.5.0", Hr + ".1.6.0"], ct); }
        catch (OperationException) { throw; } // Preserve the failure reason for client diagnostics.
        ISnmpData? At(int i) => i < basic.Count && basic[i].Data.TypeCode is not (SnmpType.NoSuchObject or SnmpType.NoSuchInstance) ? basic[i].Data : null;
        async Task<List<Variable>> Table(string root) { try { return await client.Walk(root, ct); } catch (OperationException) { return []; } }
        var storage = await Table(Hr + ".2.3.1");
        var devices = await Table(Hr + ".3.2.1");
        var loads = await Table(Hr + ".3.3.1.2");
        var software = await Table(Hr + ".6.3.1.2");
        var disks = new List<DiskInfo>();
        foreach (var type in storage.Where(v => v.Id.ToString().StartsWith(Hr + ".2.3.1.2.", StringComparison.Ordinal) && v.Data.ToString() == Hr + ".2.1.4")) {
            var i = Last(type.Id.ToString());
            long unit = Counter(storage, $"{Hr}.2.3.1.4.{i}") ?? 0, size = Counter(storage, $"{Hr}.2.3.1.5.{i}") ?? 0, used = Counter(storage, $"{Hr}.2.3.1.6.{i}") ?? 0;
            if (unit > 0 && size > 0) disks.Add(new(String(storage, $"{Hr}.2.3.1.3.{i}"), size * unit, used * unit));
        }
        var processors = devices.Where(v => v.Id.ToString().StartsWith(Hr + ".3.2.1.2.", StringComparison.Ordinal) && v.Data.ToString() == Hr + ".3.1.3")
            .Select(v => String(devices, $"{Hr}.3.2.1.3.{Last(v.Id.ToString())}")).ToList();
        var names = software.Select(v => SnmpClient.Text(v.Data).Trim()).Where(n => n != "").Distinct().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        // An agent that answers without system or host-resources data tells us nothing useful.
        if (At(0) is null && At(1) is null && At(2) is null && At(3) is null && disks.Count == 0 && processors.Count == 0) return null;
        long? Ticks(ISnmpData? d) => d is TimeTicks t ? (long)(t.ToUInt32() / 100) : null;
        int? Number(ISnmpData? d) => d is Integer32 or Gauge32 ? SnmpClient.Int(d) : null;
        return new() {
            Ip = ip, At = DateTimeOffset.UtcNow, Description = At(0) is { } desc ? SnmpClient.Text(desc).Trim() : "", SysName = At(1) is { } sn ? SnmpClient.Text(sn).Trim() : "",
            UptimeSeconds = Ticks(At(2)), MemoryBytes = Number(At(3)) is { } kb ? kb * 1024L : null, Users = Number(At(4)), Processes = Number(At(5)),
            Processors = processors, CpuLoad = loads.Count == 0 ? null : (int)Math.Round(loads.Average(l => SnmpClient.Int(l.Data))),
            Disks = disks, SoftwareCount = names.Count, Software = names.Take(400).ToList() };
    }
    public Task<List<Target>> Discover(Settings settings, CancellationToken ct) => Discover(settings, new Progress<int>(), ct);
    public async Task<List<Target>> Discover(Settings settings, IProgress<int> progress, CancellationToken ct) {
        int completed = 0;
        var discovered = new System.Collections.Concurrent.ConcurrentBag<Target>();
        await Parallel.ForEachAsync(NetworkScope.Hosts(settings.DiscoveryCidr).Where(ip => ip != settings.LocalAddress && !settings.Targets.Any(t => t.Address == ip)), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (ip, token) => {
            try {
                var result = await Client(ip, settings).Get(["1.3.6.1.2.1.1.1.0", "1.3.6.1.2.1.17.1.2.0"], token);
                if (result.Count == 2 && result[1].Data is Integer32 count && count.ToInt32() > 0) discovered.Add(new(ip));
            } catch (OperationException) { /* No SNMP bridge at this explicit address. */ }
            finally { progress.Report(Interlocked.Increment(ref completed)); }
        });
        return discovered.OrderBy(t => t.Address, StringComparer.Ordinal).Take(64 - settings.Targets.Count).ToList();
    }
    private static ISnmpData? Value(List<Variable> values, string oid) => values.FirstOrDefault(v => v.Id.ToString() == oid)?.Data;
    private static long? Counter(List<Variable> values, string oid) => Value(values, oid) is { } v && ulong.TryParse(v.ToString(), out var n) ? (long)Math.Min(n, long.MaxValue) : null;
    private static string String(List<Variable> values, string oid) => Value(values, oid) is { } v ? SnmpClient.Text(v) : "";
    private static int Last(string oid) => int.Parse(oid.Split('.')[^1]);
    private static string Admin(ISnmpData? v) => v is Integer32 i ? i.ToInt32() switch { 1 => "up", 2 => "down", _ => "unknown" } : "unknown";
    public static string StpName(int state) => state switch { 1 => "disabled", 2 => "blocking", 3 => "listening", 4 => "learning", 5 => "forwarding", 6 => "broken", _ => "" };
    private static string Oper(ISnmpData? v) => v is Integer32 i ? OperStatus(i.ToInt32()) : "unknown";
    // IF-MIB ifOperStatus. dormant (5), notPresent (6, e.g. an empty SFP cage) and
    // lowerLayerDown (7) carry no traffic: they are "no link", not missing data.
    public static string OperStatus(int value) => value switch { 1 => "up", 2 or 5 or 6 or 7 => "down", _ => "unknown" };
    public static int? PortNumber(string name) {
        var m = Regex.Match(name.Trim(), @"^(?:eth(?:ernet)?\s*)?(?:\d+/){0,2}(\d+)$|\bPort\s+(\d+)\s*$", RegexOptions.IgnoreCase);
        return m.Success ? int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : null;
    }
    private static bool Bitmap(ISnmpData data, int port) {
        if (data is not OctetString octets || port < 1) return false;
        var bytes = octets.GetRaw(); return (port - 1) / 8 < bytes.Length && (bytes[(port - 1) / 8] & (128 >> ((port - 1) % 8))) != 0;
    }
}
