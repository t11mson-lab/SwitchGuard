using System.Collections.Concurrent;
using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
namespace SwitchGuard.Services;

// State locks protect only short in-memory/SQLite updates. Network I/O never holds
// them. Inventory, discovery and user commands run independently.
public sealed partial class NetworkManager {
    private readonly Store store;
    private readonly TimeProvider clock;
    private readonly DemoAdapter demo;
    private readonly SnmpAdapter network;
    private readonly IDeviceAdapter? adapterOverride;
    private readonly object sync = new();
    private readonly SemaphoreSlim scanGate = new(1, 1), discoveryGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> commandGates = new();
    private readonly Dictionary<string, PortMemory> memories;
    private readonly Dictionary<string, long> deviceVersions = [];
    private readonly Dictionary<string, int> pendingControls = [];
    private readonly Dictionary<string, CancellationTokenSource> activePolls = [];
    private Dictionary<string, ConfigState> configStates = [];
    private Dictionary<string, HostName> hostNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> nameAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim nameGate = new(1, 1);
    private Dictionary<string, ClientRecord> clients = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, HostInventory> inventories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> inventoryAttempts = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset clientsSaved;
    private Dictionary<string, InventoryDiagnostic> inventoryDiagnostics = new(StringComparer.OrdinalIgnoreCase);
    // Unreachable devices (or a wrong community, which SNMP v2c answers with silence) are
    // polled less and less often, so the program does not hammer them with bad credentials.
    private readonly Dictionary<string, (int Failures, DateTimeOffset Next)> backoff = [];
    private bool forcePoll;
    // Address → when discovery added it to the list. Only such devices may be forgotten automatically.
    private Dictionary<string, DateTimeOffset> discovered = [];
    public bool AdminLoginRejected { get { lock (sync) return adminLoginRejected; } }
    private bool adminLoginRejected;
    public void ResetAdminLogin() { lock (sync) { adminLoginRejected = false; store.Save("admin-login-rejected", false); } }
    public void ResetBackoff() { lock (sync) backoff.Clear(); Signal(PollRequested); }
    private Topology BuildTopology(List<Device> devices) => TopologyBuilder.Build(devices, null, hostNames);
    private long alertSequence;
    private CancellationTokenSource scopeCancellation = new();
    private long revision;
    private Snapshot current = new();
    private Settings settings;
    internal SemaphoreSlim PollRequested { get; } = new(0, 1);
    internal SemaphoreSlim DiscoveryRequested { get; } = new(0, 1);
    public Settings Settings { get { lock (sync) return settings with { Targets = settings.Targets.ToList() }; } }
    public Snapshot Snapshot { get { lock (sync) return current; } }
    public NetworkManager(Store store, DemoAdapter demo, SnmpAdapter network, TimeProvider? clock = null, IDeviceAdapter? adapterOverride = null) {
        this.store = store; this.demo = demo; this.network = network; this.clock = clock ?? TimeProvider.System; this.adapterOverride = adapterOverride;
        var stored = store.Read<Settings>("settings") ?? new();
        // Real automation and write permission never survive a restart; a dry run may.
        settings = stored with { AutomationEnabled = stored.AutomationEnabled && stored.AutomationDryRun, NetworkWritesEnabled = false };
        memories = store.Read<Dictionary<string, PortMemory>>("port-memory") ?? [];
        foreach (var m in memories.Values) Reset(m);
        var saved = store.Read<Snapshot>("snapshot:" + settings.Mode);
        current = saved is null ? new() { Mode = settings.Mode } : saved with {
            Scanning = false, Poll = new(), Discovery = new(), Commands = [],
            Devices = saved.Devices.Select(d => d with { Status = "unknown", Complete = false,
                Ports = d.Ports.Select(p => p with { Candidate = false, Admin = "unknown", Oper = "unknown", DownObservations = 0, DownSince = null, Decision = "Ожидание свежего опроса" }).ToList() }).ToList()
        };
        adminLoginRejected = store.Read<bool>("admin-login-rejected");
        LoadModeState();
        current = current with { Devices = current.Devices.Select(ApplyConfigState).ToList() };
        current = current with { Topology = BuildTopology(current.Devices) };
    }
    private void LoadModeState() {
        configStates = store.Read<Dictionary<string, ConfigState>>("config:" + settings.Mode) ?? [];
        discovered = store.Read<Dictionary<string, DateTimeOffset>>("discovered:" + settings.Mode) ?? [];
        hostNames = new(store.Read<Dictionary<string, HostName>>("hostnames:" + settings.Mode) ?? [], StringComparer.OrdinalIgnoreCase);
        nameAttempts.Clear(); inventoryAttempts.Clear();
        inventoryDiagnostics = new(store.Read<Dictionary<string, InventoryDiagnostic>>("host-diagnostics:" + settings.Mode) ?? [], StringComparer.OrdinalIgnoreCase);
        clients = new(store.Read<Dictionary<string, ClientRecord>>("clients:" + settings.Mode) ?? [], StringComparer.OrdinalIgnoreCase);
        inventories = new(store.Read<Dictionary<string, HostInventory>>("hosts:" + settings.Mode) ?? [], StringComparer.OrdinalIgnoreCase);
        current.Alerts = store.Read<List<DeviceAlert>>("alerts:" + settings.Mode) ?? [];
        alertSequence = current.Alerts.Count == 0 ? 0 : current.Alerts.Max(a => a.Id);
    }
    private Device ApplyConfigState(Device d) => configStates.TryGetValue(d.Address, out var c) ? d with { UnsavedChanges = c.Unsaved, LastConfigSave = c.LastSaved } : d with { UnsavedChanges = false, LastConfigSave = null };
    private IDeviceAdapter Adapter(Settings s) => adapterOverride ?? (s.Mode == "demo" ? demo : network);
    private static void Signal(SemaphoreSlim signal) { try { signal.Release(); } catch (SemaphoreFullException) { } }
    public void RequestRefresh() { lock (sync) forcePoll = true; Signal(PollRequested); Signal(DiscoveryRequested); }
    private static void Reset(PortMemory m) { m.DownObservations = 0; m.DownSince = null; m.LastObservation = null; }
    private PortMemory Memory(string address, int index) {
        var key = settings.Mode + ":" + address + ":" + index;
        if (!memories.TryGetValue(key, out var memory)) memories[key] = memory = new(); return memory;
    }
    private Device Evaluate(Device d) {
        var ports = d.Ports.Select(p => p with { }).ToList();
        var now = clock.GetUtcNow();
        foreach (var p in ports) { var m = Memory(d.Address, p.IfIndex); PortPolicy.Evaluate(d, p, m, settings, now, current.Devices); ApplyHealth(d, p, m, now); }
        return ApplyConfigState(d with { Ports = ports });
    }
    private void Merge(Device device, bool observation) {
        // A read that finishes after its device was removed from the list must not bring it back.
        if (!settings.Targets.Any(t => t.Address == device.Address)) return;
        var previousStatus = current.Devices.FirstOrDefault(d => d.Address == device.Address)?.Status;
        if (observation && device.Status == "online" && device.Complete) foreach (var p in device.Ports) ApplyCounters(device.Address, p, new(p.InOctets, p.OutOctets, p.InErrors, p.OutErrors, p.Oper), clock.GetUtcNow());
        if (observation) foreach (var p in device.Ports)
            PortPolicy.Observe(p, Memory(device.Address, p.IfIndex), clock.GetUtcNow(), device.Status == "online" && device.Complete, TimeSpan.FromSeconds(settings.ScanIntervalSeconds * 2));
        var list = current.Devices.Where(d => d.Address != device.Address).Append(device).OrderBy(d => d.Profile == "router" ? 1 : 0).ThenBy(d => d.Name, StringComparer.Ordinal).ToList();
        current = current with { Devices = list };
        current = current with { Devices = list.Select(Evaluate).ToList(), Topology = BuildTopology(list) };
        if (observation && device.Status == "online" && device.Complete) {
            DetectNewDevices(current.Devices.First(d => d.Address == device.Address));
            DetectQuarantineLocked(current.Devices.First(d => d.Address == device.Address));
        }
        if (observation) TrackAvailability(previousStatus, device);
        ReportIssues(current.Devices.First(d => d.Address == device.Address));
    }
    // Something plugged into a quarantined port: the switch sees its link and MAC in the
    // isolated VLAN. One alert per connection episode (link up after down); MACs that
    // appear later in the same episode fill in or extend it. Caller holds sync.
    private bool DetectQuarantineLocked(Device device) {
        var now = clock.GetUtcNow(); bool added = false;
        foreach (var port in device.Ports.Where(p => p.Quarantined)) {
            var m = Memory(device.Address, port.IfIndex);
            bool link = port.Oper == "up";
            var macs = port.Macs.Where(x => x.Vlan is null || x.Vlan == settings.QuarantineVlan).Select(x => x.Address).Distinct().ToList();
            var fresh = macs.Where(x => !m.QuarantineMacs.Contains(x)).ToList();
            if (link && !m.QuarantineLink) {
                var first = fresh.FirstOrDefault() ?? macs.FirstOrDefault() ?? "";
                m.QuarantineAlertId = Raise(device, port, first, now).Id; added = true;
                fresh.Remove(first);
            }
            foreach (var mac in fresh) {
                var open = current.Alerts.FindIndex(a => a.Id == m.QuarantineAlertId && a.Mac == "");
                if (open >= 0) {
                    current.Alerts[open] = current.Alerts[open] with { Mac = mac, Vendor = Infrastructure.Oui.Vendor(mac) };
                    Notify(NotificationKinds.Quarantine, $"🔒 Порт {port.Name} ({Where(device)}): устройство определено\nMAC {mac}{(Infrastructure.Oui.Vendor(mac) is { Length: > 0 } v ? " · " + v : "")}");
                }
                else Raise(device, port, mac, now);
                added = true;
            }
            m.QuarantineMacs = m.QuarantineMacs.Union(macs).ToList();
            m.QuarantineLink = link;
            // The episode is over when the link is down and the switch has aged the MACs out.
            if (!link && macs.Count == 0) m.QuarantineMacs = [];
        }
        if (added) { store.Save("alerts:" + settings.Mode, current.Alerts); Persist(); }
        return added;
    }
    private DeviceAlert Raise(Device device, Port port, string mac, DateTimeOffset now) {
        var vendor = mac == "" ? "" : Infrastructure.Oui.Vendor(mac);
        var alert = new DeviceAlert(++alertSequence, now, device.Address, device.Name, port.Name, port.IfIndex, mac, settings.QuarantineVlan, vendor, "") { Kind = "quarantine" };
        current.Alerts = current.Alerts.Append(alert).TakeLast(100).ToList();
        store.Audit("quarantine-connect", device.Address, port.Name, $"Подключение к закрытому порту{(mac != "" ? " · " + mac : "")}{(vendor != "" ? " · " + vendor : "")}", "warning", settings.Mode);
        Notify(NotificationKinds.Quarantine, $"🔒 Подключение к закрытому порту {port.Name}\n{Where(device)}" + (mac != "" ? $"\nMAC {mac}" + (vendor != "" ? " · " + vendor : "") : "") + $"\nПорт в карантинном VLAN {settings.QuarantineVlan}: доступа в сеть нет.");
        return alert;
    }
    // Quarantined ports are watched every few seconds with one small request per switch
    // (link state plus the MAC table of the quarantine VLAN), not with a full poll.
    public async Task PollQuarantine(CancellationToken ct) {
        Settings captured; long epoch; List<(Device Device, List<int> Ports)> work;
        lock (sync) {
            captured = settings; epoch = revision;
            work = current.Devices.Where(d => d.Status == "online" && pendingControls.GetValueOrDefault(d.Address) == 0)
                .Select(d => (d, d.Ports.Where(p => p.Quarantined).Select(p => p.IfIndex).ToList())).Where(x => x.Item2.Count > 0).ToList();
        }
        foreach (var (device, ports) in work) {
            Dictionary<int, PortObservation>? seen;
            try { seen = await Adapter(captured).ObservePorts(device, ports, captured.QuarantineVlan, captured, ct); }
            catch (OperationException) { continue; }
            if (seen is null) continue;
            lock (sync) {
                if (revision != epoch || pendingControls.GetValueOrDefault(device.Address) > 0) continue;
                if (current.Devices.FirstOrDefault(d => d.Address == device.Address) is not { } latest) continue;
                var updated = latest with { Ports = latest.Ports.Select(p => p.Quarantined && seen.TryGetValue(p.IfIndex, out var o) && o.Oper != "unknown"
                    ? p with { Oper = o.Oper, Macs = o.Macs.Select(x => new MacEntry(x, captured.QuarantineVlan)).ToList() } : p with { }).ToList() };
                Merge(updated, false);
                DetectQuarantineLocked(current.Devices.First(d => d.Address == device.Address));
            }
        }
    }
    private void RecordClient(Device device, Port port, MacEntry mac, string ip, DateTimeOffset now) {
        if (!clients.TryGetValue(mac.Address, out var c)) {
            if (clients.Count >= 4096) return;
            clients[mac.Address] = c = new() { Mac = mac.Address, FirstSeen = now };
        }
        c.LastSeen = now;
        if (ip != "" && !c.Ips.Contains(ip)) c.Ips = c.Ips.Prepend(ip).Take(8).ToList();
        var at = c.Locations.FindIndex(l => l.Device == device.Address && l.IfIndex == port.IfIndex);
        if (at >= 0) c.Locations[at] = c.Locations[at] with { LastSeen = now, Vlan = mac.Vlan ?? c.Locations[at].Vlan, Port = port.Name };
        else c.Locations = c.Locations.Append(new(device.Address, device.Name, port.Name, port.IfIndex, mac.Vlan, now, now)).TakeLast(20).ToList();
    }
    // A MAC that appears on an edge port after the port's silent baseline raises an alert.
    // Uplinks/LLDP infrastructure ports are skipped: everything behind them is visible there.
    private void DetectNewDevices(Device device) {
        var now = clock.GetUtcNow();
        var infrastructure = new HashSet<string>(current.Devices.SelectMany(d => d.Ports.Select(p => p.MacAddress).Append(d.ChassisId)).Where(m => m != ""), StringComparer.OrdinalIgnoreCase);
        var ips = current.Devices.SelectMany(d => d.Arp).GroupBy(a => a.Mac, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Ip, StringComparer.OrdinalIgnoreCase);
        bool added = false;
        foreach (var port in device.Ports) {
            if (port.Quarantined || !PortPolicy.IsEdgePort(device, port, current.Devices)) continue;
            var memory = Memory(device.Address, port.IfIndex);
            foreach (var stale in memory.KnownMacs.Where(kv => now - kv.Value > TimeSpan.FromDays(30)).Select(kv => kv.Key).ToList()) memory.KnownMacs.Remove(stale);
            foreach (var mac in port.Macs.Where(m => !infrastructure.Contains(m.Address)).DistinctBy(m => m.Address)) {
                RecordClient(device, port, mac, ips.GetValueOrDefault(mac.Address) ?? "", now);
                bool known = memory.KnownMacs.ContainsKey(mac.Address);
                if (memory.KnownMacs.Count < 256 || known) memory.KnownMacs[mac.Address] = now;
                if (known || !memory.Baselined || !settings.AlertNewDevices) continue;
                var vendor = Infrastructure.Oui.Vendor(mac.Address); var ip = ips.GetValueOrDefault(mac.Address) ?? "";
                current.Alerts = current.Alerts.Append(new DeviceAlert(++alertSequence, now, device.Address, device.Name, port.Name, port.IfIndex, mac.Address, mac.Vlan, vendor, ip)).TakeLast(100).ToList();
                store.Audit("new-device", device.Address, port.Name, $"Новое устройство {mac.Address}{(vendor != "" ? " · " + vendor : "")}{(ip != "" ? " · " + ip : "")}{(mac.Vlan is { } v ? " · VLAN " + v : "")}", "warning", settings.Mode);
                Notify(NotificationKinds.NewDevice, $"🆕 Новое устройство на порту {port.Name}\n{Where(device)}\nMAC {mac.Address}" + (vendor != "" ? " · " + vendor : "") + (ip != "" ? "\nIP " + ip : "") + (mac.Vlan is { } nv ? $"\nVLAN {nv}" : ""));
                added = true;
            }
            memory.Baselined = true;
        }
        if (added) store.Save("alerts:" + settings.Mode, current.Alerts);
        // History is informational: persist at most once a minute.
        if (now - clientsSaved > TimeSpan.FromMinutes(1)) { store.Save("clients:" + settings.Mode, clients); clientsSaved = now; }
    }
    public Task AcknowledgeAlerts(long? id, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();
        lock (sync) {
            current.Alerts = current.Alerts.Select(a => id is null || a.Id == id ? a with { Acknowledged = true } : a).ToList();
            store.Save("alerts:" + settings.Mode, current.Alerts);
        }
        return Task.CompletedTask;
    }
    public Task Configure(Settings next, CancellationToken ct) {
        ct.ThrowIfCancellationRequested(); NetworkScope.ValidateSettings(next);
        CancellationTokenSource? obsolete = null;
        lock (sync) {
            // Ports are recognised as closed by their VLAN: changing it would silently "open" them.
            if (next.QuarantineVlan != settings.QuarantineVlan && current.Devices.Any(d => d.Ports.Any(p => p.Quarantined)))
                throw new OperationException("Сначала откройте порты, закрытые в карантин: номер VLAN карантина нельзя менять, пока они закрыты.");
            bool reset = settings.Mode != next.Mode || settings.LocalAddress != next.LocalAddress || settings.DiscoveryCidr != next.DiscoveryCidr || !settings.Targets.SequenceEqual(next.Targets);
            bool wakeDiscovery = settings.DiscoveryEnabled != next.DiscoveryEnabled || reset;
            if (reset) {
                next = next with { AutomationEnabled = false, NetworkWritesEnabled = false };
                revision++; obsolete = scopeCancellation; scopeCancellation = new();
                foreach (var m in memories.Values) Reset(m);
                current = new() { Mode = next.Mode };
                Traffic.Clear(); cableTests.Clear(); reportedDown.Clear(); activeIssues.Clear();
            }
            settings = next with { Targets = next.Targets.ToList() };
            if (reset) LoadModeState();
            if (discovered.Keys.Where(a => !settings.Targets.Any(t => t.Address == a)).ToList() is { Count: > 0 } gone) {
                foreach (var a in gone) discovered.Remove(a);
                store.Save("discovered:" + settings.Mode, discovered);
            }
            current = current with { Devices = current.Devices.Select(Evaluate).ToList() };
            store.Save("settings", settings); Persist();
            store.Audit("settings", "", "", "Настройки обновлены", "success", settings.Mode);
            if (wakeDiscovery) Signal(DiscoveryRequested);
            if (reset) Signal(PollRequested);
        }
        obsolete?.Cancel();
        return Task.CompletedTask;
    }
    public async Task Scan(CancellationToken ct) {
        if (!await scanGate.WaitAsync(0, ct)) return;
        Settings captured; long epoch; CancellationToken token; DateTimeOffset started = clock.GetUtcNow(); bool forced;
        lock (sync) {
            captured = settings; epoch = revision; token = scopeCancellation.Token; forced = forcePoll; forcePoll = false;
            current = current with { Scanning = true, ScanError = null, Poll = new() { Running = true, Total = captured.Targets.Count, StartedAt = started } };
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, token);
        try {
            if (captured.Mode == "network") NetworkScope.ValidateBinding(captured);
            await Parallel.ForEachAsync(captured.Targets, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = lifetime.Token }, async (target, cancellation) => {
                using var poll = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                long version;
                lock (sync) {
                    if (revision != epoch || pendingControls.GetValueOrDefault(target.Address) > 0) { Progress(); return; }
                    if (captured.Mode == "network" && !forced && backoff.TryGetValue(target.Address, out var wait) && wait.Next > clock.GetUtcNow()) { Progress(); return; }
                    version = deviceVersions.GetValueOrDefault(target.Address); activePolls[target.Address] = poll;
                }
                Device? result = null;
                try { result = await Adapter(captured).Read(target, captured, poll.Token); lock (sync) backoff.Remove(target.Address); }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { /* A user command took priority. */ }
                catch (OperationException ex) {
                    lock (sync) {
                        var failures = backoff.GetValueOrDefault(target.Address).Failures + 1;
                        var delay = TimeSpan.FromSeconds(Math.Min(captured.ScanIntervalSeconds * Math.Pow(2, Math.Min(failures - 1, 10)), 900));
                        backoff[target.Address] = (failures, clock.GetUtcNow() + delay);
                        var message = ex.Message + (failures > 1 ? $" Следующая попытка через {Math.Ceiling(delay.TotalMinutes)} мин (или «Опросить сейчас»). Проверьте community чтения." : "");
                        var previous = current.Devices.FirstOrDefault(d => d.Address == target.Address);
                        result = previous is null ? new() { Address = target.Address, Name = target.Address, Profile = target.Profile, Status = "offline", Error = message }
                            : Unknown(previous, message) with { Status = "offline" };
                    }
                } finally {
                    lock (sync) {
                        if (activePolls.GetValueOrDefault(target.Address) == poll) activePolls.Remove(target.Address);
                        // A completed old read cannot overwrite a newer port command.
                        if (result is not null && revision == epoch && deviceVersions.GetValueOrDefault(target.Address) == version && pendingControls.GetValueOrDefault(target.Address) == 0)
                            Merge(result, true);
                        Progress();
                    }
                }
                void Progress() { if (revision == epoch) current = current with { Poll = current.Poll with { Completed = current.Poll.Completed + 1 } }; }
            });
            lock (sync) if (revision == epoch) {
                current = current with { LastScan = clock.GetUtcNow() };
                store.Audit("scan", "", "", $"Опрос: {current.Devices.Count(d => d.Status == "online")}/{captured.Targets.Count} устройств доступны", "success", captured.Mode);
                ForgetStaleLocked();
            }
            List<(string Address, int Index)> candidates;
            lock (sync) candidates = revision == epoch && settings.AutomationEnabled
                ? current.Devices.SelectMany(d => d.Ports.Where(p => p.Candidate).Select(p => (d.Address, p.IfIndex))).ToList() : [];
            if (captured.AutomationDryRun) {
                // Log each idle episode once: the key is the start of the observed idle period.
                lock (sync) if (revision == epoch) foreach (var (address, index) in candidates) {
                    var m = Memory(address, index); if (m.DownSince is null || m.DryRunLoggedFor == m.DownSince) continue;
                    m.DryRunLoggedFor = m.DownSince;
                    var name = current.Devices.FirstOrDefault(d => d.Address == address)?.Ports.FirstOrDefault(p => p.IfIndex == index)?.Name ?? index.ToString();
                    store.Audit("auto-close-dryrun", address, name, $"Пробный режим: порт был бы закрыт (простой с {m.DownSince:dd.MM HH:mm} UTC)", "skipped", captured.Mode);
                }
            } else foreach (var (address, index) in candidates) {
                try { await WriteInternal(address, index, false, true, false, lifetime.Token); }
                catch (OperationException) { /* Commands have their own result and audit entry. */ }
            }
            // After automation, so name queries never delay port decisions.
            if (captured.ResolveClientNames) await ResolveNames(captured, epoch, lifetime.Token);
            if (captured.ReadHostInventory) await ReadInventories(captured, epoch, lifetime.Token);
        } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (OperationException ex) { lock (sync) if (revision == epoch) {
            foreach (var m in memories.Values) Reset(m);
            var list = current.Devices.Select(d => Evaluate(Unknown(d, ex.Message))).ToList();
            current = current with { ScanError = ex.Message, Devices = list, Topology = BuildTopology(list), Poll = current.Poll with { Error = ex.Message } };
            store.Audit("scan", "", "", ex.Message, "failed", captured.Mode);
        } } finally {
            lock (sync) if (revision == epoch) { current = current with { Scanning = false, Poll = current.Poll with { Running = false, FinishedAt = clock.GetUtcNow(), DurationSeconds = (clock.GetUtcNow() - started).TotalSeconds } }; Persist(); }
            scanGate.Release();
        }
    }
    public async Task Discover(CancellationToken ct) {
        if (!await discoveryGate.WaitAsync(0, ct)) return;
        Settings captured; long epoch; CancellationToken scope; var started = clock.GetUtcNow();
        lock (sync) { captured = settings; epoch = revision; scope = scopeCancellation.Token; }
        if (!captured.DiscoveryEnabled) { discoveryGate.Release(); return; }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, scope);
        try {
            int total = NetworkScope.Hosts(captured.DiscoveryCidr).Count(ip => ip != captured.LocalAddress && !captured.Targets.Any(t => t.Address == ip));
            lock (sync) current = current with { Discovery = new() { Running = true, StartedAt = started, Total = total } };
            var progress = new InlineProgress(value => { lock (sync) if (revision == epoch) current = current with { Discovery = current.Discovery with { Completed = value } }; });
            var found = await Adapter(captured).Discover(captured, progress, lifetime.Token);
            lock (sync) if (revision == epoch && settings.DiscoveryEnabled) {
                var added = found.Where(t => t.Address != settings.LocalAddress && !settings.Targets.Any(old => old.Address == t.Address)).Take(64 - settings.Targets.Count).ToList();
                if (added.Count > 0) {
                    settings = settings with { Targets = settings.Targets.Concat(added).ToList() }; store.Save("settings", settings);
                    foreach (var t in added) discovered[t.Address] = clock.GetUtcNow();
                    store.Save("discovered:" + settings.Mode, discovered);
                    foreach (var t in added) Merge(new() { Address = t.Address, Name = t.Address, Profile = "observe", Status = "unknown" }, false);
                    store.Audit("discovery", "", "", $"Найдено новых устройств: {added.Count}. Профиль наблюдения.", "success", settings.Mode);
                    Signal(PollRequested);
                }
            }
        } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (OperationException ex) { lock (sync) if (revision == epoch) current = current with { Discovery = current.Discovery with { Error = ex.Message } }; }
        finally {
            lock (sync) if (revision == epoch) { current = current with { Discovery = current.Discovery with { Running = false, Completed = current.Discovery.Error is null && !lifetime.IsCancellationRequested ? current.Discovery.Total : current.Discovery.Completed, FinishedAt = clock.GetUtcNow(), DurationSeconds = (clock.GetUtcNow() - started).TotalSeconds } }; Persist(); }
            discoveryGate.Release();
        }
    }
    // Full rescan of the stand range, including addresses already in the list, so a
    // changed stand is picked up at once. New switches are added with the observe profile;
    // listed devices that answer neither discovery nor a read are reported, not removed.
    public async Task<Rediscovery> Rediscover(CancellationToken ct) {
        await discoveryGate.WaitAsync(ct);
        Settings captured; long epoch; CancellationToken scope; var started = clock.GetUtcNow();
        lock (sync) { captured = settings; epoch = revision; scope = scopeCancellation.Token; }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, scope);
        try {
            if (captured.Mode == "network") NetworkScope.ValidateBinding(captured);
            int total = NetworkScope.Hosts(captured.DiscoveryCidr).Count(ip => ip != captured.LocalAddress);
            lock (sync) current = current with { Discovery = new() { Running = true, StartedAt = started, Total = total } };
            var progress = new InlineProgress(value => { lock (sync) if (revision == epoch) current = current with { Discovery = current.Discovery with { Completed = value } }; });
            var adapter = Adapter(captured);
            var found = (await adapter.Discover(captured with { Targets = [] }, progress, lifetime.Token)).Select(t => t.Address).ToHashSet();
            // A router or an unusual switch may not look like a bridge: a successful read also counts.
            var missing = new System.Collections.Concurrent.ConcurrentBag<string>();
            await Parallel.ForEachAsync(captured.Targets.Where(t => !found.Contains(t.Address)), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = lifetime.Token }, async (t, token) => {
                try { await adapter.Read(t, captured, token); } catch (OperationException) { missing.Add(t.Address); }
            });
            lock (sync) {
                if (revision != epoch) throw new OperationException("Настройки изменились во время переобнаружения. Запустите его ещё раз.");
                var now = clock.GetUtcNow();
                var added = found.Where(a => a != settings.LocalAddress && !settings.Targets.Any(t => t.Address == a)).Order(StringComparer.Ordinal)
                    .Take(64 - settings.Targets.Count).Select(a => new Target(a)).ToList();
                if (added.Count > 0) {
                    settings = settings with { Targets = settings.Targets.Concat(added).ToList() }; store.Save("settings", settings);
                    foreach (var t in added) discovered[t.Address] = now;
                    store.Save("discovered:" + settings.Mode, discovered);
                    foreach (var t in added) Merge(new() { Address = t.Address, Name = t.Address, Profile = "observe", Status = "unknown" }, false);
                    Signal(PollRequested);
                }
                var result = new Rediscovery(now, added.Select(t => t.Address).ToList(), settings.Targets.Where(t => missing.Contains(t.Address)).Select(t => {
                    var d = current.Devices.FirstOrDefault(d => d.Address == t.Address);
                    return new MissingDevice(t.Address, d?.Name is { Length: > 0 } n ? n : t.Address, t.Profile, d?.LastSuccess, discovered.ContainsKey(t.Address));
                }).ToList());
                current = current with { Rediscovery = result };
                store.Audit("rediscovery", "", "", $"Переобнаружение {captured.DiscoveryCidr}: новых устройств {added.Count}, не отвечают {result.Missing.Count}", "success", settings.Mode);
                return result;
            }
        } catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !ct.IsCancellationRequested) {
            throw new OperationException("Переобнаружение прервано: изменились настройки.");
        } catch (OperationException ex) {
            lock (sync) if (revision == epoch) current = current with { Discovery = current.Discovery with { Error = ex.Message } };
            throw;
        } finally {
            lock (sync) if (revision == epoch) { current = current with { Discovery = current.Discovery with { Running = false, FinishedAt = clock.GetUtcNow(), DurationSeconds = (clock.GetUtcNow() - started).TotalSeconds } }; Persist(); }
            discoveryGate.Release();
        }
    }
    // Renames the device itself (sysName), so the name is the same in this program, on the
    // topology, in the neighbours' LLDP tables and in the device CLI.
    public async Task RenameDevice(string address, string name, CancellationToken ct) {
        name = (name ?? "").Trim();
        if (name.Length is < 1 or > 32 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            throw new OperationException("Имя: 1–32 символа, латиница, цифры, дефис, точка или подчёркивание, без пробелов.");
        Settings captured; long epoch; CancellationToken scope; Device? device;
        lock (sync) { captured = settings; epoch = revision; scope = scopeCancellation.Token; device = current.Devices.FirstOrDefault(d => d.Address == address); }
        if (device is null || !captured.Targets.Any(t => t.Address == address)) throw new OperationException("Устройство не найдено.");
        if (captured.Mode == "network" && !captured.NetworkWritesEnabled) throw new OperationException("Разрешите изменение реальных устройств в настройках.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, scope);
        var gate = commandGates.GetOrAdd(address, _ => new(1, 1));
        await gate.WaitAsync(lifetime.Token);
        try {
            try { await Adapter(captured).SetSystemName(device, name, captured, lifetime.Token); }
            catch (OperationException ex) { store.Audit("rename", address, "", ex.Message, "failed", captured.Mode); throw; }
            lock (sync) if (revision == epoch && current.Devices.FirstOrDefault(d => d.Address == address) is { } latest) {
                MarkConfig(address, true, null);
                Merge(latest with { Name = name }, false);
                Persist();
            }
            store.Audit("rename", address, "", $"Имя устройства: {device.Name} → {name}", "success", captured.Mode);
        } finally { gate.Release(); }
        if (captured.SaveConfigAfterChange && !AdminLoginRejected && SnmpAdapter.SaveCommand(device) is not null) ScheduleSave(address);
    }
    public void DismissRediscovery() { lock (sync) { current = current with { Rediscovery = null }; Persist(); } }
    public void RemoveDevices(IReadOnlyCollection<string> addresses) {
        if (addresses.Count == 0 || addresses.Count > 64) throw new OperationException("Укажите от 1 до 64 устройств.");
        lock (sync) if (RemoveLocked(addresses, "Убрано из списка вручную") == 0) throw new OperationException("Этих устройств нет в списке.");
    }
    private int RemoveLocked(IReadOnlyCollection<string> addresses, string reason) {
        var set = addresses.ToHashSet();
        var removed = settings.Targets.Where(t => set.Contains(t.Address)).Select(t => t.Address).ToList();
        if (removed.Count == 0) return 0;
        settings = settings with { Targets = settings.Targets.Where(t => !set.Contains(t.Address)).ToList() };
        foreach (var a in removed) { discovered.Remove(a); backoff.Remove(a); reportedDown.Remove(a); }
        Traffic.Forget(set.Contains);
        var list = current.Devices.Where(d => !set.Contains(d.Address)).ToList();
        current = current with { Devices = list, Rediscovery = current.Rediscovery is { } r ? r with { Missing = r.Missing.Where(m => !set.Contains(m.Address)).ToList() } : null };
        current = current with { Devices = list.Select(Evaluate).ToList(), Topology = BuildTopology(list) };
        store.Save("settings", settings); store.Save("discovered:" + settings.Mode, discovered); Persist();
        store.Audit("remove-device", string.Join(", ", removed), "", reason, "success", settings.Mode);
        return removed.Count;
    }
    // Devices found by discovery and never given a profile are forgotten when they have not
    // answered for ForgetDiscoveredHours. Devices the user listed or profiled stay.
    private void ForgetStaleLocked() {
        if (settings.ForgetDiscoveredHours <= 0) return;
        var now = clock.GetUtcNow(); var limit = TimeSpan.FromHours(settings.ForgetDiscoveredHours);
        var stale = settings.Targets.Where(t => t.Profile == "observe" && discovered.TryGetValue(t.Address, out var added) && now - added > limit &&
            current.Devices.FirstOrDefault(d => d.Address == t.Address) is not { Status: "online" } &&
            now - (current.Devices.FirstOrDefault(d => d.Address == t.Address)?.LastSuccess ?? added) > limit).Select(t => t.Address).ToList();
        if (stale.Count > 0) RemoveLocked(stale, $"Найдено поиском и не отвечает дольше {settings.ForgetDiscoveredHours} ч");
    }
    public Task Write(string address, int index, bool open, CancellationToken ct, bool confirmActive = false) => WriteInternal(address, index, open, false, confirmActive, ct);
    private async Task WriteInternal(string address, int index, bool open, bool automatic, bool confirmActive, CancellationToken ct) {
        Settings captured; long epoch; CancellationToken scope; CancellationTokenSource? poll; var at = clock.GetUtcNow();
        string action = automatic ? "auto-close" : open ? "open" : "close", label = index.ToString();
        var command = new PortCommand(address, index, open, "pending", at);
        lock (sync) {
            captured = settings; epoch = revision; scope = scopeCancellation.Token;
            deviceVersions[address] = deviceVersions.GetValueOrDefault(address) + 1;
            pendingControls[address] = pendingControls.GetValueOrDefault(address) + 1;
            activePolls.TryGetValue(address, out poll);
            current = current with { Commands = current.Commands.Append(command).TakeLast(30).ToList() };
        }
        try { poll?.Cancel(); } catch (ObjectDisposedException) { }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, scope);
        var gate = commandGates.GetOrAdd(address, _ => new(1, 1));
        bool held = false, attempted = false, succeeded = false; Device? fresh = null;
        try {
            await gate.WaitAsync(lifetime.Token); held = true;
            var target = captured.Targets.FirstOrDefault(t => t.Address == address) ?? throw new OperationException("Устройство отсутствует в списке стенда.");
            var adapter = Adapter(captured);
            // Manual command, fast path: neighbours, MACs and VLANs come from the last poll
            // (at most two poll intervals old); the port's own admin/link state is read now
            // with one request. Automation and stale data still take a full read.
            Device? recent = null;
            if (!automatic) lock (sync) recent = current.Devices.FirstOrDefault(d => d.Address == address) is { Status: "online", Complete: true, LastSuccess: { } seen } known &&
                clock.GetUtcNow() - seen < TimeSpan.FromSeconds(Math.Max(captured.ScanIntervalSeconds * 2, 120)) && known.Ports.Any(p => p.IfIndex == index) ? known : null;
            (string Admin, string Oper)? live = null;
            if (recent is not null) { try { live = await adapter.ReadPortState(recent, index, captured, lifetime.Token); } catch (OperationException) { live = null; } }
            fresh = live is { Admin: not "unknown", Oper: not "unknown" } state
                ? WithPortState(recent!, index, state.Admin, state.Oper)
                : await adapter.Read(target, captured, lifetime.Token);
            var port = fresh.Ports.FirstOrDefault(p => p.IfIndex == index) ?? throw new OperationException("Порт не найден в свежем опросе.");
            label = port.Name;
            // Quarantine moves one untagged VLAN. A port that also carries tagged VLANs (an IP phone
            // with a voice VLAN) would keep them, so such a port is closed by shutdown instead.
            bool quarantine = !open && captured.ClosePortMode == "quarantine" && port.TaggedVlans.Count == 0;
            int quarantineVlan = captured.QuarantineVlan; int? releaseTo = null;
            lock (sync) {
                if (revision != epoch) throw new OperationException("Подключение изменилось. Повторите команду.");
                PortPolicy.Evaluate(fresh, port, Memory(address, index), settings, clock.GetUtcNow(), current.Devices);
                if (!open && port.Quarantined) throw new OperationException("Порт уже закрыт (карантин).");
                if (open && port.Quarantined) releaseTo = Memory(address, index).OriginalVlan ??
                    throw new OperationException("Неизвестно, в каком VLAN был порт до карантина. Верните порт в нужный VLAN на самом свиче.");
                if (!open && !port.ManualAllowed) throw new OperationException("Порт защищён: " + port.ManualBlockReason);
                if (automatic && (!settings.AutomationEnabled || settings.AutomationDryRun || !port.Candidate)) throw new OperationException("Порт больше не соответствует условиям автоматики.");
                if (!automatic && !open && port.Oper == "up" && !confirmActive) throw new OperationException("На порту активное подключение. Подтвердите отключение подключённых устройств.", "confirmation_required");
                if (!(target.Profile == "dlink1210" && fresh.Model.Contains("DGS-1210-10/ME", StringComparison.OrdinalIgnoreCase) || target.Profile == "dlink1250" && fresh.Model.Contains("DGS-1250-28X", StringComparison.OrdinalIgnoreCase))) throw new OperationException("Профиль не соответствует модели устройства.");
                if (!fresh.Complete || fresh.Status != "online") throw new OperationException("Нет свежих полных данных устройства.");
                if (captured.Mode == "network" && !settings.NetworkWritesEnabled) throw new OperationException("Разрешите управление портами в настройках.");
                if (quarantine && port.Admin == "down") throw new OperationException("Порт уже отключён.");
                if (quarantine && (port.Pvid is not { } pvid || pvid == quarantineVlan)) throw new OperationException("Свич не сообщил VLAN порта. Обновите данные и повторите.");
                if (open) { var m = Memory(address, index); m.ManualUntil = clock.GetUtcNow().AddMinutes(settings.ManualOpenGraceMinutes); Reset(m); Persist(); }
            }
            var how = quarantine ? $" · карантин VLAN {quarantineVlan} (был VLAN {port.Pvid})" : releaseTo is { } back ? $" · из карантина в VLAN {back}" :
                !open && captured.ClosePortMode == "quarantine" ? " · отключением: на порту есть VLAN с тегом" : "";
            store.Audit(action, address, label, (automatic ? "Повторно подтверждён простой" : confirmActive ? "Подтверждено отключение занятого порта" : "Ручная команда") + how, "pending", captured.Mode);
            attempted = true;
            var verified = fresh;
            if (quarantine) {
                var from = port.Pvid!.Value;
                // Remembered before the switch is touched, so a half-done move can still be undone.
                lock (sync) { Memory(address, index).OriginalVlan = from; Persist(); }
                await adapter.EnsureVlan(fresh, quarantineVlan, "quarantine", captured, lifetime.Token);
                await adapter.MoveAccessPort(fresh, port, from, quarantineVlan, captured, lifetime.Token);
                verified = WithPortVlan(fresh, index, quarantineVlan);
                // What is plugged in right now is the baseline: only a new connection raises an alert.
                lock (sync) { var m = Memory(address, index); m.QuarantineLink = port.Oper == "up"; m.QuarantineMacs = port.Macs.Select(x => x.Address).Distinct().ToList(); m.QuarantineAlertId = null; }
            } else {
                if (releaseTo is { } to) {
                    await adapter.MoveAccessPort(fresh, port, quarantineVlan, to, captured, lifetime.Token);
                    verified = WithPortVlan(fresh, index, to);
                    lock (sync) { var m = Memory(address, index); m.OriginalVlan = null; m.QuarantineLink = false; m.QuarantineMacs = []; m.QuarantineAlertId = null; }
                }
                // Shutdown close, or open of a disabled port (a port can be both quarantined and disabled).
                if (releaseTo is null || port.Admin != "up") {
                    await adapter.SetAdmin(verified, port, open, captured, lifetime.Token);
                    // Confirm with one read of the port; the full picture follows in a background poll.
                    var after = await adapter.ReadPortState(verified, index, captured, lifetime.Token);
                    verified = after is { } confirmed ? WithPortState(verified, index, confirmed.Admin, confirmed.Oper) : await adapter.Read(target, captured, lifetime.Token);
                    if (verified.Ports.FirstOrDefault(p => p.IfIndex == index)?.Admin != (open ? "up" : "down")) throw new OperationException("Свич не подтвердил требуемое состояние порта.");
                }
            }
            lock (sync) if (revision == epoch) { Reset(Memory(address, index)); MarkConfig(address, true, null); Merge(verified, false); }
            store.Audit(action, address, label, (automatic ? "Длительный простой" : "Состояние подтверждено свичом") + how, "success", captured.Mode);
            Finish("success", null);
            succeeded = true;
            // The port change itself succeeded; the save runs in the background and a failed
            // save stays visible as "unsaved". Several changes in a row share one save.
            if (captured.SaveConfigAfterChange && !AdminLoginRejected) ScheduleSave(address);
        } catch (Exception ex) when (ex is OperationException or OperationCanceledException) {
            var message = ex is OperationCanceledException ? "Команда прервана. Обновите состояние порта." : ex.Message;
            lock (sync) if (revision == epoch) {
                if (fresh is not null && !attempted) Merge(fresh, false);
                else if (current.Devices.FirstOrDefault(d => d.Address == address) is { } previous) { foreach (var p in previous.Ports) Reset(Memory(address, p.IfIndex)); Merge(Unknown(previous, message), false); }
            }
            store.Audit(action, address, label, message, "failed", captured.Mode); Finish("failed", message);
            throw new OperationException(message, ex is OperationException operation ? operation.Code : "cancelled");
        } finally {
            if (held) gate.Release();
            lock (sync) { pendingControls[address]--; Persist(); }
            // A link takes a few seconds to come up after "open": refresh MACs and link then.
            if (succeeded) _ = PollSoon(TimeSpan.FromSeconds(3));
        }
        void Finish(string status, string? error) { lock (sync) current = current with { Commands = current.Commands.Select(c => ReferenceEquals(c, command) ? c with { Status = status, Error = error } : c).ToList() }; }
    }
    private static Device WithPortVlan(Device device, int index, int vlan) =>
        device with { Ports = device.Ports.Select(p => p.IfIndex == index ? p with { Pvid = vlan, UntaggedVlans = [vlan], TaggedVlans = [], Macs = p.Macs.Select(m => m with { Vlan = vlan }).ToList() } : p with { }).ToList() };
    private static Device WithPortState(Device device, int index, string admin, string oper) =>
        device with { Ports = device.Ports.Select(p => p.IfIndex == index ? p with { Admin = admin, Oper = oper } : p with { }).ToList() };
    private async Task PollSoon(TimeSpan delay) {
        await Task.Delay(delay);
        lock (sync) forcePoll = true;
        Signal(PollRequested);
    }
    // Background config saves: one per device, started after a short pause so that a
    // series of port changes ends with a single save.
    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1.5);
    private readonly HashSet<string> savesQueued = [];
    private readonly List<Task> saveTasks = [];
    private void ScheduleSave(string address) {
        lock (sync) {
            if (!savesQueued.Add(address)) return; // a save that has not started yet covers this change
            saveTasks.RemoveAll(t => t.IsCompleted);
            saveTasks.Add(Task.Run(() => SaveInBackground(address)));
        }
    }
    private async Task SaveInBackground(string address) {
        await Task.Delay(SaveDelay);
        Settings captured; long epoch; CancellationToken scope; Device? device;
        lock (sync) {
            captured = settings; epoch = revision; scope = scopeCancellation.Token;
            device = current.Devices.FirstOrDefault(d => d.Address == address);
            // Changes made from here on schedule their own save.
            savesQueued.Remove(address);
        }
        if (device is null || !captured.SaveConfigAfterChange || AdminLoginRejected) return;
        var gate = commandGates.GetOrAdd(address, _ => new(1, 1));
        try {
            await gate.WaitAsync(scope);
            try { await SaveConfigLocked(device, captured, epoch, true, scope); } finally { gate.Release(); }
        } catch (Exception ex) when (ex is OperationException or OperationCanceledException) { }
    }
    // Completes when the background saves scheduled so far have finished.
    public Task FlushSaves() { lock (sync) return Task.WhenAll(saveTasks.ToList()); }
    public async Task SaveConfig(string address, CancellationToken ct) {
        Settings captured; long epoch; CancellationToken scope; Device? device;
        lock (sync) { captured = settings; epoch = revision; scope = scopeCancellation.Token; device = current.Devices.FirstOrDefault(d => d.Address == address); }
        if (device is null || !captured.Targets.Any(t => t.Address == address)) throw new OperationException("Устройство не найдено.");
        if (captured.Mode == "network" && !captured.NetworkWritesEnabled) throw new OperationException("Разрешите изменение реальных устройств в настройках.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, scope);
        var gate = commandGates.GetOrAdd(address, _ => new(1, 1));
        await gate.WaitAsync(lifetime.Token);
        try { await SaveConfigLocked(device, captured, epoch, false, lifetime.Token); }
        finally { gate.Release(); }
    }
    // Caller holds the device command gate.
    private async Task SaveConfigLocked(Device device, Settings captured, long epoch, bool automatic, CancellationToken ct) {
        if (SnmpAdapter.SaveCommand(device) is null) throw new OperationException("Для этого профиля сохранение конфигурации не поддерживается.");
        var reason = automatic ? "Автосохранение после изменения порта" : "Ручная команда";
        store.Audit("save-config", device.Address, "", reason, "pending", captured.Mode);
        try {
            var response = await Adapter(captured).SaveConfig(device, captured, ct);
            lock (sync) if (revision == epoch) { MarkConfig(device.Address, false, clock.GetUtcNow()); current = current with { Devices = current.Devices.Select(ApplyConfigState).ToList() }; Persist(); }
            store.Audit("save-config", device.Address, "", response == "" ? reason : reason + " · " + response, "success", captured.Mode);
        } catch (Exception ex) when (ex is OperationException or OperationCanceledException) {
            var message = ex is OperationCanceledException ? "Сохранение прервано." : ex.Message;
            // One rejected login stops automatic saves: repeated attempts with a wrong
            // password look like brute force and can lock the switch account.
            if (message.Contains("отклонил логин", StringComparison.Ordinal)) {
                lock (sync) { adminLoginRejected = true; store.Save("admin-login-rejected", true); }
                message += " Автосохранение остановлено до смены логина/пароля в настройках.";
            }
            store.Audit("save-config", device.Address, "", message, "failed", captured.Mode);
            throw new OperationException(message);
        }
    }
    private void MarkConfig(string address, bool unsaved, DateTimeOffset? saved) {
        var previous = configStates.GetValueOrDefault(address);
        configStates[address] = new(unsaved, saved ?? previous?.LastSaved);
        store.Save("config:" + settings.Mode, configStates);
    }
    // Hosts are queried only if their MAC was seen on a stand client (edge) port. ARP alone is
    // not enough: the router's ARP table also holds upstream/corporate neighbours.
    // Ask hosts seen in ARP tables for their names. A name is refreshed hourly; a host
    // that did not answer is retried after 15 minutes. Failures never affect polling.
    private async Task ResolveNames(Settings captured, long epoch, CancellationToken ct) {
        if (!await nameGate.WaitAsync(0, ct)) return;
        try {
            List<ArpEntry> due; var now = clock.GetUtcNow();
            lock (sync) {
                var infrastructure = new HashSet<string>(current.Devices.SelectMany(d => d.Ports.Select(p => p.MacAddress).Append(d.ChassisId)).Where(m => m != ""), StringComparer.OrdinalIgnoreCase);
                due = current.Devices.SelectMany(d => d.Arp).Where(a => clients.ContainsKey(a.Mac) && !infrastructure.Contains(a.Mac) && !captured.Targets.Any(t => t.Address == a.Ip) && a.Ip != captured.LocalAddress)
                    .GroupBy(a => a.Mac, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                    .Where(a => hostNames.TryGetValue(a.Mac, out var known) ? now - known.At > TimeSpan.FromHours(1) || known.Ip != a.Ip : !nameAttempts.TryGetValue(a.Mac, out var tried) || now - tried > TimeSpan.FromMinutes(15))
                    .Take(64).ToList();
                foreach (var a in due) nameAttempts[a.Mac] = now;
            }
            if (due.Count == 0) return;
            Dictionary<string, HostName> found;
            try { found = await Adapter(captured).ResolveNames(due, captured, ct); }
            catch (OperationException) { return; }
            lock (sync) if (revision == epoch && found.Count > 0) {
                foreach (var (mac, name) in found) hostNames[mac] = name with { At = clock.GetUtcNow() };
                store.Save("hostnames:" + settings.Mode, hostNames);
                current = current with { Topology = BuildTopology(current.Devices) };
            }
        } finally { nameGate.Release(); }
    }
    // Only current ARP entries of known clients, never arbitrary user-supplied IPs.
    private List<ArpEntry> InventoryHosts(Settings captured) {
        var infrastructure = new HashSet<string>(current.Devices.SelectMany(d => d.Ports.Select(p => p.MacAddress).Append(d.ChassisId)).Where(m => m != ""), StringComparer.OrdinalIgnoreCase);
        var local = new HashSet<string>(LocalIdentities.Read().Select(l => l.MacAddress), StringComparer.OrdinalIgnoreCase);
        return current.Devices.Where(d => d.Status == "online").SelectMany(d => d.Arp)
            .Where(a => clients.ContainsKey(a.Mac) && !infrastructure.Contains(a.Mac) && !local.Contains(a.Mac) && !captured.Targets.Any(t => t.Address == a.Ip) && a.Ip != captured.LocalAddress && NetworkScope.IsPrivateHost(a.Ip))
            .GroupBy(a => a.Mac, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
    }
    private async Task PollInventory(ArpEntry host, Settings captured, long epoch, CancellationToken ct) {
        var started = clock.GetUtcNow();
        lock (sync) {
            if (revision != epoch) return;
            inventoryAttempts[host.Mac] = started;
            inventoryDiagnostics[host.Mac] = new("polling", "Идёт опрос характеристик…", started);
        }
        HostInventory? found = null; InventoryDiagnostic result;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(25));
        try {
            found = await Adapter(captured).ReadHost(host.Ip, captured, deadline.Token);
            result = found is null
                ? new("no_data", "SNMP-агент не вернул системные характеристики. Проверьте поддержку HOST-RESOURCES-MIB и права чтения.", started, started.AddHours(1))
                : new("ready", "Характеристики получены по SNMP.", started, started.AddMinutes(30));
        } catch (OperationException ex) {
            result = new("unavailable", ex.Message.StartsWith("Нет ответа SNMP")
                ? "Нет ответа SNMP. Возможны выключенный агент, брандмауэр, другая community компьютеров или отсутствие связи. По тайм-ауту различить эти причины нельзя."
                : ex.Message, started, started.AddHours(1));
        } catch (OperationCanceledException) {
            result = new("interrupted", ct.IsCancellationRequested ? "Опрос прерван. Можно повторить." : "Превышено время опроса характеристик. Можно повторить.", started, started.AddHours(1));
        }
        lock (sync) if (revision == epoch) {
            if (found is not null) inventories[host.Mac] = found with { At = clock.GetUtcNow(), Source = "SNMP" };
            inventoryDiagnostics[host.Mac] = result;
            store.Save("hosts:" + settings.Mode, inventories);
            store.Save("host-diagnostics:" + settings.Mode, inventoryDiagnostics);
        }
    }
    // HOST-RESOURCES-MIB refreshed every 30 minutes; a failed attempt waits one hour.
    private async Task ReadInventories(Settings captured, long epoch, CancellationToken ct) {
        if (!await nameGate.WaitAsync(0, ct)) return;
        try {
            List<ArpEntry> due; var now = clock.GetUtcNow();
            lock (sync) due = InventoryHosts(captured).Where(a =>
                inventoryDiagnostics.TryGetValue(a.Mac, out var d) && d.NextAttempt is { } next ? now >= next :
                inventories.TryGetValue(a.Mac, out var known) ? now - known.At >= TimeSpan.FromMinutes(30) || known.Ip != a.Ip :
                !inventoryAttempts.TryGetValue(a.Mac, out var tried) || now - tried >= TimeSpan.FromHours(1)).Take(32).ToList();
            await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (host, token) => await PollInventory(host, captured, epoch, token));
        } finally { nameGate.Release(); }
    }
    public async Task RetryInventory(string mac, CancellationToken ct) {
        if (string.IsNullOrWhiteSpace(mac)) throw new OperationException("Укажите клиента из списка.");
        var client = Clients().FirstOrDefault(c => c.Mac.Equals(mac, StringComparison.OrdinalIgnoreCase))
            ?? throw new OperationException("Клиент не найден.");
        if (client.ThisComputer) { LocalInventory.Read(true); return; }
        if (!await nameGate.WaitAsync(0, ct)) throw new OperationException("Уже идёт опрос клиентов. Дождитесь завершения и повторите.");
        try {
            Settings captured; long epoch; CancellationToken scope; ArpEntry host;
            lock (sync) {
                captured = settings; epoch = revision; scope = scopeCancellation.Token;
                if (!captured.ReadHostInventory) throw new OperationException("Опрос характеристик выключен в настройках.");
                host = InventoryHosts(captured).FirstOrDefault(h => h.Mac.Equals(mac, StringComparison.OrdinalIgnoreCase))
                    ?? throw new OperationException("Нет текущего разрешённого IP в ARP-таблице. Сначала обновите данные сети.");
                if (inventoryAttempts.TryGetValue(mac, out var last) && clock.GetUtcNow() - last < TimeSpan.FromSeconds(10))
                    throw new OperationException("Предыдущий опрос только что завершился. Повторите через 10 секунд.");
            }
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, scope);
            if (captured.Mode == "network") NetworkScope.ValidateBinding(captured);
            await PollInventory(host, captured, epoch, lifetime.Token);
        } finally { nameGate.Release(); }
    }
    private InventoryDiagnostic Diagnose(string mac, HostInventory? inventory, Settings captured, bool self, string ip, bool eligible) {
        if (self) return new("local", "Данные этого компьютера получены локально, без SNMP и прав администратора.", inventory?.At);
        var stale = inventory is not null && (clock.GetUtcNow() - inventory.At >= TimeSpan.FromMinutes(30) || inventory.Ip != ip);
        var previous = inventoryDiagnostics.GetValueOrDefault(mac);
        InventoryDiagnostic State(string code, string message) => new(code, message, previous?.LastAttempt, previous?.NextAttempt, stale);
        if (!captured.ReadHostInventory) return State("disabled", "Опрос характеристик выключен в настройках. Локальный сбор на этом ПК работает независимо.");
        if (ip == "") return State("no_ip", "IP неизвестен. Обновите данные сети и проверьте ARP-таблицу роутера.");
        if (!eligible) return State("no_current_ip", "Нет текущего разрешённого IP в ARP-таблице доступного устройства. Исторический адрес не опрашивается.");
        if (previous is not null && previous.Code != "ready") return previous with { Stale = stale };
        if (stale) return State("stale", "Характеристики устарели или IP изменился. Можно повторить опрос.");
        if (inventory is not null) return new("ready", "Характеристики получены по SNMP.", inventory.At, inventory.At.AddMinutes(30));
        return State("pending", "Характеристики ещё не запрошены. Можно запустить опрос сейчас.");
    }
    // Checks the stored communities against each listed device: one GET per device and community.
    public async Task<List<object>> TestAccess(CancellationToken ct) {
        var captured = Settings;
        if (captured.Mode == "network") NetworkScope.ValidateBinding(captured);
        var results = new List<object>();
        foreach (var t in captured.Targets) {
            async Task<(bool, string)> One(bool write) {
                try { return (true, await Adapter(captured).TestAccess(t.Address, write, captured, ct)); }
                catch (OperationException ex) { return (false, ex.Message.StartsWith("Нет ответа") ? "нет ответа: неверная community, SNMP выключен или адрес недоступен" : ex.Message); }
            }
            var read = await One(false); var write = t.Profile is "dlink1210" or "dlink1250" ? await One(true) : (true, "не нужна для этого профиля");
            results.Add(new { address = t.Address, profile = t.Profile, readOk = read.Item1, read = read.Item2, writeOk = write.Item1, write = write.Item2 });
        }
        store.Audit("access-test", "", "", $"Проверка community на {results.Count} устройствах", "success", captured.Mode);
        return results;
    }
    public List<ClientView> Clients() {
        var localInventory = LocalInventory.Read();
        lock (sync) {
            var local = LocalIdentities.Read().GroupBy(l => l.MacAddress, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var primary = local.Values.FirstOrDefault(l => l.Address == settings.LocalAddress) ?? local.Values.FirstOrDefault();
            var primaryKey = primary?.MacAddress ?? "local";
            if (primary is null) local[primaryKey] = new(primaryKey, Environment.MachineName, "", "");
            var eligible = new HashSet<string>(InventoryHosts(settings).Select(a => a.Mac), StringComparer.OrdinalIgnoreCase);
            var arp = current.Devices.SelectMany(d => d.Arp).GroupBy(a => a.Mac, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Ip, StringComparer.OrdinalIgnoreCase);
            var macs = clients.Keys.Concat(current.Topology.Nodes.Where(n => n.Kind is "pc" or "computer" or "endpoint" && n.Mac != "").Select(n => n.Mac)).Append(primaryKey).Distinct(StringComparer.OrdinalIgnoreCase);
            var online = new HashSet<string>(current.Devices.Where(d => d.Status == "online").SelectMany(d => d.Ports.SelectMany(p => p.Macs.Select(m => m.Address))), StringComparer.OrdinalIgnoreCase);
            return macs.Select(mac => {
                var history = clients.GetValueOrDefault(mac); var node = current.Topology.Nodes.FirstOrDefault(n => n.Mac.Equals(mac, StringComparison.OrdinalIgnoreCase));
                var name = hostNames.GetValueOrDefault(mac); var inventory = inventories.GetValueOrDefault(mac); var self = local.GetValueOrDefault(mac);
                if (self is not null) inventory = localInventory with { Ip = self.Address };
                var ip = self?.Address ?? arp.GetValueOrDefault(mac) ?? inventory?.Ip ?? name?.Ip ?? history?.Ips.FirstOrDefault() ?? "";
                var location = history?.Locations.OrderByDescending(l => l.LastSeen).FirstOrDefault();
                var port = location is null ? null : current.Devices.FirstOrDefault(d => d.Address == location.Device)?.Ports.FirstOrDefault(p => p.IfIndex == location.IfIndex);
                var (os, osSource) = GuessOs(inventory, name, node, Oui.Vendor(mac), self is not null);
                return new ClientView {
                    Mac = mac, Name = self?.Name ?? (inventory?.SysName is { Length: > 0 } sys ? sys : name?.Name ?? node?.HostName ?? ""),
                    NameSource = self is not null ? "этот компьютер" : inventory?.SysName is { Length: > 0 } ? "SNMP" : name?.Source ?? node?.NameSource ?? "",
                    Ip = ip, Vendor = Oui.Vendor(mac),
                    Os = os, OsSource = osSource, Workgroup = name?.Workgroup ?? "", Model = name?.Model ?? "",
                    Diagnostic = Diagnose(mac, inventory, settings, self is not null, ip, eligible.Contains(mac)),
                    Online = self is not null || online.Contains(mac), ThisComputer = self is not null, History = history, Location = location, Port = port, Inventory = inventory };
            }).OrderByDescending(c => c.Online).ThenBy(c => c.Name == "" ? 1 : 0).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Mac).ToList();
        }
    }
    // Best available evidence first: the host's own SNMP description, then names it published, then hints.
    private static (string Os, string Source) GuessOs(HostInventory? inventory, HostName? name, TopologyNode? node, string vendor, bool self) {
        static string Family(string text) {
            if (text.Contains("Windows", StringComparison.OrdinalIgnoreCase)) {
                // SNMP: "... Software: Windows Version 6.3 (Build 22631 Multiprocessor Free)".
                var build = System.Text.RegularExpressions.Regex.Match(text, @"Build (\d+)");
                if (build.Success && int.TryParse(build.Groups[1].Value, out var b))
                    return (b >= 22000 ? "Windows 11" : b >= 10240 ? "Windows 10" : "Windows") + $" (сборка {b})";
                var named = System.Text.RegularExpressions.Regex.Match(text, @"Windows(?: Server)? \d+(?: \w+)?");
                return named.Success ? named.Value : "Windows";
            }
            if (text.Contains("Darwin", StringComparison.OrdinalIgnoreCase) || text.Contains("macOS", StringComparison.OrdinalIgnoreCase)) return "macOS";
            if (text.Contains("Linux", StringComparison.OrdinalIgnoreCase)) {
                var kernel = System.Text.RegularExpressions.Regex.Match(text, @"Linux \S+ (\d+\.\d+[\w.-]*)");
                return kernel.Success ? "Linux (ядро " + kernel.Groups[1].Value + ")" : "Linux";
            }
            return "";
        }
        if (self) return (System.Runtime.InteropServices.RuntimeInformation.OSDescription, "этот компьютер");
        if (inventory is not null && Family(inventory.Description) is { Length: > 0 } fromSnmp) return (fromSnmp, "SNMP");
        if (name?.Os is { Length: > 0 } published) return (Family(published) is { Length: > 0 } f ? f : published, name.Source == "NetBIOS" ? "NetBIOS" : "mDNS");
        if (node?.Label is { } described && Family(described) is { Length: > 0 } lldp) return (lldp, "LLDP");
        if (name?.Source.StartsWith("mDNS") == true) return (vendor.Contains("Apple") ? "macOS / iOS" : "Linux или macOS", "mDNS (предположение)");
        if (vendor.Contains("Apple", StringComparison.OrdinalIgnoreCase)) return ("macOS / iOS", "производитель (предположение)");
        return ("", "");
    }
    public Task Exclude(string address, int index, bool excluded, CancellationToken ct) {
        ct.ThrowIfCancellationRequested(); lock (sync) {
            if (!current.Devices.Any(d => d.Address == address && d.Ports.Any(p => p.IfIndex == index))) throw new OperationException("Порт не найден.");
            Memory(address, index).Excluded = excluded;
            current = current with { Devices = current.Devices.Select(Evaluate).ToList() }; Persist();
            store.Audit("protection", address, index.ToString(), excluded ? "Добавлено исключение" : "Снято исключение", "success", settings.Mode);
        } return Task.CompletedTask;
    }
    public async Task Simulate(string address, int? index, bool value, CancellationToken ct) {
        lock (sync) {
            if (settings.Mode != "demo") throw new OperationException("Симуляция доступна только в деморежиме.");
            if (!settings.Targets.Any(t => t.Address == address)) throw new OperationException("Устройство не найдено.");
            if (index is { } i) demo.SetLink(address, i, value); else demo.SetOnline(address, value);
            deviceVersions[address] = deviceVersions.GetValueOrDefault(address) + 1;
            store.Audit("simulation", address, index?.ToString() ?? "", "Сценарий подключения изменён", "success", "demo");
        }
        Signal(PollRequested);
        await Scan(ct);
    }
    private static Device Unknown(Device d, string message) => d with { Status = "unknown", Complete = false, Error = message, Ports = d.Ports.Select(p => p with { Admin = "unknown", Oper = "unknown", Candidate = false }).ToList() };
    private void Persist() { store.Save("port-memory", memories); store.Save("snapshot:" + settings.Mode, current); }
    private sealed class InlineProgress(Action<int> report) : IProgress<int> { public void Report(int value) => report(value); }
}
public sealed class ScanWorker(NetworkManager manager, ILogger<ScanWorker> logger) : BackgroundService {
    protected override Task ExecuteAsync(CancellationToken token) => Task.WhenAll(Loop(false, token), Loop(true, token), Quarantine(token), Traffic(token));
    // Live load of every port between full polls.
    private async Task Traffic(CancellationToken token) {
        while (!token.IsCancellationRequested) {
            var seconds = manager.Settings.TrafficSampleSeconds;
            try { if (seconds > 0) await manager.SampleTraffic(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Ошибка замера нагрузки"); }
            try { await Task.Delay(TimeSpan.FromSeconds(seconds > 0 ? seconds : 10), token); }
            catch (OperationCanceledException) { break; }
        }
    }
    // Closed (quarantined) ports are checked every 3 seconds so a connection is reported fast.
    private async Task Quarantine(CancellationToken token) {
        while (!token.IsCancellationRequested) {
            try { await manager.PollQuarantine(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Ошибка наблюдения за закрытыми портами"); }
            try { await Task.Delay(TimeSpan.FromSeconds(3), token); }
            catch (OperationCanceledException) { break; }
        }
    }
    private async Task Loop(bool discovery, CancellationToken token) {
        var signal = discovery ? manager.DiscoveryRequested : manager.PollRequested;
        while (!token.IsCancellationRequested) {
            try { if (discovery) await manager.Discover(token); else await manager.Scan(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Ошибка фонового задания"); }
            try { await signal.WaitAsync(TimeSpan.FromSeconds(discovery ? manager.Settings.DiscoveryIntervalSeconds : manager.Settings.ScanIntervalSeconds), token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
        }
    }
}
