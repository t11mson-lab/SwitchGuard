using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
using SwitchGuard.Services;
using Xunit;
using OperationException = SwitchGuard.Domain.OperationException;
namespace SwitchGuard.Tests;

// SNMP agent that reproduces the Q-BRIDGE behaviour observed on the stand switches.
//  "1250": varbinds applied in order; a port may be untagged in one VLAN only; the
//          untagged membership of the PVID VLAN cannot be removed; createAndGo works;
//          a multi-varbind SET that succeeded answers undoFailed anyway.
//  "1210": a port may be untagged in several VLANs; egress cannot be removed while the
//          port is untagged there; createAndGo is rejected, createAndWait works.
// Any rejected varbind discards the whole request.
public sealed class FakeQBridgeAgent : IDisposable {
    private const string Static = "1.3.6.1.2.1.17.7.1.4.3.1", Pvid = "1.3.6.1.2.1.17.7.1.4.5.1.1";
    public sealed class Vlan { public byte[] Egress = new byte[4]; public byte[] Untagged = new byte[4]; public int Row = 1; public string Name = ""; }
    public Dictionary<int, Vlan> Vlans { get; } = [];
    public Dictionary<int, int> Pvids { get; } = [];
    public Dictionary<int, int> Oper { get; } = [];
    public List<(int Vlan, string Mac, int Port)> Fdb { get; } = [];
    public int Sets { get; private set; }
    private readonly string kind;
    private readonly UdpClient udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource stop = new();
    public int Port => ((IPEndPoint)udp.Client.LocalEndPoint!).Port;

    public FakeQBridgeAgent(string kind) {
        this.kind = kind;
        for (int p = 1; p <= 10; p++) { Pvids[p] = 10; Oper[p] = 2; }
        Vlans[1] = new() { Name = "default" };
        Vlans[10] = new() { Name = "v10" };
        for (int p = 1; p <= 6; p++) { Set(Vlans[10].Egress, p, true); Set(Vlans[10].Untagged, p, true); }
        Vlans[99] = new() { Name = "mgmt" }; Set(Vlans[99].Egress, 8, true); Set(Vlans[10].Egress, 8, true); // port 8: trunk
        _ = Task.Run(Serve);
    }
    public SnmpClient Client() {
        var nic = NetworkInterface.GetAllNetworkInterfaces().Single(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback);
        return new SnmpClient(IPAddress.Loopback, IPAddress.Loopback, "test", nic.GetIPProperties().GetIPv4Properties()!.Index, Port);
    }
    public static bool Has(byte[] b, int p) => (b[(p - 1) / 8] & (128 >> ((p - 1) % 8))) != 0;
    private static void Set(byte[] b, int p, bool on) { var m = (byte)(128 >> ((p - 1) % 8)); b[(p - 1) / 8] = on ? (byte)(b[(p - 1) / 8] | m) : (byte)(b[(p - 1) / 8] & ~m); }
    public void Dispose() { stop.Cancel(); udp.Dispose(); }

    private List<Variable> Table() {
        var list = new List<Variable>();
        foreach (var (id, v) in Vlans) {
            list.Add(new(new ObjectIdentifier($"{Static}.1.{id}"), new OctetString(v.Name)));
            list.Add(new(new ObjectIdentifier($"{Static}.2.{id}"), new OctetString(v.Egress)));
            list.Add(new(new ObjectIdentifier($"{Static}.4.{id}"), new OctetString(v.Untagged)));
            list.Add(new(new ObjectIdentifier($"{Static}.5.{id}"), new Integer32(v.Row)));
        }
        foreach (var (p, vid) in Pvids) list.Add(new(new ObjectIdentifier($"{Pvid}.{p}"), new Gauge32((uint)vid)));
        foreach (var (p, state) in Oper) list.Add(new(new ObjectIdentifier($"1.3.6.1.2.1.2.2.1.8.{p}"), new Integer32(state)));
        for (int p = 1; p <= 10; p++) list.Add(new(new ObjectIdentifier($"1.3.6.1.2.1.17.1.4.1.2.{p}"), new Integer32(p)));
        foreach (var (vid, mac, p) in Fdb)
            list.Add(new(new ObjectIdentifier($"1.3.6.1.2.1.17.7.1.2.2.1.2.{vid}." + string.Join(".", mac.Split(':').Select(x => Convert.ToInt32(x, 16)))), new Integer32(p)));
        return list.OrderBy(v => v.Id.ToNumerical(), Comparer<uint[]>.Create(Compare)).ToList();
    }
    private static int Compare(uint[] a, uint[] b) { for (int i = 0; i < Math.Min(a.Length, b.Length); i++) if (a[i] != b[i]) return a[i].CompareTo(b[i]); return a.Length.CompareTo(b.Length); }

    private async Task Serve() {
        while (!stop.IsCancellationRequested) {
            UdpReceiveResult packet;
            try { packet = await udp.ReceiveAsync(stop.Token); } catch { return; }
            var request = MessageFactory.ParseMessages(packet.Buffer, new UserRegistry()).Single();
            var id = request.Pdu().RequestId.ToInt32(); var vars = request.Pdu().Variables;
            ResponseMessage reply;
            lock (this) {
                if (request.TypeCode() == SnmpType.SetRequestPdu) {
                    Sets++;
                    var (code, index) = ApplySet(vars);
                    reply = new(id, VersionCode.V2, new OctetString("test"), (ErrorCode)code, index, vars);
                } else if (request.TypeCode() == SnmpType.GetBulkRequestPdu) {
                    var table = Table(); var cursor = vars[0].Id.ToNumerical();
                    var next = table.Where(v => Compare(v.Id.ToNumerical(), cursor) > 0).Take(24).ToList();
                    if (next.Count == 0) next = [new(vars[0].Id, new EndOfMibView())];
                    reply = new(id, VersionCode.V2, new OctetString("test"), ErrorCode.NoError, 0, next);
                } else {
                    var table = Table();
                    reply = new(id, VersionCode.V2, new OctetString("test"), ErrorCode.NoError, 0,
                        vars.Select(v => table.FirstOrDefault(t => t.Id == v.Id) ?? new Variable(v.Id, new NoSuchInstance())).ToList());
                }
            }
            await udp.SendAsync(reply.ToBytes(), packet.RemoteEndPoint);
        }
    }

    private (int Code, int Index) ApplySet(IList<Variable> vars) {
        // Work on a copy; commit only if every varbind is accepted.
        var vlans = Vlans.ToDictionary(kv => kv.Key, kv => new Vlan { Egress = (byte[])kv.Value.Egress.Clone(), Untagged = (byte[])kv.Value.Untagged.Clone(), Row = kv.Value.Row, Name = kv.Value.Name });
        var pvids = new Dictionary<int, int>(Pvids);
        int reject = kind == "1250" ? 14 : 10;
        for (int i = 0; i < vars.Count; i++) {
            var parts = vars[i].Id.ToString(); var last = int.Parse(parts.Split('.')[^1]);
            if (parts.StartsWith(Pvid + ".")) { pvids[last] = (int)((Gauge32)vars[i].Data).ToUInt32(); continue; }
            if (!parts.StartsWith(Static + ".")) return (17, i + 1);
            var column = int.Parse(parts.Split('.')[^2]);
            if (column == 5) {
                var status = ((Integer32)vars[i].Data).ToInt32();
                if (status == 4 && kind == "1250" && !vlans.ContainsKey(last)) { vlans[last] = new() { Name = $"VLAN{last:0000}" }; continue; }
                if (status == 5 && !vlans.ContainsKey(last)) { vlans[last] = new() { Row = 2 }; continue; }
                if (status == 1 && vlans.TryGetValue(last, out var row)) { row.Row = 1; continue; }
                return (reject, i + 1);
            }
            if (!vlans.TryGetValue(last, out var vlan)) return (11, i + 1);
            if (column == 1) { vlan.Name = ((OctetString)vars[i].Data).ToString(); continue; }
            var bits = ((OctetString)vars[i].Data).GetRaw();
            for (int p = 1; p <= 10; p++) {
                if (column == 2 && Has(vlan.Egress, p) && !Has(bits, p) && kind == "1210" && Has(vlan.Untagged, p)) return (reject, i + 1);
                if (column == 4 && Has(vlan.Untagged, p) && !Has(bits, p) && pvids[p] == last) return (reject, i + 1);
                if (column == 4 && !Has(vlan.Untagged, p) && Has(bits, p) && kind == "1250" && vlans.Any(o => o.Key != last && Has(o.Value.Untagged, p))) return (reject, i + 1);
            }
            if (column == 2) vlan.Egress = bits; else if (column == 4) vlan.Untagged = bits; else return (17, i + 1);
        }
        Vlans.Clear(); foreach (var kv in vlans) Vlans[kv.Key] = kv.Value;
        Pvids.Clear(); foreach (var kv in pvids) Pvids[kv.Key] = kv.Value;
        return kind == "1250" && vars.Count > 1 ? (15, 0) : (0, 0);
    }
}

public sealed class VlanControlTests {
    [Theory] [InlineData("1250")] [InlineData("1210")]
    public async Task QuarantineAndReleaseWorkOnBothSwitchBehaviours(string kind) {
        using var agent = new FakeQBridgeAgent(kind);
        var control = new VlanControl(agent.Client(), agent.Client());
        await control.EnsureVlan(999, "quarantine", default);
        Assert.Equal(1, agent.Vlans[999].Row);
        await control.EnsureVlan(999, "quarantine", default); // already there: no change

        await control.MoveAccessPort(3, 10, 999, default);
        Assert.Equal(999, agent.Pvids[3]);
        Assert.True(FakeQBridgeAgent.Has(agent.Vlans[999].Untagged, 3) && FakeQBridgeAgent.Has(agent.Vlans[999].Egress, 3));
        Assert.False(FakeQBridgeAgent.Has(agent.Vlans[10].Untagged, 3) || FakeQBridgeAgent.Has(agent.Vlans[10].Egress, 3));
        Assert.True(FakeQBridgeAgent.Has(agent.Vlans[10].Untagged, 2)); // neighbours untouched

        agent.Oper[3] = 1; agent.Fdb.Add((999, "D4:01:C3:76:3F:84", 3)); agent.Fdb.Add((10, "02:00:00:00:00:02", 2));
        var seen = await control.Observe([3], 999, default);
        Assert.Equal("up", seen[3].Oper);
        Assert.Equal(["D4:01:C3:76:3F:84"], seen[3].Macs);

        await control.MoveAccessPort(3, 999, 10, default);
        Assert.Equal(10, agent.Pvids[3]);
        Assert.True(FakeQBridgeAgent.Has(agent.Vlans[10].Untagged, 3) && FakeQBridgeAgent.Has(agent.Vlans[10].Egress, 3));
        Assert.False(FakeQBridgeAgent.Has(agent.Vlans[999].Egress, 3));
    }

    [Fact] public async Task PortThatIsNotInTheExpectedVlanIsLeftAlone() {
        using var agent = new FakeQBridgeAgent("1250");
        var control = new VlanControl(agent.Client(), agent.Client());
        await control.EnsureVlan(999, "quarantine", default);
        var sets = agent.Sets;
        var error = await Assert.ThrowsAsync<OperationException>(() => control.MoveAccessPort(8, 10, 999, default)); // trunk: tagged, PVID 10 but not untagged
        Assert.Contains("не находится в VLAN 10", error.Message);
        Assert.Equal(sets, agent.Sets);
    }
}

public sealed class QuarantineManagerTests {
    private static (NetworkManager Manager, DemoAdapter Demo, Store Store) Create() {
        var store = new Store(Path.Combine(Path.GetTempPath(), "switchguard-tests", Guid.NewGuid().ToString("N")));
        var demo = new DemoAdapter(store);
        return (new NetworkManager(store, demo, new(new(store)), new ManualClock()), demo, store);
    }
    private static Port Port(NetworkManager m, int index) => m.Snapshot.Devices.Single(d => d.Address == "172.30.99.11").Ports.Single(p => p.IfIndex == index);
    private static List<DeviceAlert> Quarantine(NetworkManager m) => m.Snapshot.Alerts.Where(a => a.Kind == "quarantine").ToList();

    [Fact] public async Task ClosedPortStaysWatchedAndReportsANewConnection() {
        var (m, demo, store) = Create();
        await m.Scan(default);
        await m.Write("172.30.99.11", 101, false, default);
        var port = Port(m, 101);
        Assert.True(port.Quarantined); Assert.Equal("up", port.Admin); Assert.Equal(999, port.Pvid); Assert.Equal(10, port.QuarantineFrom);
        Assert.False(port.Candidate); Assert.Contains("карантин", port.Decision);

        await m.PollQuarantine(default);
        Assert.Empty(Quarantine(m)); // nothing plugged in

        demo.SetLink("172.30.99.11", 101, true);
        await m.PollQuarantine(default); await m.PollQuarantine(default);
        var alert = Assert.Single(Quarantine(m));
        Assert.Equal(("172.30.99.11", 101, "02:11:22:33:44:55", 999), (alert.Device, alert.IfIndex, alert.Mac, alert.Vlan));
        Assert.Contains(store.AuditLog(), e => e.Action == "quarantine-connect");
        Assert.DoesNotContain(m.Snapshot.Alerts, a => a.Kind == "new-device" && a.IfIndex == 101);

        demo.SetLink("172.30.99.11", 101, false); await m.PollQuarantine(default);
        demo.SetLink("172.30.99.11", 101, true); await m.PollQuarantine(default);
        Assert.Equal(2, Quarantine(m).Count); // a second connection is a second alert

        await m.Write("172.30.99.11", 101, true, default);
        port = Port(m, 101);
        Assert.False(port.Quarantined); Assert.Equal(10, port.Pvid);
    }

    [Fact] public async Task WhatIsPluggedInAtClosingIsNotReported() {
        var (m, demo, _) = Create();
        await m.Scan(default);
        demo.SetLink("172.30.99.11", 102, true); await m.Scan(default);
        await m.Write("172.30.99.11", 102, false, default, confirmActive: true);
        await m.PollQuarantine(default); await m.Scan(default);
        Assert.Empty(Quarantine(m));
        Assert.True(Port(m, 102).Quarantined);
    }

    [Fact] public async Task PortWithTaggedVlansIsClosedByShutdownAndVlanCannotChangeWhileClosed() {
        var (m, _, store) = Create();
        await m.Scan(default);
        await m.Write("172.30.99.12", 502, false, default); // carries tagged voice VLAN 20
        var port = m.Snapshot.Devices.Single(d => d.Address == "172.30.99.12").Ports.Single(p => p.IfIndex == 502);
        Assert.Equal("down", port.Admin); Assert.False(port.Quarantined);
        Assert.Contains(store.AuditLog(), e => e.Action == "close" && e.Result == "success" && e.Reason.Contains("отключением"));

        await m.Write("172.30.99.11", 103, false, default);
        await Assert.ThrowsAsync<OperationException>(() => m.Configure(m.Settings with { QuarantineVlan = 998 }, default));
        await Assert.ThrowsAsync<OperationException>(() => m.Write("172.30.99.11", 103, false, default));
    }

    [Fact] public async Task ShutdownModeKeepsTheOldBehaviour() {
        var (m, _, _) = Create();
        await m.Configure(m.Settings with { ClosePortMode = "shutdown" }, default);
        await m.Scan(default);
        await m.Write("172.30.99.11", 101, false, default);
        Assert.Equal("down", Port(m, 101).Admin); Assert.False(Port(m, 101).Quarantined);
        Assert.Throws<OperationException>(() => NetworkScope.ValidateSettings(new Settings { QuarantineVlan = 1 }));
        Assert.Throws<OperationException>(() => NetworkScope.ValidateSettings(new Settings { ClosePortMode = "off" }));
    }
}

public sealed class RenameTests {
    [Fact] public async Task DeviceIsRenamedOnTheDeviceAndEverywhereInTheProgram() {
        var store = new Store(Path.Combine(Path.GetTempPath(), "switchguard-tests", Guid.NewGuid().ToString("N")));
        var demo = new DemoAdapter(store);
        var m = new NetworkManager(store, demo, new(new(store)), new ManualClock());
        await m.Scan(default);
        await m.RenameDevice("172.30.99.11", "SW1-1210", default);
        Assert.Equal("SW1-1210", m.Snapshot.Devices.Single(d => d.Address == "172.30.99.11").Name);
        Assert.True(m.Snapshot.Devices.Single(d => d.Address == "172.30.99.11").UnsavedChanges);
        await m.Scan(default); // the device itself now reports the new name
        Assert.Equal("SW1-1210", m.Snapshot.Devices.Single(d => d.Address == "172.30.99.11").Name);
        Assert.Contains(m.Snapshot.Topology.Nodes, n => n.Label == "SW1-1210");
        Assert.Contains(store.AuditLog(), e => e.Action == "rename" && e.Result == "success");
        await Assert.ThrowsAsync<OperationException>(() => m.RenameDevice("172.30.99.11", "имя с пробелом", default));
        await Assert.ThrowsAsync<OperationException>(() => m.RenameDevice("172.30.99.200", "X", default));
    }
}
