using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
using Xunit;
using OperationException = SwitchGuard.Domain.OperationException;
namespace SwitchGuard.Tests;

// SNMP agent that answers like the lab switches did on 24.12.2026: a test on a linked port
// drops the link, so the start SET and the next requests get no reply.
public sealed class FakeCableAgent : IDisposable {
    public const string T1210 = "1.3.6.1.4.1.171.10.76.35.1.35.1.1", Start1250 = "1.3.6.1.4.1.171.11.165.1000.58.1.1.1.1", T1250 = "1.3.6.1.4.1.171.11.165.1000.58.1.2.1";
    public readonly Dictionary<string, int> Values = [];
    // Port → result the switch reports after a test: pair codes, lengths, link.
    public readonly Dictionary<int, (int[] Codes, int[] Lengths, bool Link)> Cables = [];
    private readonly bool is1250;
    private DateTimeOffset silentUntil;
    private readonly UdpClient udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource stop = new();
    public FakeCableAgent(bool is1250) {
        this.is1250 = is1250;
        for (int p = 1; p <= 10; p++) {
            if (is1250) { for (int c = 1; c <= 4; c++) Values[$"{T1250}.{c}.{p}"] = 0; for (int c = 5; c <= 8; c++) Values[$"{T1250}.{c}.{p}"] = -1; Values[$"{T1250}.9.{p}"] = 0; Values[$"{Start1250}.{p}"] = 1; Values[$"1.3.6.1.2.1.2.2.1.8.{p}"] = 2; }
            else { Values[$"{T1210}.3.{p}"] = 0; for (int c = 4; c <= 7; c++) Values[$"{T1210}.{c}.{p}"] = 7; for (int c = 8; c <= 11; c++) Values[$"{T1210}.{c}.{p}"] = 0; Values[$"{T1210}.12.{p}"] = 3; Values[$"{T1210}.13.{p}"] = 1; }
        }
        _ = Task.Run(Serve);
    }
    public SnmpClient Client() {
        var nic = NetworkInterface.GetAllNetworkInterfaces().Single(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback);
        return new(IPAddress.Loopback, IPAddress.Loopback, "test", nic.GetIPProperties().GetIPv4Properties()!.Index, ((IPEndPoint)udp.Client.LocalEndPoint!).Port);
    }
    public void Dispose() { stop.Cancel(); udp.Dispose(); }
    private bool Test(int port) {
        var (codes, lengths, link) = Cables.GetValueOrDefault(port, ([9, 9, 9, 9], [0, 0, 0, 0], false));
        if (is1250) {
            for (int i = 0; i < 4; i++) { Values[$"{T1250}.{i + 1}.{port}"] = codes[i]; Values[$"{T1250}.{i + 5}.{port}"] = codes[i] == 9 ? -1 : lengths[i]; }
            Values[$"{T1250}.9.{port}"] = 2; Values[$"1.3.6.1.2.1.2.2.1.8.{port}"] = link ? 1 : 2;
        } else {
            for (int i = 0; i < 4; i++) { Values[$"{T1210}.{i + 4}.{port}"] = codes[i]; Values[$"{T1210}.{i + 8}.{port}"] = lengths[i]; }
            Values[$"{T1210}.3.{port}"] = link ? 1 : 0; Values[$"{T1210}.13.{port}"] = 3;
        }
        return link;
    }
    private async Task Serve() {
        while (!stop.IsCancellationRequested) {
            UdpReceiveResult packet;
            try { packet = await udp.ReceiveAsync(stop.Token); } catch { return; }
            var request = MessageFactory.ParseMessages(packet.Buffer, new UserRegistry()).Single();
            var vars = request.Pdu().Variables; bool silent;
            List<Variable> answer;
            lock (Values) {
                silent = DateTimeOffset.UtcNow < silentUntil;
                if (request.TypeCode() == SnmpType.SetRequestPdu) {
                    foreach (var v in vars) {
                        var oid = v.Id.ToString(); var port = int.Parse(oid.Split('.')[^1]); var value = SnmpClient.Int(v.Data);
                        bool linkDrop = false;
                        if (is1250 && oid.StartsWith(Start1250 + ".") && value == 3) { for (int c = 1; c <= 4; c++) Values[$"{T1250}.{c}.{port}"] = 0; for (int c = 5; c <= 8; c++) Values[$"{T1250}.{c}.{port}"] = -1; Values[$"{T1250}.9.{port}"] = 0; }
                        else if (is1250 && oid.StartsWith(Start1250 + ".") && value == 2) linkDrop = Test(port);
                        else if (!is1250 && oid == $"{T1210}.12.{port}" && value == 1) linkDrop = Test(port);
                        if (linkDrop) { silentUntil = DateTimeOffset.UtcNow.AddSeconds(1); silent = true; }
                    }
                    answer = vars.ToList();
                } else answer = vars.Select(v => Values.TryGetValue(v.Id.ToString(), out var x) ? new Variable(v.Id, new Integer32(x)) : new Variable(v.Id, new NoSuchInstance())).ToList();
            }
            if (silent) continue;
            var reply = new ResponseMessage(request.Pdu().RequestId.ToInt32(), VersionCode.V2, new OctetString("test"), ErrorCode.NoError, 0, answer);
            await udp.SendAsync(reply.ToBytes(), packet.RemoteEndPoint);
        }
    }
}
public sealed class CableDiagnosticsTests {
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(100);
    private static Device Dgs1210 => new() { Address = "10.10.5.194", Name = "DGS-1210-10", Model = "DGS-1210-10/ME/A1", Profile = "dlink1210" };
    private static Device Dgs1250 => new() { Address = "10.10.5.195", Name = "DGS-1250-28X", Model = "DGS-1250-28X Gigabit Ethernet Smart Managed Switch", Profile = "dlink1250" };
    private static Port Copper(int n) => new() { IfIndex = n, Number = n, Name = n.ToString(), IfType = 6, SpeedMbps = 1000, Oper = "up" };

    [Fact] public async Task Dgs1210LinkedCableIsGoodEvenWhenTheStartReplyIsLost() {
        using var agent = new FakeCableAgent(false);
        agent.Cables[8] = ([0, 0, 0, 0], [0, 0, 0, 0], true);
        var result = await CableDiagnostics.Run(Dgs1210, Copper(8), agent.Client(), agent.Client(), default, step: Step);
        Assert.False(result.Fault); Assert.True(result.LinkUp);
        Assert.All(result.Pairs, p => { Assert.Equal("ok", p.Status); Assert.Null(p.LengthM); });
        Assert.Equal("Кабель исправен (на работающем линке свич длину не измеряет).", result.Summary);
    }
    [Fact] public async Task Dgs1210EmptyPortAndBrokenPair() {
        using var agent = new FakeCableAgent(false);
        var empty = await CableDiagnostics.Run(Dgs1210, Copper(1) with { Oper = "down" }, agent.Client(), agent.Client(), default, step: Step);
        Assert.False(empty.Fault); Assert.All(empty.Pairs, p => Assert.Equal("no-cable", p.Status));
        agent.Cables[3] = ([0, 1, 0, 0], [12, 7, 12, 12], false);
        var broken = await CableDiagnostics.Run(Dgs1210, Copper(3) with { Oper = "down" }, agent.Client(), agent.Client(), default, step: Step);
        Assert.True(broken.Fault); Assert.Contains("пара 2 — обрыв на 7 м", broken.Summary);
    }
    [Fact] public async Task Dgs1250ClearsThenTestsAndUsesItsOwnCodes() {
        using var agent = new FakeCableAgent(true);
        agent.Cables[23] = ([1, 1, 1, 1], [0, 0, 0, 0], true);
        // A stale "done" result from an earlier test must not be read as the new one.
        agent.Values[$"{FakeCableAgent.T1250}.9.23"] = 2; agent.Values[$"{FakeCableAgent.T1250}.2.23"] = 2;
        var linked = await CableDiagnostics.Run(Dgs1250, Copper(23), agent.Client(), agent.Client(), default, step: Step);
        Assert.False(linked.Fault); Assert.True(linked.LinkUp); Assert.All(linked.Pairs, p => Assert.Equal("ok", p.Status));
        var empty = await CableDiagnostics.Run(Dgs1250, Copper(5) with { Oper = "down" }, agent.Client(), agent.Client(), default, step: Step);
        Assert.Equal("Кабель не подключён или на другом конце ничего нет.", empty.Summary);
    }
    [Fact] public async Task OpticalPortsAndOtherVendorsAreRefused() {
        using var agent = new FakeCableAgent(false);
        await Assert.ThrowsAsync<OperationException>(() => CableDiagnostics.Run(Dgs1210, Copper(9) with { IfType = 117 }, agent.Client(), agent.Client(), default, step: Step));
        await Assert.ThrowsAsync<OperationException>(() => CableDiagnostics.Run(Dgs1210 with { Profile = "router" }, Copper(1), agent.Client(), agent.Client(), default, step: Step));
    }
}
