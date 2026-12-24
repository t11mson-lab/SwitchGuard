using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
using SwitchGuard.Services;
using Xunit;
namespace SwitchGuard.Tests;

public sealed class ManualClock : TimeProvider {
    private DateTimeOffset now = new(2026,12,4,10,0,0,TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(int minutes) => now=now.AddMinutes(minutes);
    public void AdvanceSeconds(int seconds) => now=now.AddSeconds(seconds);
}
public sealed class ManagerTests {
    private static (NetworkManager Manager, Store Store, ManualClock Clock) Create() {
        var store = new Store(Path.Combine(Path.GetTempPath(),"switchguard-tests",Guid.NewGuid().ToString("N")));
        var clock = new ManualClock();
        return (new(store,new(store),new(new(store)),clock),store,clock);
    }
    private static Port Port(NetworkManager m,int number)=>m.Snapshot.Devices.Single(d=>d.Name=="LAB-SW2").Ports.Single(p=>p.Number==number);
    [Fact] public async Task PreviewThenAutomationActuallyChangesOnlyEligiblePorts() {
        var (m,s,c)=Create();
        await m.Configure(m.Settings with {InactiveMinutes=1,RequiredDownObservations=2},default);
        await m.Scan(default);c.Advance(2);await m.Scan(default);
        Assert.True(Port(m,2).Candidate);Assert.Equal("up",Port(m,2).Admin);
        await m.Configure(m.Settings with {AutomationEnabled=true,AutomationDryRun=false},default);await m.Scan(default);
        Assert.Equal("down",Port(m,2).Admin);Assert.Equal("up",Port(m,1).Admin);Assert.Equal("up",Port(m,5).Admin);Assert.Equal("up",Port(m,23).Admin);
        Assert.Contains(s.AuditLog(),e=>e.Action=="auto-close"&&e.Result=="success");
    }
    [Fact] public async Task ManualOpeningSurvivesGraceAndRestart() {
        var (m,s,c)=Create();await m.Scan(default);await m.Write("172.30.99.12",510,true,default);
        Assert.Equal("up",Port(m,10).Admin);Assert.True(Port(m,10).ManualUntil>c.GetUtcNow());
        var restarted=new NetworkManager(s,new(s),new(new(s)),c);await restarted.Scan(default);
        Assert.Equal(0,Port(restarted,10).DownObservations-1);Assert.NotNull(Port(restarted,10).ManualUntil);
        Assert.False(restarted.Settings.AutomationEnabled);Assert.False(restarted.Settings.NetworkWritesEnabled);
    }
    [Fact] public async Task LossOfSwitchDoesNotTurnIntoAutomaticShutdown() {
        var (m,_,c)=Create();await m.Configure(m.Settings with {InactiveMinutes=1,RequiredDownObservations=2},default);
        await m.Scan(default);c.Advance(2);await m.Scan(default);Assert.True(Port(m,2).Candidate);
        await m.Simulate("172.30.99.12",null,false,default);
        Assert.False(Port(m,2).Candidate);Assert.Equal(0,Port(m,2).DownObservations);
        await m.Simulate("172.30.99.12",null,true,default);Assert.False(Port(m,2).Candidate);Assert.Equal(1,Port(m,2).DownObservations);
    }
    [Fact] public async Task CableConnectedBeforeCommandPreventsAutomaticClosing() {
        var (m,_,c)=Create();await m.Configure(m.Settings with {InactiveMinutes=1,RequiredDownObservations=2},default);
        await m.Scan(default);c.Advance(2);await m.Scan(default);Assert.True(Port(m,2).Candidate);
        await m.Configure(m.Settings with {AutomationEnabled=true,AutomationDryRun=false},default);
        await m.Simulate("172.30.99.12",502,true,default);
        Assert.Equal("up",Port(m,2).Admin);Assert.Equal("up",Port(m,2).Oper);Assert.False(Port(m,2).Candidate);
    }
    [Fact] public async Task ProtectedPortCannotBeClosedByDirectCall() {
        var (m,s,_)=Create();await m.Scan(default);
        await Assert.ThrowsAsync<OperationException>(()=>m.Write("172.30.99.12",501,false,default));
        Assert.Equal("up",Port(m,1).Admin);Assert.Equal("online",m.Snapshot.Devices.Single(d=>d.Name=="LAB-SW2").Status);
        Assert.Contains(s.AuditLog(),e=>e.Action=="close"&&e.Result=="failed");
    }
    [Fact] public async Task UnknownNewProfileNeverReceivesWriteCommands() {
        var (m,_,_)=Create();await m.Configure(m.Settings with {Targets=[new("172.30.99.12","observe")]},default);await m.Scan(default);
        Assert.All(m.Snapshot.Devices.Single().Ports,p=>Assert.True(p.Protected));
        await Assert.ThrowsAsync<OperationException>(()=>m.Write("172.30.99.12",510,true,default));
    }
    [Fact] public async Task ManualExclusionPersistsAndStopsCandidates() {
        var (m,s,c)=Create();await m.Configure(m.Settings with {InactiveMinutes=1,RequiredDownObservations=2},default);await m.Scan(default);
        await m.Exclude("172.30.99.12",502,true,default);c.Advance(2);await m.Scan(default);
        Assert.False(Port(m,2).Candidate);Assert.True(Port(m,2).Protected);
        var restarted=new NetworkManager(s,new(s),new(new(s)),c);await restarted.Scan(default);Assert.Equal("Исключён вручную",Port(restarted,2).ProtectionReason);
    }
    [Fact] public async Task AutomaticallyBuildsLinksWithoutDuplicatingReciprocalLldp() {
        var (m,_,_)=Create();await m.Scan(default);var topology=m.Snapshot.Topology;
        Assert.Single(topology.Edges,e=>e.Source=="172.30.99.11"&&e.Target=="172.30.99.12"||e.Source=="172.30.99.12"&&e.Target=="172.30.99.11");
        Assert.Contains(topology.Edges,e=>e.SourcePort=="sfp1"||e.TargetPort=="sfp1");
        Assert.All(topology.Edges.Where(e=>e.Target.StartsWith("mac:")),e=>Assert.False(e.Confirmed));
    }
    [Fact] public async Task LongUnobservedGapResetsIdleInsteadOfClosingPortsAfterResume() {
        var (m,_,c)=Create();await m.Configure(m.Settings with {InactiveMinutes=1,RequiredDownObservations=2},default);
        await m.Scan(default);c.Advance(2);await m.Scan(default);Assert.True(Port(m,2).Candidate);
        c.Advance(60);await m.Configure(m.Settings with {AutomationEnabled=true,AutomationDryRun=false},default);await m.Scan(default);
        Assert.Equal("up",Port(m,2).Admin);Assert.False(Port(m,2).Candidate);Assert.Equal(1,Port(m,2).DownObservations);
    }
    [Fact] public void CredentialsAreSeparateFromSettingsAndPrivateOnLinux() {
        var (_,s,_)=Create();var credentials=new CredentialStore(s);credentials.Save(new("read-test","write-test"));
        Assert.Equal("read-test",credentials.Read().ReadCommunity);
        if(!OperatingSystem.IsWindows())Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(Path.Combine(s.DirectoryPath,"secrets.json")));
    }
    [Fact] public void UpdatingReadCommunityDoesNotEraseWriteCommunity() {
        var (_,s,_)=Create();var credentials=new CredentialStore(s);
        credentials.Save(new("read-before","write-before",HostCommunity:"host-only"));
        credentials.Update(new(ReadCommunity:"read-after"));
        Assert.Equal("read-after",credentials.Read().ReadCommunity);
        Assert.Equal("write-before",credentials.Read().WriteCommunity);
        Assert.Equal("host-only",credentials.Read().HostCommunity);
    }
    [Fact] public async Task MissingWriteCommunityIsAnErrorNotSuccessfulAccessTest() {
        var (_,s,_)=Create();var adapter=new SnmpAdapter(new(s));
        var error=await Assert.ThrowsAsync<OperationException>(()=>adapter.TestAccess("172.30.99.11",true,new(),default));
        Assert.Contains("Read-Write",error.Message);
    }
}
