using SwitchGuard.Domain;
using SwitchGuard.Services;
using Xunit;
namespace SwitchGuard.Tests;

public sealed class RealLldpTests {
    [Fact] public void RouterVlanAdvertisementsDoNotBecomeExtraPhysicalCables() {
        var router=new Device {Address="172.30.99.1",Name="LAB-GW",Profile="router",Ports=[new(){Name="sfp1",IfIndex=6,IfType=6}]};
        var sw=new Device {Address="172.30.99.11",Name="LAB-SW1",Neighbors=[
            new(9,"1/9","LAB-GW","vlan10-pc","D4:01:C3:76:3F:80",""),
            new(9,"1/9","LAB-GW","sfp1","D4:01:C3:76:3F:80",""),
            new(9,"1/9","LAB-GW","vlan99-mgmt","D4:01:C3:76:3F:80","")]};
        var graph=TopologyBuilder.Build([sw,router]);var edge=Assert.Single(graph.Edges);
        Assert.Equal("1/9",edge.SourcePort);Assert.Equal("sfp1",edge.TargetPort);
    }
    [Fact] public void PhoneMacPortIdMergesWithFdbAndKeepsDownstreamComputerUnknown() {
        var sw=new Device {Address="172.30.99.12",Name="LAB-SW2",Ports=[new(){IfIndex=20,Name="eth1/0/20",Macs=[new("EC:74:D7:13:1A:98",20),new("84:A9:38:8D:F9:0B",10)]}],
            Neighbors=[new(20,"eth1/0/20","GXP1620","eth0","","GXP1620 1.0.7.70","EC:74:D7:13:1A:98","phone")]};
        var graph=TopologyBuilder.Build([sw],[]); // no host interfaces: the result must not depend on this computer
        Assert.Single(graph.Nodes,n=>n.Kind=="phone");Assert.Single(graph.Nodes,n=>n.Kind=="endpoint");
        Assert.DoesNotContain(graph.Nodes,n=>n.Id=="mac:EC:74:D7:13:1A:98");
        Assert.Contains(graph.Edges,e=>e.TargetPort=="eth0"&&e.Confirmed);
    }
    [Fact] public void SwitchInterfaceMacIsNotDisplayedAsUnknownClient() {
        var first=new Device{Address="172.30.99.11",Name="SW1",Ports=[new(){IfIndex=8,Name="1/8",Macs=[new("04:BA:D6:DC:44:E1",99)]}]};
        var second=new Device{Address="172.30.99.12",Name="SW2",Ports=[new(){IfIndex=1,Name="eth1/0/1",MacAddress="04:BA:D6:DC:44:E1"}]};
        Assert.DoesNotContain(TopologyBuilder.Build([first,second]).Nodes,n=>n.Kind=="endpoint");
    }
    [Theory] [InlineData("1/8",8)] [InlineData("1/9",9)]
    public void Dlink1210TwoComponentPortNamesAreRecognized(string name,int expected)=>Assert.Equal(expected,SnmpAdapter.PortNumber(name));
    [Fact] public void MissingLocalAddressIdentifiesTheActualSettingsField() {
        var error=Assert.Throws<OperationException>(()=>NetworkScope.ValidateSettings(new Settings {Mode="network"}));
        Assert.Contains("локальный IPv4",error.Message);Assert.Contains("Ethernet",error.Message);
    }
}

public sealed class EndpointIdentityTests {
    [Fact] public void PhoneAdvertisingASwitchChassisIsStillASeparateTelephone() {
        var first=new Device{Address="172.30.99.11",Name="LAB-SW1",ChassisId="3C:33:32:99:36:A0"};
        var second=new Device{Address="172.30.99.12",Name="LAB-SW2",Neighbors=[new(20,"eth1/0/20","GXP1620","eth0","3C:33:32:99:36:A0","GXP1620 1.0.7.70","EC:74:D7:13:1A:98","phone")]};
        var graph=TopologyBuilder.Build([first,second],[]);
        var phone=Assert.Single(graph.Nodes,n=>n.Kind=="phone");
        Assert.Equal("EC:74:D7:13:1A:98",phone.Detail);
        Assert.Contains(graph.Edges,e=>e.Source==second.Address&&e.Target==phone.Id&&e.SourcePort=="eth1/0/20");
        Assert.DoesNotContain(graph.Edges,e=>e.Target==first.Address);
    }
    [Fact] public void OsAdapterMacIdentifiesThisComputerWithoutGuessingOtherClients() {
        var device=new Device{Address="172.30.99.1",Name="LAB-GW",Ports=[new(){IfIndex=3,Name="ether3",Macs=[new("20:7B:D2:60:43:93",99),new("02:11:22:33:44:55",99)]}]};
        var graph=TopologyBuilder.Build([device],[new("20:7B:D2:60:43:93","ThinkPad","172.30.99.150","ethernet")]);
        var computer=Assert.Single(graph.Nodes,n=>n.Kind=="computer");
        Assert.Equal("ThinkPad — этот компьютер",computer.Label);Assert.Contains("172.30.99.150",computer.Detail);
        Assert.Single(graph.Nodes,n=>n.Kind=="endpoint"&&n.Label=="Неизвестное устройство");
    }
}
