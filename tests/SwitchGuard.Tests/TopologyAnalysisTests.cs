using SwitchGuard.Domain;
using SwitchGuard.Services;
using Xunit;
namespace SwitchGuard.Tests;

public sealed class TopologyAnalysisTests {
    private static Device Switch(string id, int count = 4) => new() { Address = id, Name = id, ChassisId = "chassis-" + id, Complete = true, TopologyComplete = true,
        Ports = Enumerable.Range(1, count).Select(i => new Port { IfIndex = i, Number = i, Name = $"eth1/0/{i}", IfType = 6, Admin = "up", Oper = "up" }).ToList() };
    private static void Cable(Device a, int pa, Device b, int pb, bool reciprocal = true) {
        a.Neighbors.Add(new(pa, a.Ports.Single(p => p.IfIndex == pa).Name, b.Name, b.Ports.Single(p => p.IfIndex == pb).Name, b.ChassisId, "", RemoteKind: "switch"));
        if (reciprocal) Cable(b, pb, a, pa, false);
    }
    [Fact] public void ParallelCablesStayDistinctAndReciprocalRowsAreDeduplicated() {
        var a = Switch("a"); var b = Switch("b"); Cable(a, 1, b, 1); Cable(a, 2, b, 2);
        // D-Link advertises a number instead of ifName in the reverse direction.
        b.Neighbors[0] = b.Neighbors[0] with { RemotePort = "1" };
        var graph = TopologyBuilder.Build([a, b], []);
        Assert.Equal(2, graph.Edges.Count); Assert.Equal(2, Assert.Single(graph.Analysis.Parallel).EdgeIds.Count);
        var circuit = Assert.Single(graph.Analysis.Circuits); Assert.Equal(2, circuit.EdgeIds.Count); Assert.Equal(circuit.NodeIds[0], circuit.NodeIds[^1]);
    }
    [Fact] public void TriangleDetectsOneCircuitWithAllThreePortPairs() {
        var a = Switch("a"); var b = Switch("b"); var c = Switch("c"); Cable(a, 1, b, 1); Cable(b, 2, c, 1); Cable(c, 2, a, 2);
        var graph = TopologyBuilder.Build([a, b, c], []);
        Assert.Empty(graph.Analysis.Parallel); var ring = Assert.Single(graph.Analysis.Circuits);
        Assert.Equal(3, ring.EdgeIds.Count); Assert.Equal(3, ring.NodeIds.Distinct().Count());
        Assert.Equal(graph.Edges.Select(e => e.Id).Order(), ring.EdgeIds.Order());
    }
    [Fact] public void LongChainHasEveryHopAndStopsAtBranches() {
        var a = Switch("a"); var b = Switch("b"); var c = Switch("c"); var d = Switch("d"); var e = Switch("e");
        Cable(a, 1, b, 1); Cable(b, 2, c, 1); Cable(c, 2, d, 1); Cable(c, 3, e, 1);
        var graph = TopologyBuilder.Build([a, b, c, d, e], []);
        Assert.Empty(graph.Analysis.Circuits); Assert.Equal(3, graph.Analysis.Chains.Count);
        Assert.Contains(graph.Analysis.Chains, p => p.EdgeIds.Count == 2);
        Assert.Equal(4, graph.Analysis.Chains.Sum(p => p.EdgeIds.Count));
    }
    [Fact] public void OfflinePeerCannotCreateCurrentParallelPathsOrCircuits() {
        var a = Switch("a"); var b = Switch("b") with { Status = "offline" }; Cable(a, 1, b, 1); Cable(a, 2, b, 2);
        var graph = TopologyBuilder.Build([a, b], []);
        Assert.All(graph.Edges, e => Assert.False(e.Confirmed)); Assert.Empty(graph.Analysis.Circuits); Assert.Empty(graph.Analysis.Parallel);
        Assert.NotEmpty(graph.Analysis.Warnings);
    }
    [Fact] public void MacSeenBehindTwoPortsDoesNotProveParallelCables() {
        var a = Switch("a"); a.Ports[0].Macs.Add(new("02:11:22:33:44:55", 10)); a.Ports[1].Macs.Add(new("02:11:22:33:44:55", 20));
        var graph = TopologyBuilder.Build([a], []);
        Assert.Equal(2, graph.Edges.Count); Assert.Empty(graph.Analysis.Parallel); Assert.Empty(graph.Analysis.Circuits);
        Assert.Equal(2, graph.Analysis.Ports.Count(p => p.State == "mac"));
    }
    [Fact] public void CableBetweenTwoPortsOfSameSwitchIsOneClosedCircuit() {
        var a = Switch("a"); Cable(a, 1, a, 2);
        var graph = TopologyBuilder.Build([a], []);
        var edge = Assert.Single(graph.Edges); Assert.NotEqual(edge.SourcePort, edge.TargetPort);
        Assert.Single(Assert.Single(graph.Analysis.Circuits).EdgeIds); Assert.Single(graph.Analysis.Chains);
    }
    [Fact] public void StackedPortsWithSameLastNumberAreNotMerged() {
        var a = Switch("a"); var b = Switch("b");
        a.Ports[1] = a.Ports[1] with { Name = "eth2/0/1", Number = 1 };
        b.Ports[1] = b.Ports[1] with { Name = "eth2/0/1", Number = 1 };
        Cable(a, 1, b, 1); Cable(a, 2, b, 2);
        Assert.Equal(2, TopologyBuilder.Build([a, b], []).Edges.Count);
    }
    [Fact] public void CoverageIncludesEveryPortEvenWithoutNeighbor() {
        var a = Switch("a", 28); var b = Switch("b", 10); var c = Switch("c", 6); Cable(a, 1, b, 1);
        a.Ports[1].Admin = "down"; a.Ports[2].Oper = "down";
        var result = TopologyBuilder.Build([a, b, c], []).Analysis;
        Assert.Equal(3, result.DevicesChecked); Assert.Equal(44, result.PortsChecked); Assert.Equal(44, result.Ports.Count);
        Assert.Equal(2, result.Ports.Count(p => p.State == "lldp")); Assert.Contains(result.Ports, p => p.State == "disabled"); Assert.Contains(result.Ports, p => p.State == "down");
    }
    [Fact] public void DenseGraphCountsAllIndependentCircuitsAndBoundsOutput() {
        var nodes = Enumerable.Range(0, 18).Select(i => new TopologyNode($"n{i}", $"n{i}", "switch", "", "online")).ToList();
        var edges = new List<TopologyEdge>();
        for (var i = 0; i < nodes.Count; i++) for (var j = i + 1; j < nodes.Count; j++) edges.Add(new($"{i}-{j}", nodes[i].Id, nodes[j].Id, $"{j}", $"{i}", "LLDP", true));
        var result = TopologyAnalyzer.Analyze(new(nodes, edges), []);
        Assert.Equal(136, result.IndependentCircuitCount); Assert.Equal(128, result.Circuits.Count); Assert.True(result.CircuitsTruncated);
        Assert.Equal(edges.Count, result.Chains.Sum(p => p.EdgeIds.Count));
    }
    [Fact] public void DiscoveryWorksForUnknownLldpDeviceWithTwoLocalPorts() {
        var a = Switch("a");
        a.Neighbors.AddRange([new(1, "eth1/0/1", "remote", "p1", "unknown-chassis", ""), new(2, "eth1/0/2", "remote", "p2", "unknown-chassis", "")]);
        var graph = TopologyBuilder.Build([a], []);
        Assert.Equal(2, graph.Nodes.Count); Assert.Single(graph.Analysis.Parallel); Assert.Single(graph.Analysis.Circuits);
    }
    [Fact] public void DownPortWithUnexpiredLldpCannotProveCircuit() {
        var a = Switch("a"); var b = Switch("b"); Cable(a, 1, b, 1); Cable(a, 2, b, 2); b.Ports[1].Oper = "down";
        var graph = TopologyBuilder.Build([a, b], []);
        Assert.Single(graph.Edges, e => e.Confirmed); Assert.Empty(graph.Analysis.Circuits);
    }
    [Theory] [InlineData(true)] [InlineData(false)]
    public void KnownSwitchProtectsPortEvenWithMissingCapabilityBitsOrOneSidedLldp(bool forward) {
        var a = Switch("a") with { Model = "DGS-1250-28X", Profile = "dlink1250" }; var b = Switch("b");
        if (forward) Cable(a, 2, b, 1, false); else Cable(b, 1, a, 2, false);
        foreach (var d in new[] { a, b }) for (var i = 0; i < d.Neighbors.Count; i++) d.Neighbors[i] = d.Neighbors[i] with { RemoteKind = "neighbor" };
        var port = a.Ports[1];
        PortPolicy.Evaluate(a, port, new(), new(), DateTimeOffset.UtcNow, [a, b]);
        Assert.True(port.Protected); Assert.False(port.ManualAllowed); Assert.False(port.Candidate);
    }
    [Fact] public void PhoneWithSwitchChassisDoesNotBecomeManualInfrastructureProtection() {
        var a = Switch("a") with { Model = "DGS-1250-28X", Profile = "dlink1250" }; var b = Switch("b");
        a.Neighbors.Add(new(2, a.Ports[1].Name, "GXP1620", "eth0", b.ChassisId, "GXP1620", "EC:74:D7:13:1A:98", "phone"));
        var port = a.Ports[1]; PortPolicy.Evaluate(a, port, new(), new(), DateTimeOffset.UtcNow, [a, b]);
        Assert.True(port.Protected); Assert.True(port.ManualAllowed);
    }
}
