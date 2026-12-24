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
    // Devices added by discovery (profile observe) that do not answer for this long are
    // removed from the list automatically; 0 keeps them forever.
    public int ForgetDiscoveredHours { get; init; } = 24;
    // How "close port" works: "quarantine" moves the port into an isolated VLAN, so a
    // device plugged in later is still seen (link, MAC); "shutdown" disables the port.
    public string ClosePortMode { get; init; } = "quarantine";
    // Isolated VLAN for closed ports. It must not be carried on any uplink.
    public int QuarantineVlan { get; init; } = 999;
    // Full path to winbox.exe for the "Open in WinBox" button; empty disables it.
    public string WinBoxPath { get; init; } = "";
    // Traffic counters of up ports are read this often (one small request per switch),
    // independent of the full poll; 0 turns live load sampling off.
    public int TrafficSampleSeconds { get; init; } = 10;
    // A port loaded above this share of its link speed for a minute is reported.
    public int HighLoadPercent { get; init; } = 80;
    // Input errors (CRC, alignment) above this count in 5 minutes mark a cable problem.
    public int ErrorThreshold { get; init; } = 10;
    // Telegram: the bot token lives in secrets.json; the chat id and events are settings.
    public bool TelegramEnabled { get; init; }
    public string TelegramChatId { get; init; } = "";
    public List<string> TelegramEvents { get; init; } = [.. NotificationKinds.All];
}
public static class NotificationKinds {
    public const string Quarantine = "quarantine", NewDevice = "new-device", DeviceDown = "device-down", DeviceUp = "device-up",
        PortErrors = "port-errors", HighLoad = "high-load", CableFault = "cable-fault", LinkFlaps = "link-flaps";
    public static readonly string[] All = [Quarantine, NewDevice, DeviceDown, DeviceUp, PortErrors, LinkFlaps, HighLoad, CableFault];
}
// One event for external channels (Telegram). Key de-duplicates repeats within a cooldown.
public sealed record Notification(string Kind, string Text, DateTimeOffset At, string Key = "");
// Counters of one port read by the live load sampler.
public sealed record PortCounters(long InOctets, long OutOctets, long InErrors, long OutErrors, string Oper, long? FcsErrors = null, string Duplex = "");
// Load of one port at one moment (bits per second) and the input errors since the previous sample.
public sealed record TrafficSample(DateTimeOffset At, long InBps, long OutBps, long Errors = 0);
// A port symptom that usually means a bad cable, connector or negotiation.
public sealed record PortIssue(string Address, string DeviceName, string Port, int IfIndex, string Kind, string Severity, string Text, DateTimeOffset Since);
public sealed record ErrorEvent(DateTimeOffset At, long Count);
public sealed record CablePair(int Pair, string Status, int? LengthM);
// Result of the switch's built-in cable diagnostics (TDR) on one port.
public sealed record CableTest(string Address, string DeviceName, string Port, int IfIndex, DateTimeOffset At, bool LinkUp, List<CablePair> Pairs, string Summary, bool Fault) {
    public int? LengthM { get; init; }
    public string Source { get; init; } = "";
}
public sealed record CableTestRequest(string Address, int IfIndex, bool ConfirmActive = false);
// Manual console endpoints of one device. Null fields fall back to auto-detection.
public sealed record ConsoleOverride(string? TelnetHost = null, int? TelnetPort = null, string? WebUrl = null);
// Result of the last TCP check of a device's management services; null means not checked.
public sealed record ConsoleProbe(bool? Telnet, bool? Http, bool? Https, DateTimeOffset? CheckedAt, string? Error = null);
public sealed record ConsoleTarget {
    public string Address { get; init; } = "";
    public string Name { get; init; } = "";
    public string Model { get; init; } = "";
    public string Profile { get; init; } = "observe";
    public string Status { get; init; } = "unknown";
    public ConsoleProbe Probe { get; init; } = new(null, null, null, null);
    public ConsoleOverride? Override { get; init; }
    public string TelnetHost { get; init; } = "";
    public int TelnetPort { get; init; } = 23;
    // Telnet status of the endpoint actually used: open, closed, unknown, manual.
    public string TelnetState { get; init; } = "unknown";
    public string WebUrl { get; init; } = "";
    public bool WinBox { get; init; }
}
public sealed record ConsoleOverrideRequest(string Address, string? TelnetHost, int? TelnetPort, string? WebUrl);
public sealed record TerminalStatus(bool Active, string Address = "", string Name = "", string Endpoint = "", DateTimeOffset? Since = null, string LogFile = "");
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
    // Load in percent of the link speed (the larger direction); null before two samples.
    public int? LoadPercent { get; set; }
    // EtherLike-MIB: FCS (CRC) errors and duplex; empty/null when the switch does not report them.
    public long? FcsErrors { get; set; }
    public string Duplex { get; set; } = "";
    // Short text of the worst current cable/port symptom, empty when healthy.
    public string Issue { get; set; } = "";
    public bool Protected { get; set; }
    // Closed by moving it into the quarantine VLAN (PVID = quarantine VLAN).
    public bool Quarantined { get; set; }
    // VLAN the port returns to when it is opened again.
    public int? QuarantineFrom { get; set; }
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
    // Quarantine: the access VLAN before closing, and the current connection episode.
    // The link and MACs present at the moment of closing are the baseline (no alert).
    public int? OriginalVlan { get; set; }
    public bool QuarantineLink { get; set; }
    public List<string> QuarantineMacs { get; set; } = [];
    public long? QuarantineAlertId { get; set; }
    public long LastInOctets { get; set; }
    public long LastOutOctets { get; set; }
    public DateTimeOffset? LastCounterAt { get; set; }
    // Live sampler: last error counters and link state, recent error/flap events.
    public long? LastErrors { get; set; }
    public string LastOper { get; set; } = "";
    public List<DateTimeOffset> LinkChanges { get; set; } = [];
    public List<ErrorEvent> ErrorEvents { get; set; } = [];
    public long? LastFcs { get; set; }
    public string LastDuplex { get; set; } = "";
    public DateTimeOffset? HighLoadSince { get; set; }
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
    // "new-device": a new MAC on an open client port; "quarantine": something was
    // plugged into a closed (quarantined) port.
    public string Kind { get; init; } = "new-device";
}
// Link and MAC addresses of one port, read without a full poll.
public sealed record PortObservation(string Oper, List<string> Macs);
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
    public Rediscovery? Rediscovery { get; set; }
}
// Result of a full rescan: new devices added and listed devices that did not answer.
public sealed record Rediscovery(DateTimeOffset At, List<string> Added, List<MissingDevice> Missing);
public sealed record MissingDevice(string Address, string Name, string Profile, DateTimeOffset? LastSeen, bool Discovered);
public sealed record RemoveDevicesRequest(List<string> Addresses);
public sealed class OperationException(string message, string code = "invalid_operation") : Exception(message) { public string Code { get; } = code; }
