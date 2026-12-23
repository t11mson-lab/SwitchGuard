using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
using SwitchGuard.Services;
using Xunit;
namespace SwitchGuard.Tests;

public sealed class RediscoveryTests {
    private static (NetworkManager Manager, Store Store, ManualClock Clock) Create(Action<Store>? seed = null) {
        var store = new Store(Path.Combine(Path.GetTempPath(), "switchguard-tests", Guid.NewGuid().ToString("N")));
        seed?.Invoke(store);
        var clock = new ManualClock();
        return (new NetworkManager(store, new DemoAdapter(store), new(new(store)), clock), store, clock);
    }

    [Fact] public async Task RescanAddsNewDevicesAndReportsMissingOnes() {
        var (manager, store, _) = Create();
        // The stand "changed": the router is not listed yet and .50 no longer exists.
        await manager.Configure(manager.Settings with { Targets = [new("172.30.99.11", "dlink1210"), new("172.30.99.12", "dlink1250"), new("172.30.99.50", "dlink1210")] }, default);
        await manager.Scan(default);

        var result = await manager.Rediscover(default);
        Assert.Equal(["172.30.99.1"], result.Added);
        var missing = Assert.Single(result.Missing);
        Assert.Equal(("172.30.99.50", "dlink1210", false), (missing.Address, missing.Profile, missing.Discovered));
        Assert.Contains(manager.Settings.Targets, t => t.Address == "172.30.99.1" && t.Profile == "observe");
        Assert.Contains(manager.Settings.Targets, t => t.Address == "172.30.99.50"); // reported, not removed
        Assert.NotNull(manager.Snapshot.Rediscovery);

        manager.RemoveDevices(["172.30.99.50"]);
        Assert.DoesNotContain(manager.Settings.Targets, t => t.Address == "172.30.99.50");
        Assert.Empty(manager.Snapshot.Rediscovery!.Missing);
        await manager.Scan(default);
        Assert.DoesNotContain(manager.Snapshot.Devices, d => d.Address == "172.30.99.50");
        Assert.Contains(store.AuditLog(), e => e.Action == "remove-device" && e.Device == "172.30.99.50");
        Assert.Contains(store.AuditLog(), e => e.Action == "rediscovery");

        manager.DismissRediscovery();
        Assert.Null(manager.Snapshot.Rediscovery);
        Assert.Throws<OperationException>(() => manager.RemoveDevices(["172.30.99.50"]));
    }

    [Fact] public async Task OnlyDiscoveredObserveDevicesAreForgotten() {
        var start = new ManualClock().GetUtcNow();
        var (manager, store, clock) = Create(s => s.Save("discovered:demo", new Dictionary<string, DateTimeOffset> { ["172.30.99.60"] = start, ["172.30.99.62"] = start }));
        await manager.Configure(manager.Settings with { Targets = [.. manager.Settings.Targets, new("172.30.99.60"), new("172.30.99.61"), new("172.30.99.62", "dlink1210")] }, default);
        await manager.Scan(default);
        Assert.Contains(manager.Settings.Targets, t => t.Address == "172.30.99.60");

        clock.Advance(23 * 60);
        await manager.Scan(default);
        Assert.Contains(manager.Settings.Targets, t => t.Address == "172.30.99.60");

        clock.Advance(2 * 60);
        await manager.Scan(default);
        var addresses = manager.Settings.Targets.Select(t => t.Address).ToList();
        Assert.DoesNotContain("172.30.99.60", addresses); // found by discovery, observe, silent for 25 h
        Assert.Contains("172.30.99.61", addresses);        // listed by hand
        Assert.Contains("172.30.99.62", addresses);        // profile assigned by the user
        Assert.Contains("172.30.99.11", addresses);        // answers
        Assert.Contains(store.AuditLog(), e => e.Action == "remove-device" && e.Device == "172.30.99.60");

        // The removal survives a restart.
        var restarted = new NetworkManager(store, new DemoAdapter(store), new(new(store)), clock);
        Assert.DoesNotContain(restarted.Settings.Targets, t => t.Address == "172.30.99.60");
    }

    [Fact] public async Task ForgettingCanBeTurnedOff() {
        var start = new ManualClock().GetUtcNow();
        var (manager, _, clock) = Create(s => s.Save("discovered:demo", new Dictionary<string, DateTimeOffset> { ["172.30.99.60"] = start }));
        await manager.Configure(manager.Settings with { ForgetDiscoveredHours = 0, Targets = [.. manager.Settings.Targets, new("172.30.99.60")] }, default);
        clock.Advance(100 * 60);
        await manager.Scan(default);
        Assert.Contains(manager.Settings.Targets, t => t.Address == "172.30.99.60");
        Assert.Throws<OperationException>(() => NetworkScope.ValidateSettings(new Settings { ForgetDiscoveredHours = -1 }));
    }
}

public sealed class WideScopeTests {
    [Fact] public void Slash22StandIsAccepted() {
        Assert.Equal(22, NetworkScope.ParseCidr("10.10.0.0/22").Prefix);
        Assert.Equal("10.10.3.254", NetworkScope.TargetAddress("10.10.3.254", "10.10.0.0/22").ToString());
        Assert.Throws<OperationException>(() => NetworkScope.TargetAddress("10.10.3.255", "10.10.0.0/22")); // broadcast
        Assert.Throws<OperationException>(() => NetworkScope.TargetAddress("10.10.4.1", "10.10.0.0/22"));
        Assert.Equal(1022, NetworkScope.Hosts("10.10.0.0/22").Count());
    }
}

public sealed class OperStatusTests {
    [Theory] [InlineData(1, "up")] [InlineData(2, "down")] [InlineData(5, "down")] [InlineData(6, "down")] [InlineData(7, "down")] [InlineData(3, "unknown")] [InlineData(4, "unknown")]
    public void EmptySfpCageIsNoLinkNotMissingData(int value, string expected) => Assert.Equal(expected, SnmpAdapter.OperStatus(value));
}

public sealed class FastPortCommandTests {
    // Counts full reads and holds config saves until released.
    private sealed class CountingAdapter(DemoAdapter demo) : IDeviceAdapter {
        public int Reads;
        public TaskCompletionSource SaveRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<Device> Read(Target target, Settings settings, CancellationToken ct) { Interlocked.Increment(ref Reads); return demo.Read(target, settings, ct); }
        public Task SetAdmin(Device d, Port p, bool open, Settings settings, CancellationToken ct) => demo.SetAdmin(d, p, open, settings, ct);
        public Task<(string Admin, string Oper)?> ReadPortState(Device d, int ifIndex, Settings settings, CancellationToken ct) => demo.ReadPortState(d, ifIndex, settings, ct);
        public Task<List<Target>> Discover(Settings settings, CancellationToken ct) => demo.Discover(settings, ct);
        public async Task<string> SaveConfig(Device d, Settings settings, CancellationToken ct) { await SaveRelease.Task.WaitAsync(ct); return ""; }
    }

    [Fact] public async Task ManualCommandUsesOnePortReadAndDoesNotWaitForTheSave() {
        var store = new Store(Path.Combine(Path.GetTempPath(), "switchguard-tests", Guid.NewGuid().ToString("N")));
        var demo = new DemoAdapter(store); var adapter = new CountingAdapter(demo);
        var manager = new NetworkManager(store, demo, new(new(store)), adapterOverride: adapter);
        await manager.Configure(manager.Settings with { SaveConfigAfterChange = true }, default);
        await manager.Scan(default);
        var readsAfterScan = adapter.Reads;

        await manager.Write("172.30.99.12", 510, true, default); // returns although the save is still blocked
        Assert.Equal(readsAfterScan, adapter.Reads);              // no full re-read of the switch
        Assert.Equal("up", manager.Snapshot.Devices.Single(d => d.Address == "172.30.99.12").Ports.Single(p => p.IfIndex == 510).Admin);
        Assert.True(manager.Snapshot.Devices.Single(d => d.Address == "172.30.99.12").UnsavedChanges);

        await manager.Write("172.30.99.12", 510, false, default, confirmActive: true);
        adapter.SaveRelease.SetResult();
        await manager.FlushSaves();
        Assert.False(manager.Snapshot.Devices.Single(d => d.Address == "172.30.99.12").UnsavedChanges);
        Assert.Equal(1, store.AuditLog().Count(e => e.Action == "save-config" && e.Result == "success")); // two changes, one save
    }
}
