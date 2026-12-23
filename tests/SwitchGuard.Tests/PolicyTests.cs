using SwitchGuard.Domain;
using SwitchGuard.Services;
using SwitchGuard.Infrastructure;
using Xunit;
namespace SwitchGuard.Tests;

public sealed class PolicyTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
    private static Device Switch(Port p) => new() { Name = "LAB-SW2", Model = "DGS-1250-28X", Profile = "dlink1250", Complete = true, TopologyComplete = true, Ports = [p] };
    private static Port Client() => new() { IfIndex = 507, Number = 7, IfType = 6, Admin = "up", Oper = "down" };
    private static PortMemory Idle() => new() { DownSince = Now.AddHours(-1), DownObservations = 5, LastObservation = Now };
    [Fact] public void OnlyRepeatedLongIdleCanBecomeCandidate() {
        var p = Client(); var d = Switch(p); var m = new PortMemory(); var s = new Settings();
        PortPolicy.Observe(p,m,Now,true); PortPolicy.Evaluate(d,p,m,s,Now); Assert.False(p.Candidate);
        PortPolicy.Observe(p,m,Now.AddMinutes(1),true); PortPolicy.Observe(p,m,Now.AddMinutes(2),true);
        PortPolicy.Evaluate(d,p,m,s,Now.AddMinutes(29)); Assert.False(p.Candidate);
        PortPolicy.Evaluate(d,p,m,s,Now.AddMinutes(31)); Assert.True(p.Candidate);
    }
    [Theory] [InlineData(1)] [InlineData(23)] [InlineData(24)] [InlineData(25)] [InlineData(28)]
    public void InfrastructurePortsNeverBecomeCandidates(int number) {
        var p = Client() with { Number = number }; PortPolicy.Evaluate(Switch(p),p,Idle(),new(),Now); Assert.True(p.Protected); Assert.False(p.Candidate);
    }
    [Fact] public void ActiveLinkAndMacEntriesPreventClosing() {
        var p = Client() with { Oper = "up" }; PortPolicy.Evaluate(Switch(p),p,Idle(),new(),Now); Assert.False(p.Candidate);
        p.Oper = "down"; p.Macs.Add(new("02:11:22:33:44:55",10)); PortPolicy.Evaluate(Switch(p),p,Idle(),new(),Now); Assert.False(p.Candidate);
    }
    [Fact] public void LldpNeighborAndManagementVlanProtectClientPort() {
        var p = Client(); var d = Switch(p) with { Neighbors = [new(p.IfIndex,"7","neighbor","1","","")] };
        PortPolicy.Evaluate(d,p,Idle(),new(),Now); Assert.True(p.Protected);
        p = Client() with { Pvid = 99 }; PortPolicy.Evaluate(Switch(p),p,Idle(),new(),Now); Assert.True(p.Protected);
    }
    [Fact] public void FailedPollResetsAccumulatedIdleHistory() {
        var p = Client(); var m = Idle(); PortPolicy.Observe(p,m,Now,false);
        Assert.Null(m.DownSince); Assert.Equal(0,m.DownObservations);
        PortPolicy.Observe(p,m,Now.AddMinutes(1),true); Assert.Equal(Now.AddMinutes(1),m.DownSince); Assert.Equal(1,m.DownObservations);
    }
    [Fact] public void MissingTopologyAndUnknownModelsCannotClosePorts() {
        var p=Client();PortPolicy.Evaluate(Switch(p) with {TopologyComplete=false},p,Idle(),new(),Now);Assert.False(p.Candidate);
        PortPolicy.Evaluate(Switch(p) with {Model="unknown"},p,Idle(),new(),Now);Assert.True(p.Protected);
        PortPolicy.Evaluate(Switch(p) with {Profile="observe"},p,Idle(),new(),Now);Assert.True(p.Protected);
    }
    [Fact] public void ManualOpenGraceBlocksOtherwiseEligiblePort() {
        var p=Client();var m=Idle();m.ManualUntil=Now.AddMinutes(15);
        PortPolicy.Evaluate(Switch(p),p,m,new(),Now);Assert.False(p.Candidate);
        PortPolicy.Evaluate(Switch(p),p,m,new(),Now.AddMinutes(16));Assert.True(p.Candidate);
    }
    [Theory] [InlineData("0.0.0.0/0")] [InlineData("10.0.0.0/8")] [InlineData("8.8.8.0/24")] [InlineData("172.30.99.12/24")] [InlineData("10.10.0.0/21")] [InlineData("10.10.1.0/22")]
    public void RejectsBroadPublicAndMisalignedScopes(string cidr) => Assert.Throws<OperationException>(()=>NetworkScope.ParseCidr(cidr));
    [Theory] [InlineData("10.117.1.1")] [InlineData("172.30.99.0")] [InlineData("172.30.99.255")] [InlineData("example.com")]
    public void DoesNotReachAddressesOutsideExplicitLab(string address) => Assert.Throws<OperationException>(()=>NetworkScope.TargetAddress(address,"172.30.99.0/24"));
    [Fact] public void ScopeContainsOnlyUsableHosts() { var hosts=NetworkScope.Hosts("172.30.99.0/30").ToList(); Assert.Equal(["172.30.99.1","172.30.99.2"],hosts); }
    [Theory] [InlineData("eth1/0/7",7)] [InlineData("7",7)] [InlineData("Port 9",9)] [InlineData("ethernet 1/0/2",2)] [InlineData("VLAN 99",null)] [InlineData("sfp1",null)]
    public void PhysicalLabelsDoNotUseIfIndexAsPortNumber(string label,int? expected)=>Assert.Equal(expected,SnmpAdapter.PortNumber(label));
    [Theory] [InlineData("ec-74-d7-13-1a-98","EC:74:D7:13:1A:98")] [InlineData("8474.d713.1a98","84:74:D7:13:1A:98")] [InlineData("FF:FF:FF:FF:FF:FF",null)] [InlineData("01:00:5E:00:00:01",null)] [InlineData("00:00:00:00:00:00",null)] [InlineData("invalid",null)] [InlineData("11223344556677",null)]
    public void NativeModuleNormalizesOnlyDeviceAddresses(string input,string? expected)=>Assert.Equal(expected,NativeMac.Parse(input));
}
