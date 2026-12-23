using System.Net;
using System.Net.Sockets;
using System.Text;
using Lextm.SharpSnmpLib;
using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
using SwitchGuard.Services;
using Xunit;
using OperationException = SwitchGuard.Domain.OperationException;
namespace SwitchGuard.Tests;

// v0.4: dry run, config save, STP verdicts, vendor/IP identification, new-device alerts.
public sealed class FeatureTests {
    private static (NetworkManager, Store, ManualClock) CreateWithClock() {
        var store = new Store(Path.Combine(Path.GetTempPath(), "switchguard-tests", Guid.NewGuid().ToString("N")));
        var clock = new ManualClock();
        return (new(store, new(store), new(new(store)), clock), store, clock);
    }
    private static Port Port(NetworkManager m, string device, int number) => m.Snapshot.Devices.Single(d => d.Name == device).Ports.Single(p => p.Number == number);

    [Fact] public async Task DryRunLogsCandidateOnceAndNeverClosesAndSurvivesRestart() {
        var (m, s, c) = CreateWithClock();
        await m.Configure(m.Settings with { InactiveMinutes = 1, RequiredDownObservations = 2, AutomationEnabled = true, AutomationDryRun = true }, default);
        await m.Scan(default); c.Advance(2); await m.Scan(default); await m.Scan(default); await m.Scan(default);
        Assert.True(Port(m, "LAB-SW2", 2).Candidate); Assert.Equal("up", Port(m, "LAB-SW2", 2).Admin);
        Assert.Single(s.AuditLog(), e => e.Action == "auto-close-dryrun" && e.Port == "eth1/0/2");
        Assert.DoesNotContain(s.AuditLog(), e => e.Action == "auto-close");
        var restarted = new NetworkManager(s, new(s), new(new(s)), c);
        Assert.True(restarted.Settings.AutomationEnabled); Assert.True(restarted.Settings.AutomationDryRun);
        await restarted.Configure(restarted.Settings with { AutomationDryRun = false }, default);
        var again = new NetworkManager(s, new(s), new(new(s)), c);
        Assert.False(again.Settings.AutomationEnabled); // real automation never survives a restart
    }

    [Fact] public async Task PortChangeMarksConfigUnsavedUntilSaved() {
        var (m, s, _) = CreateWithClock(); await m.Scan(default);
        await m.Write("172.30.99.12", 510, true, default); await m.FlushSaves();
        Assert.True(m.Snapshot.Devices.Single(d => d.Name == "LAB-SW2").UnsavedChanges);
        await m.SaveConfig("172.30.99.12", default);
        var d = m.Snapshot.Devices.Single(d => d.Name == "LAB-SW2");
        Assert.False(d.UnsavedChanges); Assert.NotNull(d.LastConfigSave);
        Assert.Contains(s.AuditLog(), e => e.Action == "save-config" && e.Result == "success");
        await Assert.ThrowsAsync<OperationException>(() => m.SaveConfig("172.30.99.1", default)); // router: unsupported
    }

    [Fact] public async Task SaveAfterChangeOptionSavesAutomatically() {
        var (m, s, _) = CreateWithClock(); await m.Configure(m.Settings with { SaveConfigAfterChange = true }, default); await m.Scan(default);
        await m.Write("172.30.99.12", 510, true, default); await m.FlushSaves();
        Assert.False(m.Snapshot.Devices.Single(d => d.Name == "LAB-SW2").UnsavedChanges);
        Assert.Contains(s.AuditLog(), e => e.Action == "save-config" && e.Result == "success" && e.Reason.StartsWith("Автосохранение"));
    }

    [Fact] public async Task DemoCircuitIsReportedAsBrokenBySpanningTree() {
        var (m, _, _) = CreateWithClock(); await m.Scan(default);
        var circuit = Assert.Single(m.Snapshot.Topology.Analysis.Circuits);
        Assert.Equal("blocked", circuit.State); Assert.Contains("LAB-SW2 порт eth1/0/3", circuit.Explanation);
        Assert.Equal(6, circuit.Ports.Count);
    }

    [Fact] public void ForwardingEverywhereIsALoopAndMissingStpIsUnknown() {
        Device Sw(string ip, string name, string chassis, params (int Index, string Port, string Remote, string RemotePort, string RemoteChassis, string Stp)[] links) => new() {
            Address = ip, Name = name, ChassisId = chassis, Status = "online", Complete = true, TopologyComplete = true, Profile = "observe",
            Ports = links.Select(l => new Port { IfIndex = l.Index, Name = l.Port, IfType = 6, Admin = "up", Oper = "up", StpState = l.Stp }).ToList(),
            Neighbors = links.Select(l => new Neighbor(l.Index, l.Port, l.Remote, l.RemotePort, l.RemoteChassis, "")).ToList() };
        List<Device> Ring(string stp) => [
            Sw("10.0.0.1", "A", "02:00:00:00:00:01", (1, "1", "B", "1", "02:00:00:00:00:02", "forwarding"), (2, "2", "C", "2", "02:00:00:00:00:03", stp)),
            Sw("10.0.0.2", "B", "02:00:00:00:00:02", (1, "1", "A", "1", "02:00:00:00:00:01", "forwarding"), (2, "2", "C", "1", "02:00:00:00:00:03", "forwarding")),
            Sw("10.0.0.3", "C", "02:00:00:00:00:03", (1, "1", "B", "2", "02:00:00:00:00:02", "forwarding"), (2, "2", "A", "2", "02:00:00:00:00:01", "forwarding"))];
        var loop = TopologyBuilder.Build(Ring("forwarding"), []).Analysis;
        Assert.Equal("loop", Assert.Single(loop.Circuits).State); Assert.Contains(loop.Warnings, w => w.Contains("петля"));
        Assert.Equal("unknown", Assert.Single(TopologyBuilder.Build(Ring(""), []).Analysis.Circuits).State);
        Assert.Equal("blocked", Assert.Single(TopologyBuilder.Build(Ring("blocking"), []).Analysis.Circuits).State);
    }

    [Fact] public void VendorLookupIsOfflineAndRecognisesRandomMacs() {
        Assert.Equal("ASIX Electronics", Oui.Vendor("20:7B:D2:60:43:93"));
        Assert.Equal("Grandstream Networks", Oui.Vendor("EC-74-D7-13-1A-98"));
        Assert.Equal(Oui.RandomMac, Oui.Vendor("02:11:22:33:44:55"));
        Assert.True(Oui.Count > 30000);
    }

    [Fact] public async Task TopologyShowsVendorAndArpAddressForEndpoints() {
        var (m, _, _) = CreateWithClock(); await m.Scan(default);
        var node = m.Snapshot.Topology.Nodes.Single(n => n.Mac == "20:7B:D2:60:43:93");
        Assert.Equal("172.30.99.150", node.Ip);
        Assert.True(node.Vendor == "ASIX Electronics" || node.Kind == "computer");
        var pc = m.Snapshot.Topology.Nodes.Single(n => n.Id == "mac:38:2C:4A:78:20:10");
        Assert.Equal("172.30.99.102", pc.Ip); Assert.Contains("172.30.99.102", pc.Detail);
        Assert.DoesNotContain(m.Snapshot.Topology.Nodes, n => n.Id == "mac:EC:74:D7:13:1A:98"); // the phone itself, not a second endpoint
    }

    [Fact] public async Task NewMacOnClientPortRaisesAlertAfterBaselineOnly() {
        var (m, s, _) = CreateWithClock();
        await m.Scan(default); await m.Scan(default);
        Assert.Empty(m.Snapshot.Alerts); // existing devices form the silent baseline
        await m.Simulate("172.30.99.12", 502, true, default);
        var alert = Assert.Single(m.Snapshot.Alerts);
        Assert.Equal("eth1/0/2", alert.Port); Assert.Equal("02:11:22:33:44:55", alert.Mac); Assert.Equal(Oui.RandomMac, alert.Vendor);
        Assert.Contains(s.AuditLog(), e => e.Action == "new-device");
        await m.Scan(default); Assert.Single(m.Snapshot.Alerts); // no repeat for a known MAC
        await m.AcknowledgeAlerts(null, default); Assert.True(m.Snapshot.Alerts.Single().Acknowledged);
        var restarted = new NetworkManager(s, new(s), new(new(s)), new ManualClock());
        Assert.True(restarted.Snapshot.Alerts.Single().Acknowledged);
    }

    [Fact] public void UplinksAreNotEdgePorts() {
        var store = new Store(Path.Combine(Path.GetTempPath(), "switchguard-tests", Guid.NewGuid().ToString("N")));
        var devices = new[] { "172.30.99.11", "172.30.99.12", "172.30.99.1" }.Select(a => new DemoAdapter(store).Read(new(a), new(), default).Result).ToList();
        var sw2 = devices.Single(d => d.Name == "LAB-SW2");
        Assert.False(PortPolicy.IsEdgePort(sw2, sw2.Ports.Single(p => p.Number == 1), devices));
        Assert.False(PortPolicy.IsEdgePort(sw2, sw2.Ports.Single(p => p.Number == 3), devices));
        Assert.True(PortPolicy.IsEdgePort(sw2, sw2.Ports.Single(p => p.Number == 5), devices)); // phone + PC behind it
    }

    [Fact] public async Task AdapterReadsStpStateAndArpTable() {
        await using var a = new FakeAgent();
        AdapterTestsAccess.Populate(a);
        a.Values["1.3.6.1.2.1.17.2.15.1.3.10"] = new Integer32(2);
        a.Values["1.3.6.1.2.1.17.2.15.1.3.11"] = new Integer32(5);
        a.Values["1.3.6.1.2.1.4.22.1.2.888.172.30.99.150"] = new OctetString(new byte[] { 0x20, 0x7B, 0xD2, 0x60, 0x43, 0x93 });
        var d = await AdapterTestsAccess.Adapter(a).Read(new("172.30.99.12", "dlink1250"), new(), default);
        Assert.Equal("blocking", d.Ports.Single(p => p.Number == 2).StpState);
        Assert.Equal("forwarding", d.Ports.Single(p => p.Number == 1).StpState);
        Assert.True(d.StpAvailable);
        var arp = Assert.Single(d.Arp); Assert.Equal("172.30.99.150", arp.Ip); Assert.Equal("20:7B:D2:60:43:93", arp.Mac); Assert.Equal(888, arp.IfIndex);
        Assert.DoesNotContain(d.Warnings, w => w.Contains("17.2.15") || w.Contains("4.22"));
    }

    [Fact] public async Task AdapterWithoutStpOrArpStaysCompleteWithoutWarnings() {
        await using var a = new FakeAgent(); AdapterTestsAccess.Populate(a);
        var d = await AdapterTestsAccess.Adapter(a).Read(new("172.30.99.12", "dlink1250"), new(), default);
        Assert.True(d.Complete); Assert.False(d.StpAvailable); Assert.Empty(d.Arp); Assert.All(d.Ports, p => Assert.Equal("", p.StpState));
    }

    // A scripted Telnet CLI that behaves like the DGS-1250 (with IAC negotiation).
    private static async Task<(string Result, List<string> Received)> TelnetExchange(string password, bool confirm, string saveReply) {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port; var received = new List<string>();
        var server = Task.Run(async () => {
            using var client = await listener.AcceptTcpClientAsync(); var stream = client.GetStream();
            async Task Write(string text) { var b = Encoding.ASCII.GetBytes(text); await stream.WriteAsync(b); }
            async Task<string> ReadLine() {
                var sb = new StringBuilder(); var one = new byte[1];
                while (await stream.ReadAsync(one) == 1) {
                    if (one[0] == 255) { var opt = new byte[2]; await stream.ReadExactlyAsync(opt); continue; }
                    if (one[0] == '\n') break; if (one[0] != '\r') sb.Append((char)one[0]);
                }
                received.Add(sb.ToString()); return sb.ToString();
            }
            await stream.WriteAsync(new byte[] { 255, 251, 1, 255, 251, 3, 255, 253, 24 }); // WILL ECHO, WILL SGA, DO TTYPE
            await Write("\r\nDGS-1250-28X Gigabit Ethernet Smart Managed Switch\r\n\r\nUserName:");
            await ReadLine(); await Write("\r\nPassWord:");
            if (await ReadLine() != "secret") { await Write("\r\nLogin failed!\r\n\r\nUserName:"); await ReadLine(); return; }
            await Write("\r\n\x1b[0KLAB-SW2#");
            var cmd = await ReadLine();
            if (confirm) { await Write(cmd + "\r\n\r\nDestination filename startup-config? [y/n]: "); await ReadLine(); }
            await Write("\r\n" + saveReply + "\r\n\r\nLAB-SW2#");
            try { await ReadLine(); } catch (IOException) { }
        });
        try {
            var result = await TelnetCli.Run(IPAddress.Loopback, IPAddress.Loopback, "admin", password, new("copy running-config startup-config", confirm ? "[y/n]" : null), default, port);
            await server; return (result, received);
        } finally { listener.Stop(); }
    }

    [Fact] public async Task TelnetSaveLogsInConfirmsAndReportsDeviceReply() {
        var (result, received) = await TelnetExchange("secret", true, "Saving all configurations to NV-RAM.......... Done.");
        Assert.Contains("Done", result);
        Assert.Equal(["admin", "secret", "copy running-config startup-config", "y"], received.Take(4));
    }

    [Fact] public async Task TelnetSaveRejectsWrongPasswordAndDeviceErrors() {
        var wrong = await Assert.ThrowsAsync<OperationException>(() => TelnetExchange("bad", true, ""));
        Assert.Contains("логин", wrong.Message);
        var failed = await Assert.ThrowsAsync<OperationException>(() => TelnetExchange("secret", true, "Failed to save configuration."));
        Assert.Contains("ошибке", failed.Message);
    }
}
public static class AdapterTestsAccess {
    private const string If = "1.3.6.1.2.1.2.2.1", X = "1.3.6.1.2.1.31.1.1.1", L = "1.0.8802.1.1.2.1";
    public static void Populate(FakeAgent a) {
        a.Values["1.3.6.1.2.1.1.1.0"] = new OctetString("D-Link DGS-1250-28X"); a.Values["1.3.6.1.2.1.1.5.0"] = new OctetString("TEST-SW");
        foreach (var (index, number) in new[] { (777, 2), (888, 1) }) {
            a.Values[$"{If}.1.{index}"] = new Integer32(index); a.Values[$"{If}.2.{index}"] = new OctetString($"Ethernet 1/0/{number}");
            a.Values[$"{If}.3.{index}"] = new Integer32(6); a.Values[$"{If}.5.{index}"] = new Gauge32(1000000000);
            a.Values[$"{If}.7.{index}"] = new Integer32(1); a.Values[$"{If}.8.{index}"] = new Integer32(number == 1 ? 1 : 2);
            a.Values[$"{X}.1.{index}"] = new OctetString($"eth1/0/{number}");
        }
        a.Values["1.3.6.1.2.1.17.1.4.1.2.10"] = new Integer32(777); a.Values["1.3.6.1.2.1.17.1.4.1.2.11"] = new Integer32(888);
        a.Values["1.3.6.1.2.1.17.7.1.2.2.1.2.1.2.17.34.51.68.85"] = new Integer32(10);
        a.Values[$"{L}.3.1.0"] = new Integer32(4); a.Values[$"{L}.3.2.0"] = new OctetString(new byte[] { 2, 0x11, 0x22, 0x33, 0x44, 0x66 });
        a.Values[$"{L}.3.7.1.3.42"] = new OctetString("eth1/0/1");
    }
    public static SnmpAdapter Adapter(FakeAgent a) {
        var store = new Store(Path.Combine(Path.GetTempPath(), "switchguard-tests", Guid.NewGuid().ToString("N")));
        return new(new(store), (address, s, write) => new(IPAddress.Loopback, IPAddress.Loopback, "test", port: a.Port));
    }
}
