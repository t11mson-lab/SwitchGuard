namespace SwitchGuard.Domain;

public sealed record Target(string Address, string Profile = "observe");
public sealed record Settings {
    public string Mode { get; init; } = "demo";
    public int ScanIntervalSeconds { get; init; } = 60;
    public int DiscoveryIntervalSeconds { get; init; } = 300;
    public bool AutomaticReadAccess { get; init; } = true;
    public int InactiveMinutes { get; init; } = 30;
    public int RequiredDownObservations { get; init; } = 3;
    public int ManualOpenGraceMinutes { get; init; } = 15;
    public bool AutomationEnabled { get; init; }
    // Dry run evaluates and logs candidates but never sends a write command.
    public bool AutomationDryRun { get; init; } = true;
    public bool SaveConfigAfterChange { get; init; }
    public bool AlertNewDevices { get; init; } = true;
    // Ask client hosts found in ARP for their own name (NetBIOS/mDNS, one datagram each).
    public bool ResolveClientNames { get; init; } = true;
    // Read HOST-RESOURCES-MIB from client computers that run an SNMP agent.
    public bool ReadHostInventory { get; init; } = true;
    public bool NetworkWritesEnabled { get; init; }
    public bool DiscoveryEnabled { get; init; }
    public string DiscoveryCidr { get; init; } = "172.30.99.0/24";
    public string LocalAddress { get; init; } = "";
    public List<Target> Targets { get; init; } = [new("172.30.99.11", "dlink1210"), new("172.30.99.12", "dlink1250"), new("172.30.99.1", "router")];
}
public sealed record MacEntry(string Address, int? Vlan);
public sealed record ArpEntry(string Mac, string Ip, int IfIndex);
public sealed record Neighbor(int LocalIfIndex, string LocalPort, string RemoteName, string RemotePort, string ChassisId, string Description, string RemotePortMac = "", string RemoteKind = "neighbor", string RemotePortDescription = "");
public sealed record Port {
    public int IfIndex { get; init; }
    public int? Number { get; init; }
    public string Name { get; init; } = "";
    public string Alias { get; init; } = "";
    public string MacAddress { get; init; } = "";
    public string Admin { get; set; } = "unknown";
    public string Oper { get; set; } = "unknown";
    public int IfType { get; init; }
    public long SpeedMbps { get; init; }
    public int? Pvid { get; init; }
    public List<int> TaggedVlans { get; init; } = [];
    public List<int> UntaggedVlans { get; init; } = [];
    public List<MacEntry> Macs { get; init; } = [];
    // BRIDGE-MIB dot1dStpPortState; empty when the device does not report STP.
    public string StpState { get; init; } = "";
    // 64-bit interface counters (ifHCInOctets/ifHCOutOctets) and errors; rates are computed between polls.
    public long InOctets { get; init; }
    public long OutOctets { get; init; }
    public long InErrors { get; init; }
    public long OutErrors { get; init; }
    public long? InBps { get; set; }
    public long? OutBps { get; set; }
    public bool Protected { get; set; }
    public string ProtectionReason { get; set; } = "";
    public bool ManualAllowed { get; set; }
    public string ManualBlockReason { get; set; } = "";
    public bool Candidate { get; set; }
    public string Decision { get; set; } = "";
    public int DownObservations { get; set; }
    public DateTimeOffset? DownSince { get; set; }
    public DateTimeOffset? ManualUntil { get; set; }
}
public sealed record Device {
    public string Address { get; init; } = "";
    public string Name { get; init; } = "";
    public string Model { get; init; } = "";
    public string Profile { get; init; } = "observe";
    public string ChassisId { get; init; } = "";
    public string Status { get; set; } = "online";
    public DateTimeOffset? LastSuccess { get; set; }
    public string? Error { get; set; }
    public bool Complete { get; init; }
    public bool TopologyComplete { get; init; }
    public List<string> Warnings { get; init; } = [];
    public List<Port> Ports { get; init; } = [];
    public List<Neighbor> Neighbors { get; init; } = [];
    public List<ArpEntry> Arp { get; init; } = [];
    public bool StpAvailable { get; init; }
    public bool UnsavedChanges { get; init; }
    public DateTimeOffset? LastConfigSave { get; init; }
}
public sealed record PortMemory {
    public bool Excluded { get; set; }
    public DateTimeOffset? ManualUntil { get; set; }
    public DateTimeOffset? DownSince { get; set; }
    public int DownObservations { get; set; }
    public DateTimeOffset? LastObservation { get; set; }
    // MAC → last seen. The first successful observation is a silent baseline.
    public Dictionary<string, DateTimeOffset> KnownMacs { get; set; } = [];
    public bool Baselined { get; set; }
    public DateTimeOffset? DryRunLoggedFor { get; set; }
    public long LastInOctets { get; set; }
    public long LastOutOctets { get; set; }
    public DateTimeOffset? LastCounterAt { get; set; }
}
// Network history of one client MAC (edge ports only).
public sealed record ClientLocation(string Device, string DeviceName, string Port, int IfIndex, int? Vlan, DateTimeOffset FirstSeen, DateTimeOffset LastSeen);
public sealed record ClientRecord {
    public string Mac { get; init; } = "";
    public DateTimeOffset FirstSeen { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    public List<string> Ips { get; set; } = [];
    public List<ClientLocation> Locations { get; set; } = [];
}
public sealed record DiskInfo(string Name, long SizeBytes, long UsedBytes);
// HOST-RESOURCES-MIB snapshot of a client computer.
public sealed record HostInventory {
    public string Source { get; init; } = "SNMP";
    public int? LogicalProcessors { get; init; }
    public long? AvailableMemoryBytes { get; init; }
    public List<string> Notes { get; init; } = [];
    public string Ip { get; init; } = "";
    public DateTimeOffset At { get; init; }
    public string SysName { get; init; } = "";
    public string Description { get; init; } = "";
    public long? UptimeSeconds { get; init; }
    public long? MemoryBytes { get; init; }
    public List<string> Processors { get; init; } = [];
    public int? CpuLoad { get; init; }
    public List<DiskInfo> Disks { get; init; } = [];
    public int? Users { get; init; }
    public int? Processes { get; init; }
    public int SoftwareCount { get; init; }
    public List<string> Software { get; init; } = [];
}
public sealed record InventoryDiagnostic(string Code, string Message, DateTimeOffset? LastAttempt = null, DateTimeOffset? NextAttempt = null, bool Stale = false);
public sealed record ClientView {
    public InventoryDiagnostic? Diagnostic { get; init; }
    public string Mac { get; init; } = "";
    public string Name { get; init; } = "";
    public string NameSource { get; init; } = "";
    public string Ip { get; init; } = "";
    public string Vendor { get; init; } = "";
    public string Os { get; init; } = "";
    public string OsSource { get; init; } = "";
    public string Workgroup { get; init; } = "";
    public string Model { get; init; } = "";
    public bool Online { get; init; }
    public bool ThisComputer { get; init; }
    public ClientRecord? History { get; init; }
    public ClientLocation? Location { get; init; }
    public Port? Port { get; init; }
    public HostInventory? Inventory { get; init; }
}
public sealed record DeviceAlert(long Id, DateTimeOffset At, string Device, string DeviceName, string Port, int IfIndex, string Mac, int? Vlan, string Vendor, string Ip) {
    public bool Acknowledged { get; set; }
}
public sealed record ConfigState(bool Unsaved, DateTimeOffset? LastSaved);
public sealed record LocalEndpoint(string MacAddress, string Name, string Address, string InterfaceName);
public sealed record TopologyNode(string Id, string Label, string Kind, string Detail, string Status, string? DeviceAddress = null) {
    public string Mac { get; init; } = "";
    public string Ip { get; init; } = "";
    public string Vendor { get; init; } = "";
    public string HostName { get; init; } = "";
    public string NameSource { get; init; } = "";
}
public sealed record HostName(string Name, string Source, string Ip, DateTimeOffset At) {
    public string Workgroup { get; init; } = "";
    public string Model { get; init; } = "";
    public string Os { get; init; } = "";
}
public sealed record TopologyEdge(string Id, string Source, string Target, string SourcePort, string TargetPort, string Evidence, bool Confirmed);
public sealed record Topology(List<TopologyNode> Nodes, List<TopologyEdge> Edges) {
    public TopologyAnalysis Analysis { get; init; } = new();
}
public sealed record TopologyPath(string Id, List<string> NodeIds, List<string> EdgeIds) {
    // For circuits: "blocked" (STP breaks it), "loop" (all ports forward), "unknown".
    public string State { get; init; } = "";
    public string Explanation { get; init; } = "";
    public List<PortStp> Ports { get; init; } = [];
}
public sealed record PortStp(string Address, string Device, string Port, string State);
public sealed record ParallelConnection(string Id, string Source, string Target, List<string> EdgeIds);
public sealed record PortCoverage(string Address, string Port, string State, int NeighborCount);
public sealed record TopologyAnalysis {
    public int DevicesChecked { get; init; }
    public int PortsChecked { get; init; }
    public int PhysicalLinks { get; init; }
    public int IndependentCircuitCount { get; init; }
    public bool CircuitsTruncated { get; init; }
    public List<ParallelConnection> Parallel { get; init; } = [];
    public List<TopologyPath> Circuits { get; init; } = [];
    public List<TopologyPath> Chains { get; init; } = [];
    public List<PortCoverage> Ports { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
}
public sealed record AuditEvent(long Id, DateTimeOffset At, string Action, string Device, string Port, string Reason, string Result, string Mode);
public sealed record JobProgress {
    public bool Running { get; init; }
    public int Completed { get; init; }
    public int Total { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public double? DurationSeconds { get; init; }
    public string? Error { get; init; }
}
public sealed record PortCommand(string Address, int IfIndex, bool Open, string Status, DateTimeOffset At, string? Error = null);
public sealed record Snapshot {
    public string Mode { get; init; } = "demo";
    public DateTimeOffset? LastScan { get; set; }
    public bool Scanning { get; set; }
    public JobProgress Poll { get; init; } = new();
    public JobProgress Discovery { get; init; } = new();
    public List<PortCommand> Commands { get; init; } = [];
    public List<DeviceAlert> Alerts { get; set; } = [];
    public List<Device> Devices { get; set; } = [];
    public Topology Topology { get; set; } = new([], []);
    public string? ScanError { get; set; }
}
public sealed class OperationException(string message, string code = "invalid_operation") : Exception(message) { public string Code { get; } = code; }
