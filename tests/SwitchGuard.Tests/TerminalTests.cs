using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
using SwitchGuard.Services;
using Xunit;
namespace SwitchGuard.Tests;

public sealed class TelnetProtocolTests {
    private static (byte[] Data, byte[] Reply) Feed(TelnetProtocol p, params byte[] input) {
        List<byte> data = [], reply = []; p.Receive(input, data, reply); return ([.. data], [.. reply]);
    }

    [Fact] public void AcceptsEchoAndSuppressGoAheadOnce() {
        var p = new TelnetProtocol();
        Assert.Equal(new byte[] { 255, 253, 1, 255, 253, 3 }, Feed(p, 255, 251, 1, 255, 251, 3).Reply);
        Assert.Empty(Feed(p, 255, 251, 1).Reply); // already on: no answer, no loop
    }

    [Fact] public void RefusesUnknownOptionsOnlyOnce() {
        var p = new TelnetProtocol();
        Assert.Equal(new byte[] { 255, 252, 39 }, Feed(p, 255, 253, 39).Reply);
        Assert.Empty(Feed(p, 255, 253, 39).Reply);
        Assert.Equal(new byte[] { 255, 254, 5 }, Feed(p, 255, 251, 5).Reply);
    }

    [Fact] public void ReportsWindowSizeAndTerminalType() {
        var p = new TelnetProtocol();
        Assert.Empty(p.Resize(132, 40)); // not negotiated yet
        Assert.Equal(new byte[] { 255, 251, 31, 255, 250, 31, 0, 132, 0, 40, 255, 240 }, Feed(p, 255, 253, 31).Reply);
        Assert.Equal(new byte[] { 255, 250, 31, 0, 100, 0, 30, 255, 240 }, p.Resize(100, 30));
        Feed(p, 255, 253, 24);
        var reply = Feed(p, 255, 250, 24, 1, 255, 240).Reply;
        Assert.Equal(new byte[] { 255, 250, 24, 0 }.Concat(Encoding.ASCII.GetBytes("XTERM")).Concat(new byte[] { 255, 240 }), reply);
    }

    [Fact] public void KeepsStateAcrossSegmentsAndUnescapesData() {
        var p = new TelnetProtocol();
        var first = Feed(p, (byte)'A', 255);
        var second = Feed(p, 251, 1, (byte)'B', 255, 255, (byte)'C');
        Assert.Equal("A"u8.ToArray(), first.Data);
        Assert.Equal(new byte[] { (byte)'B', 255, (byte)'C' }, second.Data);
        Assert.Equal(new byte[] { 255, 253, 1 }, second.Reply);
    }

    [Fact] public void EncodesEnterAndEscapesByte255() {
        Assert.Equal("show vlan\r\n"u8.ToArray(), TelnetProtocol.Encode("show vlan\r"));
        Assert.Equal("a\r\nb"u8.ToArray(), TelnetProtocol.Encode("a\r\nb"));
        Assert.Equal(new byte[] { 0xC3, 0xBF }, TelnetProtocol.Encode("ÿ")); // UTF-8 has no raw 255 here
    }
}

public sealed class TerminalLogTests {
    [Fact] public void WritesCleanLinesWithoutEscapeSequences() {
        var dir = Path.Combine(Path.GetTempPath(), "switchguard-tests", Guid.NewGuid().ToString("N"));
        string path;
        using (var log = new TerminalLog(dir, "172.30.99.11", "172.30.99.11:23")) {
            path = log.FilePath;
            log.Write("\x1b[1mDGS:admin#\x1b[0m show swx\b \bitch\r\n");
            log.Write("--More--\r        \rPort 1\r\n\r\n");
            log.Write("[admin@R1] > /ip ad\x1b[K\x1b[2Daddress print\r\n");
        }
        var lines = File.ReadAllLines(path).Where(l => l.StartsWith('[')).Select(l => l[11..]).ToList();
        Assert.Equal(new List<string> { "DGS:admin# show switch", "Port 1", "[admin@R1] > /ip address print" }, lines);
        Assert.StartsWith("172.30.99.11_", Path.GetFileName(path));
    }
}

public sealed class ConsoleServiceTests {
    private static (ConsoleService Service, NetworkManager Manager, Store Store) Create(string? directory = null) {
        var store = new Store(directory ?? Path.Combine(Path.GetTempPath(), "switchguard-tests", Guid.NewGuid().ToString("N")));
        var demo = new DemoAdapter(store);
        var manager = new NetworkManager(store, demo, new(new(store)));
        return (new ConsoleService(manager, store), manager, store);
    }

    [Fact] public async Task DemoProbeAndManualEndpointsArePersisted() {
        var (service, manager, store) = Create();
        await manager.Scan(default);
        var probed = await service.Probe(default);
        Assert.All(probed, c => Assert.Equal("open", c.TelnetState));
        Assert.Contains(probed, c => c.WinBox && c.Address == "172.30.99.1");
        Assert.Equal("http://172.30.99.11/", probed.Single(c => c.Address == "172.30.99.11").WebUrl);

        Assert.Throws<OperationException>(() => service.SetOverride(new("172.30.99.11", "8.8.8.8", null, null)));
        Assert.Throws<OperationException>(() => service.SetOverride(new("172.30.99.11", null, 70000, null)));
        Assert.Throws<OperationException>(() => service.SetOverride(new("172.30.99.11", null, null, "http://user:pw@172.30.99.11/")));
        Assert.Throws<OperationException>(() => service.SetOverride(new("10.0.0.1", null, null, null)));

        var saved = service.SetOverride(new("172.30.99.11", "172.30.99.21", 2323, "172.30.99.21:8080")).Single(c => c.Address == "172.30.99.11");
        Assert.Equal(("172.30.99.21", 2323, "http://172.30.99.21:8080/"), (saved.TelnetHost, saved.TelnetPort, saved.WebUrl));
        Assert.Equal("unknown", saved.TelnetState); // endpoint changed: needs a new check

        var reopened = new ConsoleService(manager, store).Targets().Single(c => c.Address == "172.30.99.11");
        Assert.Equal(2323, reopened.TelnetPort);
        var auto = service.SetOverride(new("172.30.99.11", " ", null, "")).Single(c => c.Address == "172.30.99.11");
        Assert.Equal(("172.30.99.11", 23), (auto.TelnetHost, auto.TelnetPort));
        Assert.Contains(store.AuditLog(), e => e.Action == "console-endpoint");
    }

    [Fact] public void WinBoxIsRefusedInDemoAndPathIsValidated() {
        var (service, _, _) = Create();
        Assert.Throws<OperationException>(() => service.LaunchWinBox("172.30.99.1"));
        Assert.Throws<OperationException>(() => NetworkScope.ValidateSettings(new Settings { WinBoxPath = "notepad.exe" }));
        Assert.Throws<OperationException>(() => NetworkScope.ValidateSettings(new Settings { WinBoxPath = Path.Combine(Path.GetTempPath(), "cmd.exe") }));
        NetworkScope.ValidateSettings(new Settings { WinBoxPath = Path.Combine(Path.GetTempPath(), "winbox64.exe") });
    }

    // Two WebSockets joined by a loopback TCP connection, without an HTTP handshake.
    private static async Task<(WebSocket Server, WebSocket Client, IDisposable Owner)> SocketPair() {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var client = new TcpClient(); var accept = listener.AcceptTcpClientAsync();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var server = await accept; listener.Stop();
        var ws1 = WebSocket.CreateFromStream(server.GetStream(), true, null, TimeSpan.Zero);
        var ws2 = WebSocket.CreateFromStream(client.GetStream(), false, null, TimeSpan.Zero);
        return (ws1, ws2, new Owner(server, client));
    }
    private sealed class Owner(params IDisposable[] items) : IDisposable { public void Dispose() { foreach (var i in items) i.Dispose(); } }

    private static Task Send(WebSocket ws, object message) => ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, default);

    private static async Task<string> ReadUntil(WebSocket ws, Func<string, bool> done, StringBuilder screen, List<JsonElement> messages) {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[65536];
        while (!done(screen.ToString())) {
            var result = await ws.ReceiveAsync(buffer, timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close) { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", default); break; }
            var message = JsonDocument.Parse(buffer.AsMemory(0, result.Count)).RootElement.Clone();
            messages.Add(message);
            if (message.GetProperty("type").GetString() == "data") screen.Append(message.GetProperty("data").GetString());
        }
        return screen.ToString();
    }

    [Fact] public async Task DemoSessionLogsOutputButNotThePassword() {
        var (service, manager, store) = Create();
        await manager.Scan(default);
        var (server, client, owner) = await SocketPair();
        using var pair = owner;
        var run = service.Run(server, "172.30.99.11", default);
        var screen = new StringBuilder(); var messages = new List<JsonElement>();
        await ReadUntil(client, s => s.Contains("UserName:"), screen, messages);
        Assert.True(service.Status().Active);
        Assert.Contains(messages, m => m.GetProperty("type").GetString() == "status" && m.GetProperty("state").GetString() == "connected");
        await Send(client, new { type = "resize", cols = 120, rows = 40 });
        await Send(client, new { type = "input", data = "admin\r" });
        await ReadUntil(client, s => s.Contains("PassWord:"), screen, messages);
        await Send(client, new { type = "input", data = "Secret-123\r" });
        await ReadUntil(client, s => s.Contains("admin#"), screen, messages);
        await Send(client, new { type = "input", data = "show switch\r" });
        await ReadUntil(client, s => s.Contains("System Name"), screen, messages);
        await Send(client, new { type = "input", data = "logout\r" });
        await ReadUntil(client, _ => false, screen, messages);
        await run;

        Assert.DoesNotContain("Secret-123", screen.ToString());
        Assert.Contains(messages, m => m.GetProperty("type").GetString() == "closed");
        Assert.False(service.Status().Active);
        var file = Directory.GetFiles(service.LogDirectory).Single();
        var text = File.ReadAllText(file);
        Assert.Contains("show switch", text);
        Assert.Contains("System Name", text);
        Assert.DoesNotContain("Secret-123", text);
        Assert.Contains("Сессия закрыта: Устройство закрыло соединение", text);
        Assert.Equal(2, store.AuditLog().Count(e => e.Action == "terminal"));
    }

    [Fact] public async Task NewConsoleClosesThePreviousOne() {
        var (service, manager, _) = Create();
        await manager.Scan(default);
        var (server1, client1, owner1) = await SocketPair(); using var o1 = owner1;
        var (server2, client2, owner2) = await SocketPair(); using var o2 = owner2;
        var first = service.Run(server1, "172.30.99.11", default);
        var screen1 = new StringBuilder(); var messages1 = new List<JsonElement>();
        await ReadUntil(client1, s => s.Contains("UserName:"), screen1, messages1);
        var second = service.Run(server2, "172.30.99.1", default);
        await ReadUntil(client1, _ => false, screen1, messages1);
        await first;
        var closed = messages1.Single(m => m.GetProperty("type").GetString() == "closed");
        Assert.Equal("Открыта консоль другого устройства", closed.GetProperty("reason").GetString());
        await ReadUntil(client2, s => s.Contains("Login:"), new StringBuilder(), []);
        Assert.Equal("172.30.99.1", service.Status().Address);
        service.Reset();
        await second;
        Assert.False(service.Status().Active);
    }

    [Fact] public async Task UnknownDeviceIsReportedToThePage() {
        var (service, _, _) = Create();
        var (server, client, owner) = await SocketPair(); using var pair = owner;
        var run = service.Run(server, "172.30.99.200", default);
        var messages = new List<JsonElement>();
        await ReadUntil(client, _ => false, new StringBuilder(), messages);
        await run;
        Assert.Equal("error", messages.Single().GetProperty("type").GetString());
        Assert.False(service.Status().Active);
    }
}
