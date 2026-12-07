using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
using SwitchGuard.Services;
using Xunit;
namespace SwitchGuard.Tests;

public sealed class InventoryProbeAdapter(DemoAdapter demo) : IDeviceAdapter {
    public bool Fail { get; set; } = true;
    public bool OmitArp { get; set; }
    public int Calls;
    public async Task<Device> Read(Target t,Settings s,CancellationToken ct) {
        var device=await demo.Read(t,s,ct);return OmitArp?device with {Arp=[]}:device;
    }
    public Task SetAdmin(Device d,Port p,bool open,Settings s,CancellationToken ct)=>demo.SetAdmin(d,p,open,s,ct);
    public Task<List<Target>> Discover(Settings s,CancellationToken ct)=>demo.Discover(s,ct);
    public Task<HostInventory?> ReadHost(string ip,Settings s,CancellationToken ct) {
        Interlocked.Increment(ref Calls);
        if(Fail)throw new OperationException("Нет ответа SNMP за 1,6 с.");
        return Task.FromResult<HostInventory?>(new(){Ip=ip,SysName="Recovered-PC",MemoryBytes=8L<<30});
    }
}
public sealed class ClientDiagnosticsTests {
    private const string Mac="38:2C:4A:78:20:10";
    private static (NetworkManager Manager,InventoryProbeAdapter Adapter,ManualClock Clock) Create() {
        var store=new Store(Path.Combine(Path.GetTempPath(),"switchguard-tests",Guid.NewGuid().ToString("N")));
        var demo=new DemoAdapter(store);var adapter=new InventoryProbeAdapter(demo);var clock=new ManualClock();
        return(new(store,demo,new(new(store)),clock,adapter),adapter,clock);
    }
    [Fact] public async Task LocalSpecsWorkWithoutSnmpEvenBeforeSwitchScan() {
        var(m,a,_)=Create();
        await m.Configure(m.Settings with {ReadHostInventory=false},default);
        var self=Assert.Single(m.Clients(),c=>c.ThisComputer);
        Assert.Equal("local",self.Inventory!.Source);Assert.True(self.Inventory.LogicalProcessors>0);
        Assert.Equal(Environment.MachineName,self.Name);Assert.True(self.Online);
        Assert.True(self.Inventory.MemoryBytes>0);Assert.NotEmpty(self.Inventory.Disks);
        await m.RetryInventory(self.Mac,default);
        Assert.Equal(0,a.Calls);Assert.Equal("local",self.Diagnostic!.Code);
    }
    [Fact] public async Task TimeoutIsNotCalledWrongPasswordAndManualRetryBypassesHourlyWait() {
        var(m,a,c)=Create();await m.Scan(default);
        var pc=m.Clients().Single(x=>x.Mac==Mac);
        Assert.Equal("unavailable",pc.Diagnostic!.Code);Assert.Contains("различить",pc.Diagnostic.Message);
        Assert.NotNull(pc.Diagnostic.NextAttempt);
        var attempts=a.Calls;c.Advance(1);await m.Scan(default);Assert.Equal(attempts,a.Calls);
        a.Fail=false;await m.RetryInventory(Mac,default);
        pc=m.Clients().Single(x=>x.Mac==Mac);
        Assert.Equal("ready",pc.Diagnostic!.Code);Assert.Equal("Recovered-PC",pc.Inventory!.SysName);
        Assert.Equal(attempts+1,a.Calls);
        await Assert.ThrowsAsync<OperationException>(()=>m.RetryInventory(Mac,default));
    }
    [Fact] public async Task RetryRejectsUnknownClientAndDisabledInventoryWithoutPackets() {
        var(m,a,_)=Create();await m.Scan(default);
        await Assert.ThrowsAsync<OperationException>(()=>m.RetryInventory("10.0.0.1",default));
        await m.Configure(m.Settings with{ReadHostInventory=false},default);var calls=a.Calls;
        await Assert.ThrowsAsync<OperationException>(()=>m.RetryInventory(Mac,default));
        Assert.Equal(calls,a.Calls);Assert.Equal("disabled",m.Clients().Single(x=>x.Mac==Mac).Diagnostic!.Code);
    }
    [Fact] public async Task MissingCurrentArpDoesNotProbeHistoricalIpAndOldInventoryIsMarkedStale() {
        var(m,a,c)=Create();a.Fail=false;await m.Scan(default);
        c.Advance(31);a.OmitArp=true;await m.Scan(default);var calls=a.Calls;
        var pc=m.Clients().Single(x=>x.Mac==Mac);
        Assert.NotNull(pc.Inventory);Assert.True(pc.Diagnostic!.Stale);Assert.Equal("no_current_ip",pc.Diagnostic.Code);
        await Assert.ThrowsAsync<OperationException>(()=>m.RetryInventory(Mac,default));Assert.Equal(calls,a.Calls);
    }
}
