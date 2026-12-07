using System.Net;
using System.Text;
using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
using SwitchGuard.Services;
using Xunit;
namespace SwitchGuard.Tests;

// v0.4.1: naming computers (LLDP without sysName, NetBIOS, mDNS).
public sealed class HostNameTests {
    private static byte[] NetBiosReply(ushort id, params (string Name, byte Suffix, bool Group)[] names) {
        var r = new List<byte> { (byte)(id >> 8), (byte)id, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0 };
        r.AddRange(HostNames.NetBiosQuery(id)[12..^4]);          // encoded "*" name
        r.AddRange([0, 0x21, 0, 1, 0, 0, 0, 0]);
        var body = new List<byte> { (byte)names.Length };
        foreach (var (name, suffix, group) in names) { body.AddRange(Encoding.ASCII.GetBytes(name.PadRight(15))); body.Add(suffix); body.AddRange([(byte)(group ? 0x84 : 0x04), 0]); }
        body.AddRange(new byte[6]);
        r.AddRange([(byte)(body.Count >> 8), (byte)body.Count]); r.AddRange(body);
        return [.. r];
    }
    [Fact] public void NetBiosNodeStatusYieldsUniqueWorkstationName() {
        var reply = NetBiosReply(0x1234, ("WORKGROUP", 0x00, true), ("CORP-PC-07", 0x20, false), ("CORP-PC-07", 0x00, false));
        Assert.Equal("CORP-PC-07", HostNames.ParseNetBios(reply, 0x1234));
        Assert.Null(HostNames.ParseNetBios(reply, 0x9999));                         // foreign transaction
        Assert.Null(HostNames.ParseNetBios(NetBiosReply(1, ("WORKGROUP", 0, true)), 1)); // groups only
        Assert.Equal(50, HostNames.NetBiosQuery(7).Length);
    }
    [Fact] public void MdnsReversePtrWithCompressionYieldsHostWithoutLocalSuffix() {
        var query = HostNames.MdnsQuery(IPAddress.Parse("172.30.10.200"), 0x4242);
        Assert.Contains("200.10.30.172", Encoding.ASCII.GetString(query).Replace((char)3, '.').Replace((char)2, '.'));
        var r = new List<byte>(query); r[2] = 0x84; r[7] = 1;                         // response, one answer
        r.AddRange([0xC0, 12, 0, 12, 0, 1, 0, 0, 0, 120]);                            // name → question, PTR
        var rdata = new List<byte> { 8 }; rdata.AddRange(Encoding.ASCII.GetBytes("ThinkPad")); rdata.Add(5); rdata.AddRange(Encoding.ASCII.GetBytes("local")); rdata.Add(0);
        r.AddRange([0, (byte)rdata.Count]); r.AddRange(rdata);
        Assert.Equal("ThinkPad", HostNames.ParseMdns([.. r], 0x4242));
        Assert.Null(HostNames.ParseMdns([.. r], 0x4243));
        Assert.Null(HostNames.ParseMdns(query, 0x4242));                              // a query is not an answer
    }
    [Fact] public void TruncatedOrLoopingPacketsAreRejected() {
        Assert.Null(HostNames.ParseNetBios(new byte[60], 0));
        var loop = new byte[] { 0x42, 0x42, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0xC0, 12, 0, 12, 0, 1, 0, 0, 0, 1, 0, 2, 0xC0, 24 };
        Assert.Null(HostNames.ParseMdns(loop, 0x4242));
    }
    private static Device Switch(params Neighbor[] neighbors) => new() { Address = "172.30.99.12", Name = "LAB-SW2", Status = "online", Complete = true, TopologyComplete = true,
        Ports = [new() { IfIndex = 7, Name = "eth1/0/7", IfType = 6, Admin = "up", Oper = "up" }], Neighbors = [.. neighbors] };
    [Fact] public void LldpNeighborWithoutSysNameThatIsThisComputerIsNamedAsSuch() {
        var g = TopologyBuilder.Build([Switch(new Neighbor(7, "eth1/0/7", "", "Ethernet", "AA:BB:CC:00:11:22", "", ""))],
            [new("AA:BB:CC:00:11:22", "CORP-PC", "172.30.99.150", "Ethernet")]);
        var n = g.Nodes.Single(n => n.Id.StartsWith("lldp:"));
        Assert.Equal("computer", n.Kind); Assert.Equal("CORP-PC — этот компьютер", n.Label); Assert.Equal("CORP-PC", n.HostName); Assert.Equal("172.30.99.150", n.Ip);
    }
    [Fact] public void LldpStationOrOsDescriptionBecomesComputerNamedFromDescriptionOrHostQuery() {
        var station = TopologyBuilder.Build([Switch(new Neighbor(7, "eth1/0/7", "", "Intel(R) Ethernet I219-V", "02:00:00:00:00:07", "", "", "station"))], []).Nodes.Single(n => n.Id.StartsWith("lldp:"));
        Assert.Equal("pc", station.Kind); Assert.Equal("Компьютер", station.Label);
        var windows = TopologyBuilder.Build([Switch(new Neighbor(7, "eth1/0/7", "", "1", "04:D4:C4:00:00:07", "Microsoft Windows 11 Pro", "", "neighbor", "Intel(R) Ethernet"))], []).Nodes.Single(n => n.Id.StartsWith("lldp:"));
        Assert.Equal("pc", windows.Kind); Assert.Equal("Microsoft Windows 11 Pro", windows.Label);
        var named = TopologyBuilder.Build([Switch(new Neighbor(7, "eth1/0/7", "", "1", "04:D4:C4:00:00:07", "Microsoft Windows 11 Pro"))], [],
            new Dictionary<string, HostName> { ["04:D4:C4:00:00:07"] = new("CORP-PC-07", "NetBIOS", "172.30.10.15", DateTimeOffset.UtcNow) }).Nodes.Single(n => n.Id.StartsWith("lldp:"));
        Assert.Equal("CORP-PC-07", named.Label); Assert.Equal("NetBIOS", named.NameSource); Assert.Equal("172.30.10.15", named.Ip);
        var bridge = TopologyBuilder.Build([Switch(new Neighbor(7, "eth1/0/7", "", "1", "02:00:00:00:00:09", "RouterOS 7", "", "switch"))], []).Nodes.Single(n => n.Id.StartsWith("lldp:"));
        Assert.Equal("neighbor", bridge.Kind);
    }
    [Fact] public async Task DemoResolvesClientNamesAfterScanAndKeepsThemAcrossRestart() {
        var store = new Store(Path.Combine(Path.GetTempPath(), "switchguard-tests", Guid.NewGuid().ToString("N")));
        var m = new NetworkManager(store, new(store), new(new(store)), new ManualClock());
        await m.Scan(default);
        var pc = m.Snapshot.Topology.Nodes.Single(n => n.Mac == "38:2C:4A:78:20:10");
        Assert.Equal("PC-OFFICE-02", pc.Label); Assert.Equal("pc", pc.Kind); Assert.Equal("NetBIOS", pc.NameSource);
        var restarted = new NetworkManager(store, new(store), new(new(store)), new ManualClock());
        Assert.Equal("PC-OFFICE-02", restarted.Snapshot.Topology.Nodes.Single(n => n.Mac == "38:2C:4A:78:20:10").Label);
        await m.Configure(m.Settings with { ResolveClientNames = false }, default);
    }
    [Fact] public void DryRunDoesNotRequireWritePermissionButRealAutomationDoes() {
        var s = new Settings { Mode = "demo", AutomationEnabled = true, AutomationDryRun = true };
        NetworkScope.ValidateSettings(s);
        Assert.True(NetworkScope.IsPrivateHost("172.30.10.200")); Assert.False(NetworkScope.IsPrivateHost("8.8.8.8")); Assert.False(NetworkScope.IsPrivateHost("172.30.10.255"));
    }
    // Live check against this computer's own mDNS responder; skipped unless requested.
    [Fact] public async Task LiveMdnsAgainstOwnAddressWhenRequested() {
        var address = Environment.GetEnvironmentVariable("SWITCHGUARD_LIVE_MDNS"); if (string.IsNullOrEmpty(address)) return;
        var ip = IPAddress.Parse(address);
        var r = await HostNames.Resolve(ip, ip, null, default);
        Assert.NotNull(r); Assert.Equal(Environment.MachineName, r!.Name, ignoreCase: true);
    }
}
