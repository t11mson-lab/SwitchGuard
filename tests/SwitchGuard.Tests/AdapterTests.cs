using System.Net;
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

public sealed class FakeAgent : IAsyncDisposable {
    private readonly UdpClient udp = new(new IPEndPoint(IPAddress.Loopback,0));
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task task;
    public Dictionary<string,ISnmpData> Values { get; } = [];
    public int Port => ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    public bool RejectWrite { get; set; }
    public FakeAgent() { task=Run(); }
    private async Task Run() {
        try {
            while(!cancellation.IsCancellationRequested) {
                var packet=await udp.ReceiveAsync(cancellation.Token);
                var request=MessageFactory.ParseMessages(packet.Buffer,new UserRegistry()).Single();
                var error=ErrorCode.NoError;
                IList<Variable> result=[];
                if(request.TypeCode()==SnmpType.SetRequestPdu) {
                    if(RejectWrite)error=ErrorCode.ReadOnly;
                    else foreach(var v in request.Pdu().Variables)Values[v.Id.ToString()]=v.Data;
                    result=request.Pdu().Variables;
                } else if(request.TypeCode()==SnmpType.GetBulkRequestPdu) {
                    var cursor=request.Pdu().Variables[0].Id.ToString();
                    result=Values.OrderBy(kv=>kv.Key,Comparer<string>.Create(Compare)).Where(kv=>Compare(kv.Key,cursor)>0).Take(24).Select(kv=>new Variable(new ObjectIdentifier(kv.Key),kv.Value)).ToList();
                    if(result.Count==0)result=[new(new ObjectIdentifier(cursor),new EndOfMibView())];
                } else result=request.Pdu().Variables.Select(v=>new Variable(v.Id,Values.GetValueOrDefault(v.Id.ToString())??new NoSuchObject())).ToList();
                var response=new ResponseMessage(request.Pdu().RequestId.ToInt32(),VersionCode.V2,request.Community(),error,0,result);
                await udp.SendAsync(response.ToBytes(),packet.RemoteEndPoint,cancellation.Token);
            }
        } catch(OperationCanceledException) when(cancellation.IsCancellationRequested) { }
    }
    private static int Compare(string a,string b) {
        var aa=a.Split('.').Select(uint.Parse).ToArray();var bb=b.Split('.').Select(uint.Parse).ToArray();
        for(int i=0;i<Math.Min(aa.Length,bb.Length);i++)if(aa[i]!=bb[i])return aa[i].CompareTo(bb[i]);return aa.Length.CompareTo(bb.Length);
    }
    public async ValueTask DisposeAsync(){cancellation.Cancel();await task;udp.Dispose();cancellation.Dispose();}
}
public sealed class AdapterTests {
    private const string If="1.3.6.1.2.1.2.2.1";
    private const string X="1.3.6.1.2.1.31.1.1.1";
    private const string L="1.0.8802.1.1.2.1";
    private static void Populate(FakeAgent a) {
        a.Values["1.3.6.1.2.1.1.1.0"]=new OctetString("D-Link DGS-1250-28X");a.Values["1.3.6.1.2.1.1.5.0"]=new OctetString("TEST-SW");
        foreach(var (index,number) in new[]{(777,2),(888,1)}) {
            a.Values[$"{If}.1.{index}"]=new Integer32(index);a.Values[$"{If}.2.{index}"]=new OctetString($"Ethernet 1/0/{number}");
            a.Values[$"{If}.3.{index}"]=new Integer32(6);a.Values[$"{If}.5.{index}"]=new Gauge32(1000000000);
            a.Values[$"{If}.7.{index}"]=new Integer32(1);a.Values[$"{If}.8.{index}"]=new Integer32(number==1?1:2);
            a.Values[$"{X}.1.{index}"]=new OctetString($"eth1/0/{number}");a.Values[$"{X}.15.{index}"]=new Gauge32(1000);
        }
        a.Values["1.3.6.1.2.1.17.1.4.1.2.10"]=new Integer32(777);a.Values["1.3.6.1.2.1.17.1.4.1.2.11"]=new Integer32(888);
        a.Values["1.3.6.1.2.1.17.7.1.4.5.1.1.10"]=new Integer32(10);a.Values["1.3.6.1.2.1.17.7.1.4.5.1.1.11"]=new Integer32(99);
        a.Values["1.3.6.1.2.1.17.7.1.4.2.1.3.0.20"]=new Integer32(900); // FDB ID is not VLAN ID.
        a.Values["1.3.6.1.2.1.17.7.1.4.2.1.4.0.20"]=new OctetString(new byte[]{0,0x60});
        a.Values["1.3.6.1.2.1.17.7.1.4.2.1.5.0.20"]=new OctetString(new byte[]{0,0});
        a.Values["1.3.6.1.2.1.17.7.1.2.2.1.2.900.2.17.34.51.68.85"]=new Integer32(10);
        a.Values[$"{L}.3.1.0"]=new Integer32(4);a.Values[$"{L}.3.2.0"]=new OctetString(new byte[]{0x02,0x11,0x22,0x33,0x44,0x66});
        a.Values[$"{L}.3.7.1.3.42"]=new OctetString("eth1/0/1");a.Values[$"{L}.3.7.1.4.42"]=new OctetString("Ethernet 1/0/1");
        a.Values[$"{L}.4.1.1.5.0.42.1"]=new OctetString(new byte[]{0x02,0x11,0x22,0x33,0x44,0x77});
        a.Values[$"{L}.4.1.1.7.0.42.1"]=new OctetString("8");a.Values[$"{L}.4.1.1.9.0.42.1"]=new OctetString("PEER-SW");a.Values[$"{L}.4.1.1.10.0.42.1"]=new OctetString("D-Link peer");
    }
    private static SnmpAdapter Adapter(FakeAgent a) {
        var store=new Store(Path.Combine(Path.GetTempPath(),"switchguard-tests",Guid.NewGuid().ToString("N")));
        return new(new(store),(address,s,write)=>new(IPAddress.Loopback,IPAddress.Loopback,"test",port:a.Port));
    }
    [Fact] public async Task MapsIndependentIfIndexBridgePortLldpPortAndFdbIdCorrectly() {
        await using var a=new FakeAgent();Populate(a);var adapter=Adapter(a);
        var d=await adapter.Read(new("172.30.99.12","dlink1250"),new(),default);
        Assert.True(d.Complete);Assert.True(d.TopologyComplete);
        var client=d.Ports.Single(p=>p.Number==2);Assert.Equal(777,client.IfIndex);Assert.Equal(10,client.Pvid);Assert.Contains(20,client.TaggedVlans);
        var mac=Assert.Single(client.Macs);Assert.Equal("02:11:22:33:44:55",mac.Address);Assert.Equal(20,mac.Vlan);
        var neighbor=Assert.Single(d.Neighbors);Assert.Equal(888,neighbor.LocalIfIndex);Assert.Equal("PEER-SW",neighbor.RemoteName);Assert.Equal("8",neighbor.RemotePort);
        await adapter.SetAdmin(d,client,false,new Settings{NetworkWritesEnabled=true},default);
        var verified=await adapter.Read(new("172.30.99.12","dlink1250"),new(),default);Assert.Equal("down",verified.Ports.Single(p=>p.Number==2).Admin);
    }
    [Fact] public async Task GrandstreamBinaryMacPortIdIsReadableAndRetainsPhoneIdentity() {
        await using var a=new FakeAgent();Populate(a);
        a.Values[$"{L}.4.1.1.5.0.42.1"]=new OctetString(new byte[]{1,0,0,0,0});
        a.Values[$"{L}.4.1.1.6.0.42.1"]=new Integer32(3);
        a.Values[$"{L}.4.1.1.7.0.42.1"]=new OctetString(new byte[]{0xEC,0x74,0xD7,0x13,0x1A,0x98});
        a.Values[$"{L}.4.1.1.8.0.42.1"]=new OctetString("eth0");
        a.Values[$"{L}.4.1.1.9.0.42.1"]=new OctetString("GXP1620");
        a.Values[$"{L}.4.1.1.12.0.42.1"]=new OctetString(new byte[]{0x24,0});
        var d=await Adapter(a).Read(new("172.30.99.12","dlink1250"),new(),default);
        var n=Assert.Single(d.Neighbors);Assert.Equal("eth0",n.RemotePort);
        Assert.Equal("EC:74:D7:13:1A:98",n.RemotePortMac);Assert.Equal("phone",n.RemoteKind);
    }
    [Fact] public async Task AgentWriteRefusalIsReturnedAsOperationFailure() {
        await using var a=new FakeAgent();Populate(a);a.RejectWrite=true;var adapter=Adapter(a);
        var d=await adapter.Read(new("172.30.99.12","dlink1250"),new(),default);
        await Assert.ThrowsAsync<OperationException>(()=>adapter.SetAdmin(d,d.Ports.Single(p=>p.Number==2),false,new Settings{NetworkWritesEnabled=true},default));
        Assert.Equal(1,((Integer32)a.Values[$"{If}.7.777"]).ToInt32());
    }
    [Fact] public async Task AbsentLldpSupportBlocksAutomationEvenIfEmptyWalkSucceeds() {
        await using var a=new FakeAgent();Populate(a);
        foreach(var key in a.Values.Keys.Where(k=>k.StartsWith(L)).ToList())a.Values.Remove(key);
        var d=await Adapter(a).Read(new("172.30.99.12","dlink1250"),new(),default);Assert.True(d.Complete);Assert.False(d.TopologyComplete);
    }
}
