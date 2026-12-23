using Lextm.SharpSnmpLib;
using OperationException = SwitchGuard.Domain.OperationException;
using PortObservation = SwitchGuard.Domain.PortObservation;
namespace SwitchGuard.Infrastructure;

// Access-port VLAN changes through Q-BRIDGE-MIB (dot1qVlanStaticTable, dot1qPvid).
// Switches differ in what they accept, as tested on the stand:
//   DGS-1250-28X: one untagged VLAN per port, so the change is accepted only as one
//     request (PVID, old VLAN, new VLAN together); it then answers undoFailed although
//     the change is applied.
//   DGS-1210-10/ME: rejects that request but accepts the same change step by step.
// The answer of a SET is therefore never trusted: the port is read back, and if it is
// not in the expected state the original membership is restored.
public sealed class VlanControl(SnmpClient read, SnmpClient write) {
    private const string Static = "1.3.6.1.2.1.17.7.1.4.3.1", Pvid = "1.3.6.1.2.1.17.7.1.4.5.1.1",
        BasePortIfIndex = "1.3.6.1.2.1.17.1.4.1.2", Fdb = "1.3.6.1.2.1.17.7.1.2.2.1.2", OperStatus = "1.3.6.1.2.1.2.2.1.8";
    private const int Active = 1, CreateAndGo = 4, CreateAndWait = 5;

    private sealed record State(byte[] EgressFrom, byte[] UntaggedFrom, byte[] EgressTo, byte[] UntaggedTo, int Pvid);

    // Creates the VLAN with no member ports if it does not exist yet.
    public async Task EnsureVlan(int vlan, string name, CancellationToken ct) {
        if (await RowStatus(vlan, ct) == Active) return;
        if (await RowStatus(vlan, ct) is null) {
            try { await write.Set([new(Oid($"{Static}.5.{vlan}"), new Integer32(CreateAndGo))], ct); }
            catch (OperationException) { await TrySet(ct, (Oid($"{Static}.5.{vlan}"), new Integer32(CreateAndWait))); }
        }
        await TrySet(ct, (Oid($"{Static}.1.{vlan}"), new OctetString(name)));
        if (await RowStatus(vlan, ct) != Active) await TrySet(ct, (Oid($"{Static}.5.{vlan}"), new Integer32(Active)));
        if (await RowStatus(vlan, ct) != Active) throw new OperationException($"Свич не создал VLAN {vlan} для карантина. Создайте его вручную (без портов).");
    }

    // Moves an access port (untagged member, PVID) from one VLAN to another.
    public async Task MoveAccessPort(int ifIndex, int from, int to, CancellationToken ct) {
        var port = await BridgePort(ifIndex, ct);
        var original = await ReadState(port, from, to, ct);
        if (!Has(original.UntaggedFrom, port) || original.Pvid != from)
            throw new OperationException($"Порт не находится в VLAN {from} без тега (PVID {original.Pvid}). Состояние изменилось — обновите данные.");
        var target = original with {
            EgressFrom = With(original.EgressFrom, port, false), UntaggedFrom = With(original.UntaggedFrom, port, false),
            EgressTo = With(original.EgressTo, port, true), UntaggedTo = With(original.UntaggedTo, port, true), Pvid = to };
        if (await Apply(port, from, to, target, ct)) return;
        var restored = await Apply(port, from, to, original, ct);
        throw new OperationException(restored
            ? $"Свич не принял перевод порта из VLAN {from} в VLAN {to}. Исходный VLAN сохранён."
            : $"Свич не принял перевод порта из VLAN {from} в VLAN {to}, и вернуть исходное состояние не удалось. Проверьте VLAN порта на свиче.");
    }

    // Link state and MAC addresses learned in one VLAN, for a few ports.
    public async Task<Dictionary<int, PortObservation>> Observe(IReadOnlyCollection<int> ifIndexes, int vlan, CancellationToken ct) {
        var oper = await read.Get(ifIndexes.Select(i => $"{OperStatus}.{i}"), ct);
        var bridge = (await read.Walk(BasePortIfIndex, ct)).ToDictionary(v => int.Parse(v.Id.ToString().Split('.')[^1]), v => SnmpClient.Int(v.Data));
        List<Variable> fdb;
        // On D-Link the filtering database id equals the VLAN id.
        try { fdb = await read.Walk($"{Fdb}.{vlan}", ct); } catch (OperationException) { fdb = []; }
        var result = new Dictionary<int, PortObservation>();
        foreach (var (index, i) in ifIndexes.Select((x, i) => (x, i))) {
            var state = i < oper.Count && oper[i].Data is Integer32 status ? Services.SnmpAdapter.OperStatus(status.ToInt32()) : "unknown";
            var macs = fdb.Where(e => bridge.GetValueOrDefault(SnmpClient.Int(e.Data)) == index)
                .Select(e => string.Join(":", e.Id.ToString().Split('.').TakeLast(6).Select(x => int.Parse(x).ToString("X2")))).Distinct().ToList();
            result[index] = new(state, macs);
        }
        return result;
    }

    private async Task<bool> Apply(int port, int from, int to, State goal, CancellationToken ct) {
        // 1. Everything in one request (DGS-1250). The order matters to some agents.
        await TrySet(ct, (Oid($"{Pvid}.{port}"), new Gauge32((uint)goal.Pvid)),
            (Oid($"{Static}.2.{from}"), new OctetString(goal.EgressFrom)), (Oid($"{Static}.4.{from}"), new OctetString(goal.UntaggedFrom)),
            (Oid($"{Static}.2.{to}"), new OctetString(goal.EgressTo)), (Oid($"{Static}.4.{to}"), new OctetString(goal.UntaggedTo)));
        if (Matches(await ReadState(port, from, to, ct), port, goal)) return true;
        // 2. Step by step (DGS-1210): join the VLAN the port goes to, set PVID, leave the other.
        bool toFrom = Has(goal.UntaggedFrom, port);
        int join = toFrom ? from : to, leave = toFrom ? to : from;
        var now = await ReadState(port, from, to, ct);
        var (egressJoin, untaggedJoin) = toFrom ? (now.EgressFrom, now.UntaggedFrom) : (now.EgressTo, now.UntaggedTo);
        await TrySet(ct, (Oid($"{Static}.2.{join}"), new OctetString(With(egressJoin, port, true))), (Oid($"{Static}.4.{join}"), new OctetString(With(untaggedJoin, port, true))));
        await TrySet(ct, (Oid($"{Pvid}.{port}"), new Gauge32((uint)goal.Pvid)));
        now = await ReadState(port, from, to, ct);
        var (egressLeave, untaggedLeave) = toFrom ? (now.EgressTo, now.UntaggedTo) : (now.EgressFrom, now.UntaggedFrom);
        await TrySet(ct, (Oid($"{Static}.4.{leave}"), new OctetString(With(untaggedLeave, port, false))));
        await TrySet(ct, (Oid($"{Static}.2.{leave}"), new OctetString(With(egressLeave, port, false))));
        return Matches(await ReadState(port, from, to, ct), port, goal);
    }

    private static bool Matches(State s, int port, State goal) =>
        s.Pvid == goal.Pvid && Has(s.EgressFrom, port) == Has(goal.EgressFrom, port) && Has(s.UntaggedFrom, port) == Has(goal.UntaggedFrom, port) &&
        Has(s.EgressTo, port) == Has(goal.EgressTo, port) && Has(s.UntaggedTo, port) == Has(goal.UntaggedTo, port);

    private async Task<State> ReadState(int port, int from, int to, CancellationToken ct) {
        var v = await read.Get([$"{Static}.2.{from}", $"{Static}.4.{from}", $"{Static}.2.{to}", $"{Static}.4.{to}", $"{Pvid}.{port}"], ct);
        byte[] Bits(int i) => i < v.Count && v[i].Data is OctetString o ? o.GetRaw() : throw new OperationException($"Свич не сообщил состав VLAN {(i < 2 ? from : to)}.");
        return new(Bits(0), Bits(1), Bits(2), Bits(3), v.Count > 4 ? SnmpClient.Int(v[4].Data) : 0);
    }

    private async Task<int?> RowStatus(int vlan, CancellationToken ct) {
        var v = await read.Get([$"{Static}.5.{vlan}"], ct);
        return v.Count > 0 && v[0].Data is Integer32 status ? status.ToInt32() : null;
    }

    private async Task<int> BridgePort(int ifIndex, CancellationToken ct) {
        var map = await read.Walk(BasePortIfIndex, ct);
        var entry = map.FirstOrDefault(v => SnmpClient.Int(v.Data) == ifIndex) ?? throw new OperationException("Порт не найден в таблице моста свича.");
        return int.Parse(entry.Id.ToString().Split('.')[^1]);
    }

    // A rejected SET is not an error by itself: the result is checked by reading back.
    private async Task TrySet(CancellationToken ct, params (ObjectIdentifier Oid, ISnmpData Value)[] values) {
        try { await write.Set(values.Select(v => new Variable(v.Oid, v.Value)).ToList(), ct); }
        catch (OperationException ex) when (!ex.Message.StartsWith("Нет ответа SNMP", StringComparison.Ordinal)) { }
    }

    private static ObjectIdentifier Oid(string value) => new(value);
    internal static bool Has(byte[] bits, int port) => (port - 1) / 8 < bits.Length && (bits[(port - 1) / 8] & (128 >> ((port - 1) % 8))) != 0;
    internal static byte[] With(byte[] bits, int port, bool on) {
        var copy = (byte[])bits.Clone(); int i = (port - 1) / 8; byte mask = (byte)(128 >> ((port - 1) % 8));
        if (i >= copy.Length) { if (!on) return copy; Array.Resize(ref copy, i + 1); }
        copy[i] = on ? (byte)(copy[i] | mask) : (byte)(copy[i] & ~mask);
        return copy;
    }
}
