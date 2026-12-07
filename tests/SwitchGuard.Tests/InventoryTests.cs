using System.Text;
using Lextm.SharpSnmpLib;
using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
using SwitchGuard.Services;
using Xunit;
namespace SwitchGuard.Tests;

// v0.5: client inventory, HOST-RESOURCES-MIB, port traffic, OS hints.
public sealed class InventoryTests {
    private static (NetworkManager, Store, ManualClock) Create() {
        var store = new Store(Path.Combine(Path.GetTempPath(), "switchguard-tests", Guid.NewGuid().ToString("N")));
        var clock = new ManualClock();
        return (new(store, new(store), new(new(store)), clock), store, clock);
    }
    [Fact] public async Task ClientsCombineHistoryNameOsAndSnmpInventory() {
        var (m, s, c) = Create();
        await m.Scan(default); c.Advance(5); await m.Scan(default);
        var clients = m.Clients();
        var pc = clients.Single(x => x.Mac == "38:2C:4A:78:20:10");
        Assert.Equal("PC-OFFICE-02", pc.Name); Assert.Equal("SNMP", pc.NameSource); Assert.Equal("172.30.99.102", pc.Ip);
        Assert.Equal("Windows 11 (сборка 22631)", pc.Os); Assert.Equal("SNMP", pc.OsSource); Assert.Equal("LAB", pc.Workgroup);
        Assert.True(pc.Online); Assert.Equal("eth1/0/15", pc.Location!.Port); Assert.Equal(16L << 30, pc.Inventory!.MemoryBytes);
        Assert.Equal(2, pc.Inventory.Disks.Count); Assert.Equal(6, pc.Inventory.Processors.Count);
        Assert.True(pc.History!.LastSeen > pc.History.FirstSeen);
        var laptop = clients.Single(x => x.Mac == "20:7B:D2:60:43:93");
        Assert.Equal("ThinkPad", laptop.Name); Assert.Null(laptop.Inventory); Assert.Equal("Linux или macOS", laptop.Os);
        var restarted = new NetworkManager(s, new(s), new(new(s)), c);
        Assert.NotNull(restarted.Clients().Single(x => x.Mac == "38:2C:4A:78:20:10").Inventory);
    }
    [Fact] public async Task PortRatesAreComputedBetweenPolls() {
        var (m, _, c) = Create();
        await m.Scan(default);
        Assert.Null(m.Snapshot.Devices.Single(d => d.Name == "LAB-SW2").Ports.Single(p => p.Number == 5).InBps);
        c.Advance(1); await m.Scan(default);
        var port = m.Snapshot.Devices.Single(d => d.Name == "LAB-SW2").Ports.Single(p => p.Number == 5);
        Assert.True(port.InBps > 0); Assert.True(port.OutBps > 0); Assert.True(port.InOctets > 0);
        Assert.Null(m.Snapshot.Devices.Single(d => d.Name == "LAB-SW2").Ports.Single(p => p.Number == 4).InBps is > 0 ? (long?)1 : null);
    }
    [Fact] public async Task AdapterReadsHostResourcesMib() {
        await using var a = new FakeAgent();
        const string Hr = "1.3.6.1.2.1.25";
        a.Values["1.3.6.1.2.1.1.1.0"] = new OctetString("Linux thinkpad 7.2.15-4-omarchy #1 SMP PREEMPT x86_64");
        a.Values["1.3.6.1.2.1.1.5.0"] = new OctetString("ThinkPad");
        a.Values[Hr + ".1.1.0"] = new TimeTicks(8_640_000); a.Values[Hr + ".2.2.0"] = new Integer32(16_000_000);
        a.Values[Hr + ".1.5.0"] = new Gauge32(2); a.Values[Hr + ".1.6.0"] = new Gauge32(301);
        a.Values[Hr + ".2.3.1.2.1"] = new ObjectIdentifier(Hr + ".2.1.2"); a.Values[Hr + ".2.3.1.3.1"] = new OctetString("Physical memory");
        a.Values[Hr + ".2.3.1.4.1"] = new Integer32(1024); a.Values[Hr + ".2.3.1.5.1"] = new Integer32(16_000_000); a.Values[Hr + ".2.3.1.6.1"] = new Integer32(9_000_000);
        a.Values[Hr + ".2.3.1.2.31"] = new ObjectIdentifier(Hr + ".2.1.4"); a.Values[Hr + ".2.3.1.3.31"] = new OctetString("/");
        a.Values[Hr + ".2.3.1.4.31"] = new Integer32(4096); a.Values[Hr + ".2.3.1.5.31"] = new Integer32(122_000_000); a.Values[Hr + ".2.3.1.6.31"] = new Integer32(61_000_000);
        a.Values[Hr + ".3.2.1.2.196608"] = new ObjectIdentifier(Hr + ".3.1.3"); a.Values[Hr + ".3.2.1.3.196608"] = new OctetString("GenuineIntel: Intel(R) Core(TM) i5-8250U");
        a.Values[Hr + ".3.2.1.2.196609"] = new ObjectIdentifier(Hr + ".3.1.3"); a.Values[Hr + ".3.2.1.3.196609"] = new OctetString("GenuineIntel: Intel(R) Core(TM) i5-8250U");
        a.Values[Hr + ".3.2.1.2.1025"] = new ObjectIdentifier(Hr + ".3.1.4"); a.Values[Hr + ".3.2.1.3.1025"] = new OctetString("network interface enp0s31f6");
        a.Values[Hr + ".3.3.1.2.196608"] = new Integer32(10); a.Values[Hr + ".3.3.1.2.196609"] = new Integer32(30);
        a.Values[Hr + ".6.3.1.2.1"] = new OctetString("firefox-140.0"); a.Values[Hr + ".6.3.1.2.2"] = new OctetString("bash-5.3");
        var inv = await AdapterTestsAccess.Adapter(a).ReadHost("172.30.10.200", new(), default);
        Assert.NotNull(inv);
        Assert.Equal("ThinkPad", inv!.SysName); Assert.Equal(86_400, inv.UptimeSeconds); Assert.Equal(16_000_000L * 1024, inv.MemoryBytes);
        var disk = Assert.Single(inv.Disks); Assert.Equal("/", disk.Name); Assert.Equal(122_000_000L * 4096, disk.SizeBytes);
        Assert.Equal(2, inv.Processors.Count); Assert.Equal(20, inv.CpuLoad); Assert.Equal(2, inv.Users); Assert.Equal(301, inv.Processes);
        Assert.Equal(["bash-5.3", "firefox-140.0"], inv.Software);
    }
    [Fact] public async Task HostWithoutAgentReturnsNull() {
        await using var a = new FakeAgent();
        Assert.Null(await AdapterTestsAccess.Adapter(a).ReadHost("172.30.10.200", new(), default));
    }
    [Fact] public void NetBiosWorkgroupAndMdnsDetailsAreParsed() {
        var nb = new List<byte> { 0x12, 0x34, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0 };
        nb.AddRange(HostNames.NetBiosQuery(0x1234)[12..^4]); nb.AddRange([0, 0x21, 0, 1, 0, 0, 0, 0]);
        var body = new List<byte> { 2 };
        foreach (var (name, group) in new[] { ("CORP-PC", false), ("CORPDOMAIN", true) }) { body.AddRange(Encoding.ASCII.GetBytes(name.PadRight(15))); body.Add(0); body.AddRange([(byte)(group ? 0x84 : 4), 0]); }
        body.AddRange(new byte[6]); nb.AddRange([0, (byte)body.Count]); nb.AddRange(body);
        Assert.Equal("CORPDOMAIN", HostNames.ParseNetBiosGroup([.. nb], 0x1234));
        var q = HostNames.MdnsDetailsQuery("macbook", 0x5555);
        var r = new List<byte>(q); r[2] = 0x84; r[7] = 2;
        r.AddRange([0xC0, 12, 0, 13, 0, 1, 0, 0, 0, 120]); var hinfo = new List<byte> { 6 }; hinfo.AddRange(Encoding.ASCII.GetBytes("X86_64")); hinfo.Add(5); hinfo.AddRange(Encoding.ASCII.GetBytes("LINUX"));
        r.AddRange([0, (byte)hinfo.Count]); r.AddRange(hinfo);
        r.AddRange([0xC0, 12, 0, 16, 0, 1, 0, 0, 0, 120]); var txt = new List<byte> { 20 }; txt.AddRange(Encoding.ASCII.GetBytes("model=MacBookPro18,1"));
        r.AddRange([0, (byte)txt.Count]); r.AddRange(txt);
        Assert.Equal(("MacBookPro18,1", "LINUX · X86_64"), HostNames.ParseMdnsDetails([.. r], 0x5555));
    }
}
