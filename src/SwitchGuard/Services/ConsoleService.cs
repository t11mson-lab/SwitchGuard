using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
namespace SwitchGuard.Services;

// Device consoles: where to reach Telnet and the web interface, one interactive Telnet
// session at a time (bridged to the browser over a WebSocket) and launching WinBox.
// Every connection goes only to addresses inside the stand range, from the stand interface.
public sealed class ConsoleService {
    private const string OverridesKey = "console-overrides";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2), ConnectTimeout = TimeSpan.FromSeconds(10);
    private readonly NetworkManager manager;
    private readonly Store store;
    private readonly TimeProvider clock;
    private readonly object sync = new();
    private readonly Dictionary<string, ConsoleProbe> probes = [];
    private readonly Dictionary<string, ConsoleOverride> overrides;
    private readonly SemaphoreSlim probeGate = new(1, 1);
    private Session? current;
    public string LogDirectory { get; }

    public ConsoleService(NetworkManager manager, Store store, TimeProvider? clock = null) {
        this.manager = manager; this.store = store; this.clock = clock ?? TimeProvider.System;
        overrides = store.Read<Dictionary<string, ConsoleOverride>>(OverridesKey) ?? [];
        LogDirectory = Path.Combine(store.DirectoryPath, "terminal-logs");
    }

    private static bool IsMikroTik(Target target, Device? device) => target.Profile == "router" ||
        device is not null && (device.Model.Contains("MikroTik", StringComparison.OrdinalIgnoreCase) || device.Model.Contains("RouterOS", StringComparison.OrdinalIgnoreCase));

    private (string Host, int Port) EndpointLocked(string address) =>
        overrides.TryGetValue(address, out var o) ? (o.TelnetHost ?? address, o.TelnetPort ?? 23) : (address, 23);

    public List<ConsoleTarget> Targets() {
        var settings = manager.Settings; var devices = manager.Snapshot.Devices;
        lock (sync) return settings.Targets.Select(t => {
            var device = devices.FirstOrDefault(d => d.Address == t.Address);
            var probe = probes.GetValueOrDefault(t.Address) ?? new(null, null, null, null);
            var manual = overrides.GetValueOrDefault(t.Address);
            var (host, port) = EndpointLocked(t.Address);
            return new ConsoleTarget {
                Address = t.Address, Name = device?.Name is { Length: > 0 } name ? name : t.Address, Model = device?.Model ?? "", Profile = t.Profile,
                Status = device?.Status ?? "unknown", Probe = probe, Override = manual, TelnetHost = host, TelnetPort = port,
                TelnetState = probe.Telnet switch { true => "open", false => "closed", _ => "unknown" },
                WebUrl = manual?.WebUrl ?? (probe.Http == true ? $"http://{t.Address}/" : probe.Https == true ? $"https://{t.Address}/" : ""),
                WinBox = IsMikroTik(t, device)
            };
        }).ToList();
    }

    // Short TCP checks of Telnet (the endpoint in use), HTTP and HTTPS. Nothing is sent.
    public async Task<List<ConsoleTarget>> Probe(CancellationToken ct) {
        if (!await probeGate.WaitAsync(0, ct)) return Targets();
        try {
            var settings = manager.Settings; var now = clock.GetUtcNow();
            if (settings.Mode == "demo") {
                lock (sync) foreach (var t in settings.Targets) probes[t.Address] = new(true, true, false, now);
                return Targets();
            }
            NetworkScope.ValidateBinding(settings);
            var local = IPAddress.Parse(settings.LocalAddress);
            await Parallel.ForEachAsync(settings.Targets, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (t, token) => {
                (string Host, int Port) endpoint; lock (sync) endpoint = EndpointLocked(t.Address);
                ConsoleProbe result;
                try {
                    var telnetHost = NetworkScope.TargetAddress(endpoint.Host, settings.DiscoveryCidr);
                    var webHost = NetworkScope.TargetAddress(t.Address, settings.DiscoveryCidr);
                    var checks = await Task.WhenAll(Reachable(local, telnetHost, endpoint.Port, token), Reachable(local, webHost, 80, token), Reachable(local, webHost, 443, token));
                    result = new(checks[0], checks[1], checks[2], clock.GetUtcNow());
                } catch (OperationException ex) { result = new(null, null, null, clock.GetUtcNow(), ex.Message); }
                lock (sync) probes[t.Address] = result;
            });
            return Targets();
        } finally { probeGate.Release(); }
    }

    private static async Task<bool> Reachable(IPAddress local, IPAddress remote, int port, CancellationToken ct) {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(ProbeTimeout);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try { socket.Bind(new IPEndPoint(local, 0)); await socket.ConnectAsync(new IPEndPoint(remote, port), timeout.Token); return true; }
        catch (SocketException) { return false; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    public List<ConsoleTarget> SetOverride(ConsoleOverrideRequest request) {
        var settings = manager.Settings;
        if (!settings.Targets.Any(t => t.Address == request.Address)) throw new OperationException("Устройство не найдено в списке устройств.");
        var host = Blank(request.TelnetHost);
        if (host is not null) host = NetworkScope.TargetAddress(host, settings.DiscoveryCidr).ToString();
        if (request.TelnetPort is < 1 or > 65535) throw new OperationException("Порт Telnet должен быть от 1 до 65535.");
        var url = Blank(request.WebUrl) is { } raw ? WebUrl(raw, settings) : null;
        var value = host is null && request.TelnetPort is null && url is null ? null : new ConsoleOverride(host, request.TelnetPort, url);
        lock (sync) {
            if (value is null) overrides.Remove(request.Address); else overrides[request.Address] = value;
            probes.Remove(request.Address);
            store.Save(OverridesKey, overrides);
        }
        store.Audit("console-endpoint", request.Address, "", value is null ? "Адреса консоли: автоопределение" :
            $"Адреса консоли заданы вручную: Telnet {host ?? request.Address}:{request.TelnetPort ?? 23}{(url is null ? "" : " · веб " + url)}", "success", settings.Mode);
        return Targets();
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string WebUrl(string value, Settings settings) {
        if (!value.Contains("://", StringComparison.Ordinal)) value = "http://" + value;
        if (value.Length > 200 || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo != "")
            throw new OperationException("Адрес веб-консоли: http:// или https:// и IP устройства, например http://172.30.99.11/.");
        NetworkScope.TargetAddress(uri.Host, settings.DiscoveryCidr);
        return uri.ToString();
    }

    public TerminalStatus Status() {
        lock (sync) return current is { } s ? new(true, s.Address, s.Name, s.Endpoint, s.Since, s.LogFile) : new(false);
    }

    public void Reset() { Session? s; lock (sync) s = current; s?.Stop("Сессия сброшена"); }

    public void LaunchWinBox(string address) {
        var settings = manager.Settings;
        if (settings.Mode == "demo") throw new OperationException("В демо-режиме нет реального MikroTik. WinBox доступен при работе с оборудованием.");
        var target = settings.Targets.FirstOrDefault(t => t.Address == address) ?? throw new OperationException("Устройство не найдено в списке устройств.");
        if (!IsMikroTik(target, manager.Snapshot.Devices.FirstOrDefault(d => d.Address == address))) throw new OperationException("WinBox открывается только для MikroTik (профиль router).");
        var path = settings.WinBoxPath;
        if (path == "") throw new OperationException("Укажите путь к WinBox в настройках.");
        if (!File.Exists(path)) throw new OperationException($"WinBox не найден: {path}. Проверьте путь в настройках.");
        string host; lock (sync) host = EndpointLocked(address).Host;
        NetworkScope.TargetAddress(host, settings.DiscoveryCidr);
        var info = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path) ?? "" };
        info.ArgumentList.Add(host);
        try { using var process = Process.Start(info); }
        catch (Win32Exception ex) { throw new OperationException("Не удалось запустить WinBox: " + ex.Message); }
        store.Audit("winbox", address, "", $"Запущен WinBox для {host}", "success", settings.Mode);
    }

    // Runs one terminal session over an accepted WebSocket. Opening a session closes
    // the previous one: there is only one console. Errors are reported to the page.
    public async Task Run(WebSocket socket, string address, CancellationToken aborted) {
        var sendGate = new SemaphoreSlim(1, 1);
        async Task Send(object message) {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Store.Json);
            await sendGate.WaitAsync(CancellationToken.None);
            try { if (socket.State == WebSocketState.Open) await socket.SendAsync(bytes, WebSocketMessageType.Text, true, aborted); }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException) { }
            finally { sendGate.Release(); }
        }
        var settings = manager.Settings;
        Session? session = null; Stream? stream = null; TerminalLog? log = null; string reason = "";
        try {
            var target = settings.Targets.FirstOrDefault(t => t.Address == address) ?? throw new OperationException("Устройство не найдено в списке устройств.");
            var device = manager.Snapshot.Devices.FirstOrDefault(d => d.Address == address);
            var name = device?.Name is { Length: > 0 } n ? n : address;
            (string Host, int Port) endpoint; lock (sync) endpoint = EndpointLocked(address);
            var label = $"{endpoint.Host}:{endpoint.Port}";
            session = new(address, name, label, clock.GetUtcNow(), CancellationTokenSource.CreateLinkedTokenSource(aborted));
            Session? previous; lock (sync) { previous = current; current = session; }
            previous?.Stop("Открыта консоль другого устройства");
            await Send(new { type = "status", state = "connecting", address, name, endpoint = label });
            stream = settings.Mode == "demo" ? new DemoConsole(address, name, device?.Model ?? "", target.Profile) : await Connect(settings, endpoint.Host, endpoint.Port, session.Token);
            log = new TerminalLog(LogDirectory, address, label, clock);
            session.LogFile = log.FileName;
            store.Audit("terminal", address, "", $"Открыта сессия Telnet {label} · журнал {log.FileName}", "success", settings.Mode);
            await Send(new { type = "status", state = "connected", address, name, endpoint = label, logFile = log.FileName, since = session.Since });

            var protocol = new TelnetProtocol(); var writeGate = new SemaphoreSlim(1, 1); var token = session.Token; var link = stream;
            async Task Write(byte[] bytes) {
                if (bytes.Length == 0) return;
                await writeGate.WaitAsync(token);
                try { await link.WriteAsync(bytes, token); await link.FlushAsync(token); } finally { writeGate.Release(); }
            }
            var reading = Pump(link, protocol, log, Send, Write, token);
            var writing = Input(socket, protocol, Write, aborted);
            var first = await Task.WhenAny(reading, writing);
            session.Stop(first == reading ? "Устройство закрыло соединение" : "Окно терминала закрыто");
            await reading;
            reason = session.Reason ?? "";
            await Send(new { type = "closed", reason });
            if (socket.State == WebSocketState.Open) { try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None); } catch (Exception ex) when (ex is WebSocketException or IOException) { } }
            await Task.WhenAny(writing, Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None));
        } catch (OperationException ex) {
            reason = ex.Message;
            await Send(new { type = "error", message = ex.Message });
            store.Audit("terminal", address, "", ex.Message, "failed", settings.Mode);
            if (socket.State == WebSocketState.Open) { try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "failed", CancellationToken.None); } catch (Exception e) when (e is WebSocketException or IOException) { } }
        } finally {
            if (session is not null) { lock (sync) if (current == session) current = null; session.Stop(null); }
            if (log is not null) {
                log.Note("Сессия закрыта: " + reason); log.Dispose();
                store.Audit("terminal", address, "", "Сессия закрыта: " + reason, "success", settings.Mode);
            }
            if (stream is not null) await stream.DisposeAsync();
        }
    }

    private static async Task<Stream> Connect(Settings settings, string host, int port, CancellationToken ct) {
        NetworkScope.ValidateBinding(settings);
        var remote = NetworkScope.TargetAddress(host, settings.DiscoveryCidr);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try {
            socket.Bind(new IPEndPoint(IPAddress.Parse(settings.LocalAddress), 0));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(ConnectTimeout);
            await socket.ConnectAsync(new IPEndPoint(remote, port), timeout.Token);
            return new NetworkStream(socket, ownsSocket: true);
        } catch (SocketException) {
            socket.Dispose();
            throw new OperationException($"Telnet {host}:{port} недоступен: устройство отклонило соединение или не отвечает. Проверьте, включён ли Telnet, или задайте адрес вручную.");
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            socket.Dispose();
            throw new OperationException($"Telnet {host}:{port} не ответил за {ConnectTimeout.TotalSeconds:0} секунд.");
        } catch { socket.Dispose(); throw; }
    }

    // Device → page. Returns when the device closes the connection or the session stops.
    private static async Task Pump(Stream device, TelnetProtocol protocol, TerminalLog log, Func<object, Task> send, Func<byte[], Task> write, CancellationToken ct) {
        var buffer = new byte[8192]; var decoder = new UTF8Encoding(false).GetDecoder();
        try {
            while (true) {
                var read = await device.ReadAsync(buffer, ct);
                if (read == 0) return;
                List<byte> data = new(read), reply = [];
                lock (protocol) protocol.Receive(buffer.AsSpan(0, read), data, reply);
                if (reply.Count > 0) await write([.. reply]);
                if (data.Count == 0) continue;
                var bytes = data.ToArray(); var chars = new char[decoder.GetCharCount(bytes, 0, bytes.Length)];
                var text = new string(chars, 0, decoder.GetChars(bytes, 0, bytes.Length, chars, 0));
                if (text.Length == 0) continue;
                log.Write(text);
                await send(new { type = "data", data = text });
            }
        } catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
    }

    // Page → device: {type:"input", data} keystrokes and {type:"resize", cols, rows}.
    private static async Task Input(WebSocket socket, TelnetProtocol protocol, Func<byte[], Task> write, CancellationToken ct) {
        var buffer = new byte[16384]; using var message = new MemoryStream();
        try {
            while (socket.State == WebSocketState.Open) {
                var result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) return;
                message.Write(buffer, 0, result.Count);
                if (message.Length > 65536) return;
                if (!result.EndOfMessage) continue;
                var payload = message.ToArray(); message.SetLength(0);
                if (result.MessageType != WebSocketMessageType.Text) continue;
                byte[] bytes;
                try {
                    using var json = JsonDocument.Parse(payload); var root = json.RootElement;
                    var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                    if (type == "input" && root.TryGetProperty("data", out var d) && d.GetString() is { Length: > 0 and <= 16384 } text) bytes = TelnetProtocol.Encode(text);
                    else if (type == "resize" && root.TryGetProperty("cols", out var c) && root.TryGetProperty("rows", out var r) && c.TryGetInt32(out var cols) && r.TryGetInt32(out var rows)) { lock (protocol) bytes = protocol.Resize(cols, rows); }
                    else continue;
                } catch (Exception ex) when (ex is JsonException or InvalidOperationException) { continue; }
                await write(bytes);
            }
        } catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or SocketException or ObjectDisposedException) { }
    }

    private sealed class Session(string address, string name, string endpoint, DateTimeOffset since, CancellationTokenSource cancellation) {
        public string Address => address;
        public string Name => name;
        public string Endpoint => endpoint;
        public DateTimeOffset Since => since;
        public string LogFile { get; set; } = "";
        public string? Reason { get; private set; }
        public CancellationToken Token => cancellation.Token;
        public void Stop(string? reason) {
            lock (this) Reason ??= reason;
            try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
        }
    }
}
