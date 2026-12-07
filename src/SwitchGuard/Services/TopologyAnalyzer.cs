using SwitchGuard.Domain;
namespace SwitchGuard.Services;

// Analyze a multigraph: an edge is a cable/port pair, never just a device pair.
// Only current LLDP links participate; FDB sightings cannot prove a circuit.
public static class TopologyAnalyzer {
    public static TopologyAnalysis Analyze(Topology graph, IReadOnlyList<Device> devices) {
        var links = graph.Edges.Where(e => e.Confirmed).OrderBy(e => e.Id, StringComparer.Ordinal).ToList();
        var adjacency = graph.Nodes.ToDictionary(n => n.Id, _ => new List<TopologyEdge>());
        foreach (var e in links) { adjacency[e.Source].Add(e); adjacency[e.Target].Add(e); }
        string Other(TopologyEdge e, string id) => e.Source == id ? e.Target : e.Source;
        var parallel = links.GroupBy(e => string.CompareOrdinal(e.Source, e.Target) <= 0 ? (e.Source, e.Target) : (e.Target, e.Source))
            .Where(g => g.Count() > 1).Select((g, i) => new ParallelConnection($"parallel-{i}", g.Key.Item1, g.Key.Item2, g.Select(e => e.Id).ToList())).ToList();

        // A spanning forest yields a bounded cycle basis, including two-cable
        // parallel paths and a cable between two ports of the same switch.
        var tree = graph.Nodes.ToDictionary(n => n.Id, _ => new List<TopologyEdge>());
        var seen = new HashSet<string>(); var treeEdges = new HashSet<string>();
        foreach (var root in graph.Nodes.OrderBy(n => n.Id, StringComparer.Ordinal)) {
            if (!seen.Add(root.Id)) continue;
            var queue = new Queue<string>(); queue.Enqueue(root.Id);
            while (queue.TryDequeue(out var id)) foreach (var e in adjacency[id]) {
                var next = Other(e, id); if (!seen.Add(next)) continue;
                treeEdges.Add(e.Id); tree[id].Add(e); tree[next].Add(e); queue.Enqueue(next);
            }
        }
        var chords = links.Where(e => !treeEdges.Contains(e.Id)).ToList();
        var circuits = new List<TopologyPath>();
        foreach (var chord in chords.Take(128)) {
            var previous = new Dictionary<string, (string Node, string Edge)>();
            var visited = new HashSet<string> { chord.Source };
            var queue = new Queue<string>(); queue.Enqueue(chord.Source);
            while (queue.TryDequeue(out var id) && !visited.Contains(chord.Target)) foreach (var e in tree[id]) {
                var next = Other(e, id); if (!visited.Add(next)) continue;
                previous[next] = (id, e.Id); queue.Enqueue(next);
            }
            var nodes = new List<string> { chord.Target }; var edges = new List<string>(); var cursor = chord.Target;
            while (cursor != chord.Source) { var step = previous[cursor]; edges.Add(step.Edge); nodes.Add(step.Node); cursor = step.Node; }
            nodes.Reverse(); edges.Reverse(); nodes.Add(chord.Source); edges.Add(chord.Id);
            circuits.Add(StpVerdict(new($"circuit-{circuits.Count}", nodes, edges), graph, devices));
        }

        // Maximal chains stop at a branch or endpoint. Pure rings are covered
        // by the second pass. Each confirmed edge occurs in exactly one chain.
        var chains = new List<TopologyPath>(); var used = new HashSet<string>();
        void Trace(string start, TopologyEdge first) {
            if (used.Contains(first.Id)) return;
            var nodes = new List<string> { start }; var edges = new List<string>(); var node = start; var edge = first;
            while (used.Add(edge.Id)) {
                edges.Add(edge.Id); node = Other(edge, node); nodes.Add(node);
                if (adjacency[node].Count != 2) break;
                var next = adjacency[node].FirstOrDefault(e => !used.Contains(e.Id)); if (next is null) break; edge = next;
            }
            chains.Add(new($"chain-{chains.Count}", nodes, edges));
        }
        foreach (var pair in adjacency.Where(p => p.Value.Count != 2)) foreach (var edge in pair.Value) Trace(pair.Key, edge);
        foreach (var edge in links) Trace(edge.Source, edge);

        var coverage = devices.SelectMany(d => d.Ports.Select(p => {
            var count = d.Neighbors.Count(n => n.LocalIfIndex == p.IfIndex);
            var linked = links.Any(e => e.Source == d.Address && e.SourcePort == p.Name || e.Target == d.Address && e.TargetPort == p.Name);
            var state = d.Status != "online" || !d.Complete ? "unavailable" : p.Admin == "down" ? "disabled" : p.Oper == "down" ? "down" : p.Oper != "up" ? "unavailable" : linked ? "lldp" : p.Macs.Count > 0 ? "mac" : "unidentified";
            return new PortCoverage(d.Address, p.Name, state, count);
        })).ToList();
        var warnings = devices.Where(d => d.Status != "online" || !d.TopologyComplete).Select(d => $"{d.Name}: нет полного свежего набора данных топологии").ToList();
        if (coverage.Any(p => p.State is "unidentified" or "mac")) warnings.Add("На части активных портов нет подтверждённого LLDP-соседа. MAC-таблица показывает видимость, но не доказывает прямой кабель или замкнутую цепь.");
        if (circuits.Any(c => c.State == "loop")) warnings.Insert(0, "Обнаружен контур, в котором все порты пересылают трафик (STP не блокирует ни один порт). Это вероятная сетевая петля.");
        return new() { DevicesChecked = devices.Count(d => d.Status == "online" && d.Complete), PortsChecked = coverage.Count(p => p.State != "unavailable"), PhysicalLinks = links.Count,
            Parallel = parallel, Circuits = circuits, Chains = chains, IndependentCircuitCount = chords.Count, CircuitsTruncated = chords.Count > 128, Ports = coverage, Warnings = warnings };
    }
    // A circuit is broken if STP blocks any port on it. It is an active loop only when
    // every port on every cable is known to forward. Anything else stays "unknown".
    private static TopologyPath StpVerdict(TopologyPath circuit, Topology graph, IReadOnlyList<Device> devices) {
        var ports = new List<PortStp>();
        foreach (var id in circuit.EdgeIds) {
            var e = graph.Edges.First(x => x.Id == id);
            foreach (var (address, name) in new[] { (e.Source, e.SourcePort), (e.Target, e.TargetPort) }) {
                var d = devices.FirstOrDefault(x => x.Address == address);
                var p = d?.Ports.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                // "disabled" on a port with link means STP does not run there: it forwards unprotected.
                var state = p is null ? "" : p.StpState == "disabled" && p.Oper == "up" && p.Admin == "up" ? "stp-off" : p.StpState;
                ports.Add(new(address, d?.Name ?? address, name, state));
            }
        }
        var blocked = ports.Where(p => p.State is "blocking" or "broken" or "listening").ToList();
        if (blocked.Count > 0)
            return circuit with { State = "blocked", Ports = ports, Explanation = "Петли нет: STP блокирует " + string.Join(", ", blocked.Select(p => $"{p.Device} порт {p.Port}")) + "." };
        var unknown = ports.Where(p => p.State is "" or "learning").ToList();
        if (unknown.Count == 0)
            return circuit with { State = "loop", Ports = ports, Explanation = "Все порты контура пересылают трафик" + (ports.Any(p => p.State == "stp-off") ? ", на части портов STP выключен" : "") + ". Вероятна сетевая петля." };
        return circuit with { State = "unknown", Ports = ports, Explanation = "Не хватает данных STP: " + string.Join(", ", unknown.Select(p => $"{p.Device} {p.Port}")) + ". Заблокированных портов среди известных нет." };
    }
}
