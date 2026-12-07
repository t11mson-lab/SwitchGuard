using SwitchGuard.Domain;
using SwitchGuard.Services;
using SwitchGuard.Infrastructure;
using Xunit;
namespace SwitchGuard.Tests;

public sealed class BlockingAdapter(DemoAdapter demo) : IDeviceAdapter {
    public bool BlockNextRead { get; set; }
    public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource DiscoveryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseDiscovery { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task<Device> Read(Target target, Settings settings, CancellationToken ct) {
        var result=await demo.Read(target,settings,ct);
        if(BlockNextRead){BlockNextRead=false;ReadStarted.TrySetResult();await ReleaseRead.Task;}
        return result;
    }
    public Task SetAdmin(Device d,Port p,bool open,Settings settings,CancellationToken ct)=>demo.SetAdmin(d,p,open,settings,ct);
    public async Task<List<Target>> Discover(Settings settings,CancellationToken ct){DiscoveryStarted.TrySetResult();await ReleaseDiscovery.Task;return [new("172.30.99.20")];}
}
public sealed class ConcurrencyTests {
    private static (NetworkManager Manager,BlockingAdapter Adapter) Create() {
        var store=new Store(Path.Combine(Path.GetTempPath(),"switchguard-tests",Guid.NewGuid().ToString("N")));
        var demo=new DemoAdapter(store);var adapter=new BlockingAdapter(demo);
        return (new(store,demo,new(new(store)),adapterOverride:adapter),adapter);
    }
    [Fact] public async Task SlowSubnetDiscoveryDoesNotBlockPortCommandsOrInventory() {
        var (m,a)=Create();await m.Scan(default);await m.Configure(m.Settings with{DiscoveryEnabled=true},default);
        var discovery=m.Discover(default);await a.DiscoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try {
            await m.Write("172.30.99.12",510,true,default).WaitAsync(TimeSpan.FromSeconds(2));
            await m.Scan(default).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(m.Snapshot.Discovery.Running);Assert.False(m.Snapshot.Scanning);
            Assert.Equal("up",m.Snapshot.Devices.Single(d=>d.Name=="LAB-SW2").Ports.Single(p=>p.Number==10).Admin);
        }finally{a.ReleaseDiscovery.TrySetResult();await discovery;}
    }
    [Fact] public async Task OldInventoryResponseCannotUndoAnAlreadyConfirmedCommand() {
        var(m,a)=Create();await m.Configure(m.Settings with{Targets=[new("172.30.99.12","dlink1250")]},default);await m.Scan(default);
        a.BlockNextRead=true;var polling=m.Scan(default);await a.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try {
            await m.Write("172.30.99.12",502,false,default).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("down",m.Snapshot.Devices.Single().Ports.Single(p=>p.Number==2).Admin);
        }finally{a.ReleaseRead.TrySetResult();await polling;}
        Assert.Equal("down",m.Snapshot.Devices.Single().Ports.Single(p=>p.Number==2).Admin);
    }
    [Fact] public async Task ActiveClientRequiresExplicitConfirmationAtTheServer() {
        var(m,_)=Create();await m.Scan(default);
        var error=await Assert.ThrowsAsync<OperationException>(()=>m.Write("172.30.99.12",515,false,default));
        Assert.Equal("confirmation_required",error.Code);
        await m.Write("172.30.99.12",515,false,default,confirmActive:true);
        Assert.Equal("down",m.Snapshot.Devices.Single(d=>d.Name=="LAB-SW2").Ports.Single(p=>p.Number==15).Admin);
        await m.Write("172.30.99.12",515,true,default);
        Assert.Equal("up",m.Snapshot.Devices.Single(d=>d.Name=="LAB-SW2").Ports.Single(p=>p.Number==15).Admin);
    }
    [Fact] public async Task TelephoneIsProtectedFromAutomationButCanBeClosedManually() {
        var(m,_)=Create();await m.Scan(default);var phone=m.Snapshot.Devices.Single(d=>d.Name=="LAB-SW2").Ports.Single(p=>p.Number==5);
        Assert.True(phone.Protected);Assert.True(phone.ManualAllowed);
        await m.Write("172.30.99.12",505,false,default,confirmActive:true);
        Assert.Equal("down",m.Snapshot.Devices.Single(d=>d.Name=="LAB-SW2").Ports.Single(p=>p.Number==5).Admin);
    }
    [Fact] public async Task ConfigurationChangeIsNotBlockedByDiscoveryAndDropsOldResults() {
        var(m,a)=Create();await m.Configure(m.Settings with{DiscoveryEnabled=true},default);
        var discovery=m.Discover(default);await a.DiscoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try {await m.Configure(m.Settings with{Targets=[new("172.30.99.12","observe")]},default).WaitAsync(TimeSpan.FromSeconds(2));}
        finally{a.ReleaseDiscovery.TrySetResult();await discovery;}
        Assert.DoesNotContain(m.Settings.Targets,t=>t.Address=="172.30.99.20");Assert.False(m.Snapshot.Discovery.Running);
    }
    [Fact] public async Task ConfirmedActiveCloseDoesNotAllowClosingAnUplink() {
        var(m,_)=Create();await m.Scan(default);
        await Assert.ThrowsAsync<OperationException>(()=>m.Write("172.30.99.12",501,false,default,confirmActive:true));
        Assert.Equal("up",m.Snapshot.Devices.Single(d=>d.Name=="LAB-SW2").Ports.Single(p=>p.Number==1).Admin);
    }
}
