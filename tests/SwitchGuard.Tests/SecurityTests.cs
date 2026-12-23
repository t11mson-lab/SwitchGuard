using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
using SwitchGuard.Services;
using Xunit;
namespace SwitchGuard.Tests;

public sealed class RejectingSaveAdapter(DemoAdapter demo) : IDeviceAdapter {
    public int Saves { get; private set; }
    public Task<Device> Read(Target target,Settings settings,CancellationToken ct)=>demo.Read(target,settings,ct);
    public Task SetAdmin(Device d,Port p,bool open,Settings settings,CancellationToken ct)=>demo.SetAdmin(d,p,open,settings,ct);
    public Task<List<Target>> Discover(Settings settings,CancellationToken ct)=>Task.FromResult(new List<Target>());
    public Task<string> SaveConfig(Device d,Settings settings,CancellationToken ct) {
        Saves++;throw new OperationException("Свич отклонил логин или пароль администратора.");
    }
}
public sealed class SecurityTests {
    [Fact] public async Task RejectedLoginStopsFurtherAutomaticSavesAndSurvivesRestart() {
        var store=new Store(Path.Combine(Path.GetTempPath(),"switchguard-tests",Guid.NewGuid().ToString("N")));
        var demo=new DemoAdapter(store);var adapter=new RejectingSaveAdapter(demo);
        var manager=new NetworkManager(store,demo,new(new(store)),adapterOverride:adapter);
        await manager.Configure(manager.Settings with {SaveConfigAfterChange=true},default);
        await manager.Scan(default);
        await manager.Write("172.30.99.12",510,true,default);await manager.FlushSaves();
        Assert.True(manager.AdminLoginRejected);Assert.Equal(1,adapter.Saves);
        await manager.Write("172.30.99.12",502,false,default);await manager.FlushSaves();
        Assert.Equal(1,adapter.Saves);
        var restarted=new NetworkManager(store,demo,new(new(store)),adapterOverride:adapter);
        Assert.True(restarted.AdminLoginRejected);
        restarted.ResetAdminLogin();Assert.False(restarted.AdminLoginRejected);
    }
}
