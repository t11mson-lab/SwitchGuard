using Lextm.SharpSnmpLib;
using SwitchGuard.Domain;
using OperationException = SwitchGuard.Domain.OperationException;
namespace SwitchGuard.Infrastructure;

// Built-in cable diagnostics (TDR) of D-Link switches over SNMP: one SET starts the test
// on a port, then the result row is read until the switch reports it complete.
// Tables found by walking the lab switches on 24.12.2026 (index = port = ifIndex on both):
//  DGS-1210-10/ME 6.x  1.3.6.1.4.1.171.10.76.35.1.35.1.1: 3 link (1 up), 4–7 pair status, 8–11 pair length (m),
//                      12 action (SET 1 starts), 13 state (3 = done).
//  DGS-1250-28X 2.x    start 1.3.6.1.4.1.171.11.165.1000.58.1.1.1.1 (SET 2 starts, 3 clears the result);
//                      result ...58.1.2.1: 1–4 pair status, 5–8 pair length (-1 unknown), 9 state (2 = done).
// Pair codes seen on the stand: DGS-1210 0 = ok (linked cable), 9 = nothing plugged in, 7 = never tested;
// DGS-1250 1 = ok (linked cable), 9 = nothing plugged in, 0 = cleared. Both report length 0 on a linked
// port (not measured). The other codes follow the vendor enum order and are not yet seen on hardware.
// A test on a linked port drops the link at once, so the reply to the start SET is often lost.
public static class CableDiagnostics {
    public sealed record Layout(string Model, string StartOid, int StartValue, int? ClearValue, string ResultTable,
        int[] PairStatusColumns, int[] PairLengthColumns, int StateColumn, int DoneValue, int? LinkColumn, IReadOnlyDictionary<int, string> Statuses);
    private static readonly Dictionary<int, string> Codes1210 = new() {
        [0] = "ok", [1] = "open", [2] = "short", [3] = "open-short", [4] = "crosstalk", [5] = "unknown", [6] = "count", [7] = "not-tested", [8] = "other", [9] = "no-cable" };
    private static readonly Dictionary<int, string> Codes1250 = new() {
        [0] = "not-tested", [1] = "ok", [2] = "open", [3] = "short", [4] = "open-short", [5] = "crosstalk", [6] = "unknown", [7] = "count", [8] = "no-cable", [9] = "no-cable" };
    public static readonly Layout Dgs1210 = new("DGS-1210", "1.3.6.1.4.1.171.10.76.35.1.35.1.1.12", 1, null, "1.3.6.1.4.1.171.10.76.35.1.35.1.1",
        [4, 5, 6, 7], [8, 9, 10, 11], 13, 3, 3, Codes1210);
    public static readonly Layout Dgs1250 = new("DGS-1250", "1.3.6.1.4.1.171.11.165.1000.58.1.1.1.1", 2, 3, "1.3.6.1.4.1.171.11.165.1000.58.1.2.1",
        [1, 2, 3, 4], [5, 6, 7, 8], 9, 2, null, Codes1250);
    public static Layout? For(Device device) => device.Profile switch {
        "dlink1210" when device.Model.Contains("DGS-1210", StringComparison.OrdinalIgnoreCase) => Dgs1210,
        "dlink1250" when device.Model.Contains("DGS-1250", StringComparison.OrdinalIgnoreCase) => Dgs1250,
        _ => null };
    public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string> {
        ["ok"] = "исправна", ["open"] = "обрыв", ["short"] = "замыкание", ["open-short"] = "обрыв и замыкание", ["crosstalk"] = "наводки между парами",
        ["unknown"] = "не определено", ["count"] = "не определено", ["no-cable"] = "кабель не подключён", ["other"] = "не определено", ["not-tested"] = "не проверялась" };

    public static async Task<CableTest> Run(Device device, Port port, SnmpClient read, SnmpClient write, CancellationToken ct, TimeSpan? timeout = null, TimeSpan? step = null) {
        var layout = For(device) ?? throw new OperationException("Проверка кабеля поддерживается на коммутаторах D-Link DGS-1210 и DGS-1250.");
        if (port.IfType != 6) throw new OperationException("Проверка кабеля доступна только на медных Ethernet-портах.");
        // A short cable with nothing at the far end sometimes reads as "no cable" (DGS-1250 port 8 on the
        // stand alternated between "open at 3–5 m" and "no cable"): up to three tries before saying "empty".
        var result = await Once(layout, device, port, read, write, ct, timeout, step);
        for (int attempt = 2; attempt <= 3 && !result.LinkUp && result.Pairs.All(p => p.Status == "no-cable"); attempt++) result = await Once(layout, device, port, read, write, ct, timeout, step);
        return result;
    }
    private static async Task<CableTest> Once(Layout layout, Device device, Port port, SnmpClient read, SnmpClient write, CancellationToken ct, TimeSpan? timeout, TimeSpan? step) {
        var index = port.IfIndex;
        string Oid(int column) => $"{layout.ResultTable}.{column}.{index}";
        async Task Start(int value) => await write.Set([new(new ObjectIdentifier($"{layout.StartOid}.{index}"), new Integer32(value))], ct);
        try {
            // The DGS-1250 keeps the previous result with state "done": clear it first, so a done state is always the new test.
            if (layout.ClearValue is { } clear) await Start(clear);
            try { await Start(layout.StartValue); }
            catch (OperationException ex) when (ex.Message.StartsWith("Нет ответа SNMP", StringComparison.Ordinal)) { /* The link went down with the test: read the result. */ }
        } catch (OperationException ex) { throw new OperationException("Свич не запустил проверку кабеля: " + ex.Message + " Возможно, это оптический порт (SFP) или нет прав записи."); }
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        var columns = layout.PairStatusColumns.Concat(layout.PairLengthColumns).Append(layout.StateColumn).Concat(layout.LinkColumn is { } l ? [l] : []).Select(Oid).ToList();
        var link = layout.LinkColumn is null ? $"1.3.6.1.2.1.2.2.1.8.{index}" : null;
        while (true) {
            await Task.Delay(step ?? TimeSpan.FromMilliseconds(700), ct);
            IList<Variable> values;
            // While the tested link renegotiates the switch may be unreachable for a few seconds.
            try { values = await read.Get(link is null ? columns : columns.Append(link), ct); }
            catch (OperationException) when (DateTimeOffset.UtcNow < deadline) { continue; }
            int? At(string oid) { var v = values.FirstOrDefault(x => x.Id.ToString() == oid); return v is not null && v.Data is Integer32 or Gauge32 ? SnmpClient.Int(v.Data) : null; }
            if (At(Oid(layout.StateColumn)) is not { } state) throw new OperationException("Свич не вернул результат проверки кабеля.");
            if (state == layout.DoneValue) {
                var pairs = layout.PairStatusColumns.Select((c, i) => {
                    var status = At(Oid(c)) is { } s ? layout.Statuses.GetValueOrDefault(s, "unknown") : "unknown";
                    var length = At(Oid(layout.PairLengthColumns[i]));
                    return new CablePair(i + 1, status, length is > 0 and < 1000 && status != "no-cable" ? length : null);
                }).ToList();
                bool up = layout.LinkColumn is { } lc ? At(Oid(lc)) == 1 : At(link!) == 1;
                return Describe(device, port, up, pairs, "SNMP");
            }
            if (DateTimeOffset.UtcNow > deadline) throw new OperationException("Свич не завершил проверку кабеля за 20 секунд.");
        }
    }
    // Turns per-pair results into one verdict. A 100 Mbit link uses only pairs 1 and 2,
    // and an idle port reports "open" on every pair when nothing is plugged in.
    public static CableTest Describe(Device device, Port port, bool linkUp, List<CablePair> pairs, string source) {
        var bad = pairs.Where(p => p.Status is "open" or "short" or "open-short" or "crosstalk").ToList();
        var lengths = pairs.Where(p => p.Status == "ok" && p.LengthM is not null).Select(p => p.LengthM!.Value).ToList();
        int? length = lengths.Count > 0 ? (int)Math.Round(lengths.Average()) : null;
        bool noCable = pairs.All(p => p.Status is "no-cable") || !linkUp && bad.Count == pairs.Count && bad.All(p => p.Status == "open") && pairs.All(p => p.LengthM is null or 0);
        string summary; bool fault;
        if (noCable) { summary = "Кабель не подключён или на другом конце ничего нет."; fault = false; }
        else if (pairs.All(p => p.Status is "not-tested" or "unknown" or "count" or "other")) { summary = "Свич не смог определить состояние пар. Повторите проверку."; fault = false; }
        else if (bad.Count == 0) { summary = "Кабель исправен" + (length is { } l ? $", длина около {l} м." : linkUp ? " (на работающем линке свич длину не измеряет)." : "."); fault = false; }
        else if (linkUp && bad.All(p => p.Pair >= 3) && port.SpeedMbps <= 100) { summary = $"Линк {port.SpeedMbps} Мбит/с работает по парам 1–2; пары 3–4 не задействованы (так бывает с 4-жильным кабелем)."; fault = false; }
        else if (!linkUp && bad.All(p => p.Status == "open") && bad.Count == pairs.Count && bad.All(p => p.LengthM is not null) && bad.Max(p => p.LengthM!.Value) - bad.Min(p => p.LengthM!.Value) <= 3) {
            // All four pairs end at about the same distance: the cable is whole, nothing is plugged in at the far end.
            summary = $"Кабель подключён, но на другом конце нет устройства (или оно выключено): все пары открыты на {(int)Math.Round(bad.Average(p => p.LengthM!.Value))} м."; fault = false; }
        else {
            summary = "Неисправность: " + string.Join("; ", bad.Select(p => $"пара {p.Pair} — {Names.GetValueOrDefault(p.Status, p.Status)}{(p.LengthM is { } m ? $" на {m} м" : "")}")) + ". Переобожмите разъём или замените кабель.";
            fault = true;
        }
        return new(device.Address, device.Name, port.Name, port.IfIndex, DateTimeOffset.UtcNow, linkUp, pairs, summary, fault) { LengthM = length, Source = source };
    }
}
