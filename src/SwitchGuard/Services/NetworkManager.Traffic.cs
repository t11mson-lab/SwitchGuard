using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
namespace SwitchGuard.Services;

// Live load, port/cable health, cable tests and notifications for external channels.
public sealed partial class NetworkManager {
    public TrafficHistory Traffic { get; } = new();
    // Raised under the state lock: handlers must only queue the event.
    public event Action<Notification>? Notified;
    private readonly Dictionary<string, DateTimeOffset> notifiedAt = [];
    private readonly HashSet<string> reportedDown = [];
    private readonly Dictionary<string, CableTest> cableTests = [];
    private readonly Dictionary<string, HashSet<string>> activeIssues = [];
    private static readonly TimeSpan ErrorWindow = TimeSpan.FromMinutes(5), FlapWindow = TimeSpan.FromMinutes(10), IssueCooldown = TimeSpan.FromMinutes(30);
    private static string PortKey(string address, int index) => address + "#" + index;

    // Caller holds sync. Kinds that repeat (errors, load) are sent at most once per cooldown and key.
    private void Notify(string kind, string text, string key = "", TimeSpan? cooldown = null) {
        var now = clock.GetUtcNow();
        if (key != "") {
            if (notifiedAt.TryGetValue(kind + ":" + key, out var last) && now - last < (cooldown ?? IssueCooldown)) return;
            notifiedAt[kind + ":" + key] = now;
        }
        try { Notified?.Invoke(new(kind, text, now, key)); } catch (Exception) { /* A notifier must never break polling. */ }
    }
    private static string Where(Device d) => d.Name != "" && d.Name != d.Address ? $"{d.Name} ({d.Address})" : d.Address;

    // Counters from a full read or the live sampler: rates, history, error and link-flap events. Caller holds sync.
    private void ApplyCounters(string address, Port p, PortCounters c, DateTimeOffset now) {
        var m = Memory(address, p.IfIndex);
        long errors = c.InErrors;
        if (m.LastCounterAt is { } before && now - before >= TimeSpan.FromSeconds(1) && now - before < TimeSpan.FromMinutes(30) && c.InOctets >= m.LastInOctets && c.OutOctets >= m.LastOutOctets) {
            var seconds = (now - before).TotalSeconds;
            p.InBps = (long)((c.InOctets - m.LastInOctets) * 8 / seconds); p.OutBps = (long)((c.OutOctets - m.LastOutOctets) * 8 / seconds);
            long delta = m.LastErrors is { } e && errors >= e ? errors - e : 0;
            if (delta > 0) m.ErrorEvents.Add(new(now, delta));
            Traffic.Add(address, p.IfIndex, new(now, p.InBps.Value, p.OutBps.Value, delta));
        }
        m.LastInOctets = c.InOctets; m.LastOutOctets = c.OutOctets; m.LastCounterAt = now; m.LastErrors = errors;
        if (c.Oper is "up" or "down") {
            if (m.LastOper is "up" or "down" && m.LastOper != c.Oper) m.LinkChanges.Add(now);
            m.LastOper = c.Oper;
        }
        if (c.FcsErrors is not null) m.LastFcs = c.FcsErrors;
        if (c.Duplex != "") m.LastDuplex = c.Duplex;
        m.ErrorEvents.RemoveAll(x => now - x.At > FlapWindow);
        m.LinkChanges.RemoveAll(x => now - x > FlapWindow);
    }
    // Live fields and the current symptom of one port; called from Evaluate on a fresh copy. Caller holds sync.
    private void ApplyHealth(Device d, Port p, PortMemory m, DateTimeOffset now) {
        p.FcsErrors = m.LastFcs; p.Duplex = m.LastDuplex;
        p.LoadPercent = p.SpeedMbps > 0 && p.InBps is { } i && p.OutBps is { } o && p.Oper == "up" ? (int)Math.Min(100, Math.Round(Math.Max(i, o) * 100.0 / (p.SpeedMbps * 1_000_000.0))) : null;
        p.Issue = Issues(d, p, m, now).FirstOrDefault()?.Text ?? "";
    }
    private List<PortIssue> Issues(Device d, Port p, PortMemory m, DateTimeOffset now) {
        var list = new List<PortIssue>();
        if (d.Status != "online") return list;
        void Add(string kind, string severity, string text, DateTimeOffset since) => list.Add(new(d.Address, d.Name, p.Name, p.IfIndex, kind, severity, text, since));
        var errors = m.ErrorEvents.Where(x => now - x.At <= ErrorWindow).ToList();
        if (errors.Sum(x => x.Count) is var count && count >= settings.ErrorThreshold)
            Add("errors", "error", $"Ошибки приёма: {count} за 5 мин — проверьте кабель и разъёмы", errors.Min(x => x.At));
        var downs = m.LinkChanges.Count / 2;
        if (m.LinkChanges.Count >= 6) Add("flaps", "error", $"Линк пропадал {downs} {Times(downs)} за 10 мин — плохой контакт или кабель", m.LinkChanges.Min());
        if (p.Oper == "up" && m.LastDuplex == "half") Add("duplex", "warning", "Полудуплекс — сбой согласования или повреждённый кабель", now);
        if (p.Oper == "up" && p.SpeedMbps == 10) Add("speed", "warning", "Линк всего 10 Мбит/с — проверьте кабель", now);
        if (cableTests.GetValueOrDefault(PortKey(d.Address, p.IfIndex)) is { Fault: true } test) Add("cable", "error", "Тест кабеля: " + test.Summary, test.At);
        if (p.LoadPercent is { } load && load >= settings.HighLoadPercent) {
            m.HighLoadSince ??= now;
            Add("load", "warning", $"Нагрузка {load} % от {p.SpeedMbps} Мбит/с", m.HighLoadSince.Value);
        } else m.HighLoadSince = null;
        return list.OrderBy(x => x.Severity == "error" ? 0 : 1).ToList();
    }
    // New symptoms of online devices go to external channels. Caller holds sync.
    private void ReportIssues(Device d) {
        if (d.Status != "online") return;
        var now = clock.GetUtcNow();
        foreach (var p in d.Ports) {
            var key = PortKey(d.Address, p.IfIndex);
            var issues = Issues(d, p, Memory(d.Address, p.IfIndex), now);
            var kinds = issues.Select(x => x.Kind).ToHashSet();
            var before = activeIssues.GetValueOrDefault(key) ?? [];
            foreach (var issue in issues.Where(x => !before.Contains(x.Kind))) {
                if (issue.Kind == "errors") Notify(NotificationKinds.PortErrors, $"🧵 Ошибки на порту {p.Name}\n{Where(d)}\n{issue.Text}", key);
                if (issue.Kind == "flaps") Notify(NotificationKinds.LinkFlaps, $"🔌 Нестабильный линк на порту {p.Name}\n{Where(d)}\n{issue.Text}", key);
                if (issue.Kind == "duplex") Notify(NotificationKinds.PortErrors, $"⚠️ Порт {p.Name} работает в полудуплексе\n{Where(d)}", key + ":duplex");
            }
            // Load is reported when it stays high for a minute, not on a single spike.
            if (kinds.Contains("load") && Memory(d.Address, p.IfIndex).HighLoadSince is { } since && now - since >= TimeSpan.FromMinutes(1) && !before.Contains("load-sent")) {
                Notify(NotificationKinds.HighLoad, $"📈 Высокая нагрузка на порту {p.Name}\n{Where(d)}\n{issues.First(x => x.Kind == "load").Text}, ↓ {Rate(p.InBps)} · ↑ {Rate(p.OutBps)}", key);
                kinds.Add("load-sent");
            } else if (kinds.Contains("load") && before.Contains("load-sent")) kinds.Add("load-sent");
            if (kinds.Count > 0) activeIssues[key] = kinds; else activeIssues.Remove(key);
        }
    }
    private static string Times(int n) => n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? "раза" : "раз";
    public static string Rate(long? bps) {
        if (bps is not { } v) return "—";
        string[] units = ["бит/с", "Кбит/с", "Мбит/с", "Гбит/с"]; double x = v; int u = 0;
        while (x >= 1000 && u < units.Length - 1) { x /= 1000; u++; }
        return x.ToString(x >= 100 || u == 0 ? "0" : "0.#", System.Globalization.CultureInfo.GetCultureInfo("ru-RU")) + " " + units[u];
    }
    // Online → offline after a full read failed, and back. Caller holds sync.
    private void TrackAvailability(string? previous, Device device) {
        if (device.Status == "offline" && previous == "online" && reportedDown.Add(device.Address))
            Notify(NotificationKinds.DeviceDown, $"🔴 Устройство не отвечает\n{Where(device)}\n{device.Error}");
        else if (device.Status == "online" && reportedDown.Remove(device.Address))
            Notify(NotificationKinds.DeviceUp, $"🟢 Устройство снова на связи\n{Where(device)}");
    }

    // Live load: one small read of the counters of every port, between full polls.
    public async Task SampleTraffic(CancellationToken ct) {
        Settings captured; long epoch; List<Device> work;
        lock (sync) {
            captured = settings; epoch = revision;
            work = current.Devices.Where(d => d.Status == "online" && d.Complete && pendingControls.GetValueOrDefault(d.Address) == 0 && d.Ports.Count > 0).ToList();
        }
        foreach (var device in work) {
            Dictionary<int, PortCounters>? counters;
            try { counters = await Adapter(captured).ReadCounters(device, device.Ports.Select(p => p.IfIndex).ToList(), captured, ct); }
            catch (OperationException) { continue; }
            if (counters is null) continue;
            lock (sync) {
                if (revision != epoch || pendingControls.GetValueOrDefault(device.Address) > 0) continue;
                if (current.Devices.FirstOrDefault(d => d.Address == device.Address) is not { Status: "online" } latest) continue;
                var now = clock.GetUtcNow();
                var ports = latest.Ports.Select(p => {
                    if (!counters.TryGetValue(p.IfIndex, out var c)) return p with { };
                    // Quarantined ports get their link from the quarantine watcher.
                    var q = p with { InOctets = c.InOctets, OutOctets = c.OutOctets, InErrors = c.InErrors, OutErrors = c.OutErrors, Oper = c.Oper != "unknown" && !p.Quarantined ? c.Oper : p.Oper };
                    ApplyCounters(device.Address, q, c, now);
                    return q;
                }).ToList();
                Merge(latest with { Ports = ports }, false);
            }
        }
    }

    public async Task<CableTest> TestCable(string address, int index, bool confirmActive, CancellationToken ct) {
        Settings captured; long epoch; CancellationToken scope; Device device; Port port;
        lock (sync) {
            captured = settings; epoch = revision; scope = scopeCancellation.Token;
            device = current.Devices.FirstOrDefault(d => d.Address == address && captured.Targets.Any(t => t.Address == address)) ?? throw new OperationException("Устройство не найдено.");
            port = device.Ports.FirstOrDefault(p => p.IfIndex == index) ?? throw new OperationException("Порт не найден.");
            if (device.Status != "online") throw new OperationException("Нет связи с устройством.");
            if (captured.Mode == "network" && !captured.NetworkWritesEnabled) throw new OperationException("Тест кабеля запускается командой на свиче: разрешите изменение реальных устройств в настройках.");
            if (port.Oper == "up" && !PortPolicy.IsEdgePort(device, port, current.Devices))
                throw new OperationException("Порт ведёт к другому сетевому устройству. Тест на время прерывает линк — связь со стендом может пропасть. Проверьте этот кабель со второго конца или при отключённом линке.");
            if (port.Oper == "up" && !confirmActive) throw new OperationException("Во время теста линк на порту пропадёт на 2–5 секунд. Подтвердите проверку.", "confirmation_required");
            pendingControls[address] = pendingControls.GetValueOrDefault(address) + 1;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, scope);
        var gate = commandGates.GetOrAdd(address, _ => new(1, 1));
        bool held = false;
        try {
            await gate.WaitAsync(lifetime.Token); held = true;
            store.Audit("cable-test", address, port.Name, "Запуск проверки кабеля", "pending", captured.Mode);
            CableTest result;
            try { result = await Adapter(captured).TestCable(device, port, captured, lifetime.Token); }
            catch (OperationException ex) { store.Audit("cable-test", address, port.Name, ex.Message, "failed", captured.Mode); throw; }
            lock (sync) if (revision == epoch) {
                cableTests[PortKey(address, index)] = result;
                if (result.Fault) Notify(NotificationKinds.CableFault, $"🧪 Неисправный кабель на порту {port.Name}\n{Where(device)}\n{result.Summary}");
                current = current with { Devices = current.Devices.Select(Evaluate).ToList() };
            }
            store.Audit("cable-test", address, port.Name, result.Summary, result.Fault ? "warning" : "success", captured.Mode);
            return result;
        } finally {
            if (held) gate.Release();
            lock (sync) pendingControls[address]--;
            // The link drops during the test: refresh the port state when it is back.
            _ = PollSoon(TimeSpan.FromSeconds(4));
        }
    }

    public TrafficView TrafficOverview(int minutes) {
        var window = TimeSpan.FromMinutes(Math.Clamp(minutes, 5, 1440));
        lock (sync) {
            var now = clock.GetUtcNow();
            var bucket = window > TrafficHistory.FineWindow ? TimeSpan.FromMinutes(window.TotalHours > 6 ? 10 : 2) : TimeSpan.FromSeconds(Math.Max(settings.TrafficSampleSeconds, 10) * (window > TimeSpan.FromMinutes(15) ? 3 : 1));
            var devices = current.Devices.Where(d => d.Ports.Count > 0).Select(d => new DeviceLoad(d.Address, d.Name, d.Status,
                d.Ports.Sum(p => p.InBps ?? 0), d.Ports.Sum(p => p.OutBps ?? 0),
                Traffic.Total(d.Ports.Select(p => (d.Address, p.IfIndex)), window, now, bucket))).ToList();
            var top = current.Devices.SelectMany(d => d.Ports.Where(p => p.Oper == "up" && p.InBps is not null).Select(p => (d, p)))
                .OrderByDescending(x => Math.Max(x.p.InBps ?? 0, x.p.OutBps ?? 0)).Take(10)
                .Select(x => new PortLoad(x.d.Address, x.d.Name, x.p.Name, x.p.IfIndex, x.p.SpeedMbps, x.p.InBps, x.p.OutBps, x.p.LoadPercent,
                    Traffic.Total([(x.d.Address, x.p.IfIndex)], TimeSpan.FromMinutes(15), now, TimeSpan.FromSeconds(Math.Max(settings.TrafficSampleSeconds, 10))))).ToList();
            var issues = current.Devices.SelectMany(d => d.Ports.SelectMany(p => Issues(d, p, Memory(d.Address, p.IfIndex), now)))
                .OrderBy(x => x.Severity == "error" ? 0 : 1).ThenBy(x => x.DeviceName).ToList();
            var ports = current.Devices.SelectMany(d => d.Ports.Select(p => new PortHealth(d.Address, d.Name, p.Name, p.IfIndex, p.Oper, p.SpeedMbps, p.Duplex, p.InErrors, p.OutErrors, p.FcsErrors,
                Memory(d.Address, p.IfIndex).ErrorEvents.Where(x => now - x.At <= ErrorWindow).Sum(x => x.Count), Memory(d.Address, p.IfIndex).LinkChanges.Count / 2,
                p.IfType == 6 && CableDiagnostics.For(d) is not null, cableTests.GetValueOrDefault(PortKey(d.Address, p.IfIndex))))).ToList();
            return new(now, settings.TrafficSampleSeconds, window.TotalMinutes, devices, top, issues, ports);
        }
    }
    public PortTraffic PortTraffic(string address, int index, int minutes) {
        var window = TimeSpan.FromMinutes(Math.Clamp(minutes, 5, 1440));
        lock (sync) {
            if (!current.Devices.Any(d => d.Address == address && d.Ports.Any(p => p.IfIndex == index))) throw new OperationException("Порт не найден.");
            return new(Traffic.Port(address, index, window, clock.GetUtcNow()), cableTests.GetValueOrDefault(PortKey(address, index)));
        }
    }
}
public sealed record DeviceLoad(string Address, string Name, string Status, long InBps, long OutBps, List<TrafficSample> Series);
public sealed record PortLoad(string Address, string DeviceName, string Port, int IfIndex, long SpeedMbps, long? InBps, long? OutBps, int? LoadPercent, List<TrafficSample> Series);
public sealed record PortHealth(string Address, string DeviceName, string Port, int IfIndex, string Oper, long SpeedMbps, string Duplex, long InErrors, long OutErrors, long? FcsErrors,
    long RecentErrors, int LinkDrops, bool CableTestSupported, CableTest? LastTest);
public sealed record TrafficView(DateTimeOffset At, int SampleSeconds, double WindowMinutes, List<DeviceLoad> Devices, List<PortLoad> Top, List<PortIssue> Issues, List<PortHealth> Ports);
public sealed record PortTraffic(List<TrafficSample> Samples, CableTest? LastTest);
