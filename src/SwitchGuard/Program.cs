using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
using SwitchGuard.Services;

// A portable EXE may be launched by Explorer or from another working directory.
// Published content belongs to the EXE directory; development uses the project root.
var options = new WebApplicationOptions {
    Args = args,
    ContentRootPath = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")) ? AppContext.BaseDirectory : null
};
var builder = WebApplication.CreateBuilder(options);
var port = int.TryParse(Environment.GetEnvironmentVariable("SWITCHGUARD_PORT"), out var configuredPort) && configuredPort is >= 1024 and <= 65535 ? configuredPort : 5088;
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Services.AddSingleton<Store>(); builder.Services.AddSingleton<CredentialStore>();
builder.Services.AddSingleton<DemoAdapter>(); builder.Services.AddSingleton<SnmpAdapter>(); builder.Services.AddSingleton<NetworkManager>();
builder.Services.AddSingleton<ConsoleService>();
builder.Services.AddHostedService<ScanWorker>();
builder.Services.AddSingleton<TelegramNotifier>(sp => new(sp.GetRequiredService<NetworkManager>(), sp.GetRequiredService<CredentialStore>(), sp.GetRequiredService<ILogger<TelegramNotifier>>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<TelegramNotifier>());
var app = builder.Build();
// Fail visibly at startup if the required native module is missing.
_ = NativeMac.Parse("02:11:22:33:44:55");
var sessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
app.Use(async (context, next) => {
    if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) || context.Request.Host.Host is not ("localhost" or "127.0.0.1" or "::1")) { context.Response.StatusCode = 403; return; }
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    // xterm.js sizes and colours the terminal through <style> elements it creates, so
    // inline styles are allowed; scripts stay limited to the application's own files.
    context.Response.Headers["Content-Security-Policy"] = $"default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self' ws://{context.Request.Host}; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    context.Response.Headers["Cache-Control"] = "no-store";
    if (context.Request.Method is not ("GET" or "HEAD")) {
        var supplied = context.Request.Headers["X-SwitchGuard-Token"].ToString();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(sessionToken))) { context.Response.StatusCode = 403; await context.Response.WriteAsJsonAsync(new { error = "Обновите страницу: сессия управления не подтверждена." }); return; }
        var origin = context.Request.Headers.Origin.ToString();
        if (origin != "" && origin != $"{context.Request.Scheme}://{context.Request.Host}") { context.Response.StatusCode = 403; return; }
    }
    try { await next(); }
    catch (OperationException ex) { context.Response.StatusCode = ex.Code == "confirmation_required" ? 409 : 400; await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = ex.Code }); }
    catch (JsonException) { context.Response.StatusCode = 400; await context.Response.WriteAsJsonAsync(new { error = "Некорректный JSON запроса." }); }
});
app.UseDefaultFiles(); app.UseStaticFiles();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
app.MapGet("/api/session", () => new { token = sessionToken });
app.MapGet("/api/state", (NetworkManager m) => m.Snapshot);
app.MapGet("/api/settings", (NetworkManager m, CredentialStore c) => { var cred = c.Read(); return new { settings = m.Settings, credentials = new { readConfigured = cred.ReadCommunity != "", writeConfigured = cred.WriteCommunity != "", adminConfigured = cred.AdminUser != "", adminUser = cred.AdminUser, hostCommunityConfigured = cred.HostCommunity != "", telegramConfigured = cred.TelegramToken != "", adminLoginRejected = m.AdminLoginRejected }, interfaces = NetworkScope.Interfaces(), vendors = Oui.Count }; });
app.MapPut("/api/settings", async (Settings s, NetworkManager m, CancellationToken ct) => { await m.Configure(s, ct); return Results.Ok(m.Settings); });
app.MapPut("/api/credentials", (CredentialsUpdate value, CredentialStore c, NetworkManager m) => {
    c.Update(value);
    if (value.AdminUser is not null || value.AdminPassword is not null) m.ResetAdminLogin();
    if (value.ReadCommunity is not null || value.WriteCommunity is not null) m.ResetBackoff();
    return Results.Ok(new { saved = true });
});
app.MapGet("/api/audit", (Store s, int? limit, DateTimeOffset? since) => s.AuditLog(Math.Clamp(limit ?? 200, 1, 10000), since));
app.MapPost("/api/devices/save-config", async (DeviceRequest request, NetworkManager m, CancellationToken ct) => { await m.SaveConfig(request.Address, ct); return Results.Ok(m.Snapshot); });
app.MapPost("/api/alerts/ack", async (AlertAck request, NetworkManager m, CancellationToken ct) => { await m.AcknowledgeAlerts(request.Id, ct); return Results.Ok(m.Snapshot); });
app.MapPost("/api/scan", (NetworkManager m) => { m.RequestRefresh(); return Results.Accepted("/api/state", m.Snapshot); });
app.MapPost("/api/ports/action", async (PortAction request, NetworkManager m, CancellationToken ct) => { await m.Write(request.Address, request.IfIndex, request.Open, ct, request.ConfirmActive); return Results.Ok(m.Snapshot); });
app.MapPost("/api/ports/protection", async (ProtectionAction request, NetworkManager m, CancellationToken ct) => { await m.Exclude(request.Address, request.IfIndex, request.Excluded, ct); return Results.Ok(m.Snapshot); });
app.MapPost("/api/demo/simulate", async (Simulation request, NetworkManager m, CancellationToken ct) => { await m.Simulate(request.Address, request.IfIndex, request.Value, ct); return Results.Ok(m.Snapshot); });
app.MapPost("/api/credentials/test", async (NetworkManager m, CancellationToken ct) => Results.Ok(await m.TestAccess(ct)));
app.MapPost("/api/clients/inventory", async (ClientInventoryRequest request, NetworkManager m, CancellationToken ct) => { await m.RetryInventory(request.Mac, ct); return Results.Ok(m.Clients()); });
app.MapGet("/api/clients", (NetworkManager m) => m.Clients());
app.MapGet("/api/export", (NetworkManager m, Store s) => Results.File(JsonSerializer.SerializeToUtf8Bytes(new { exportedAt = DateTimeOffset.UtcNow, state = m.Snapshot, audit = s.AuditLog(1000) }, Store.Json), "application/json", "switchguard-report.json"));
app.MapPost("/api/discovery/rescan", async (NetworkManager m, CancellationToken ct) => Results.Ok(await m.Rediscover(ct)));
app.MapPost("/api/discovery/dismiss", (NetworkManager m) => { m.DismissRediscovery(); return Results.Ok(m.Snapshot); });
app.MapPost("/api/devices/rename", async (RenameRequest request, NetworkManager m, CancellationToken ct) => { await m.RenameDevice(request.Address, request.Name, ct); return Results.Ok(m.Snapshot); });
app.MapPost("/api/devices/remove", (RemoveDevicesRequest request, NetworkManager m) => { m.RemoveDevices(request.Addresses ?? []); return Results.Ok(m.Snapshot); });
app.MapGet("/api/consoles", (ConsoleService c) => c.Targets());
app.MapPost("/api/consoles/probe", async (ConsoleService c, CancellationToken ct) => Results.Ok(await c.Probe(ct)));
app.MapPut("/api/consoles/override", (ConsoleOverrideRequest request, ConsoleService c) => Results.Ok(c.SetOverride(request)));
app.MapPost("/api/consoles/winbox", (DeviceRequest request, ConsoleService c) => { c.LaunchWinBox(request.Address); return Results.Ok(); });
app.MapGet("/api/terminal", (ConsoleService c) => c.Status());
app.MapPost("/api/terminal/reset", (ConsoleService c) => { c.Reset(); return Results.Ok(c.Status()); });
// The WebSocket handshake is a GET, so the token check of the middleware does not apply:
// the page passes the session token in the query and the Origin must be this server.
app.Map("/api/terminal/ws", async (HttpContext context, ConsoleService c) => {
    if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
    var supplied = context.Request.Query["token"].ToString();
    var origin = context.Request.Headers.Origin.ToString();
    if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(sessionToken)) || origin != $"{context.Request.Scheme}://{context.Request.Host}") { context.Response.StatusCode = 403; return; }
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    await c.Run(socket, context.Request.Query["address"].ToString(), context.RequestAborted);
});
app.MapGet("/api/traffic", (NetworkManager m, int? minutes) => m.TrafficOverview(minutes ?? 60));
app.MapGet("/api/traffic/port", (NetworkManager m, string address, int ifIndex, int? minutes) => m.PortTraffic(address, ifIndex, minutes ?? 60));
app.MapPost("/api/ports/cable-test", async (CableTestRequest request, NetworkManager m, CancellationToken ct) => Results.Ok(await m.TestCable(request.Address, request.IfIndex, request.ConfirmActive, ct)));
app.MapGet("/api/telegram", (TelegramNotifier t) => t.Status);
app.MapPost("/api/telegram/test", async (TelegramTestRequest request, TelegramNotifier t, CancellationToken ct) => Results.Ok(new { message = await t.Test(request.ChatId, ct) }));
app.MapPost("/api/telegram/chats", async (TelegramNotifier t, CancellationToken ct) => Results.Ok(await t.FindChats(ct)));
app.MapGet("/api/health", () => Results.Ok(new { status = "ok", nativeModule = true }));
app.Run();
record PortAction(string Address, int IfIndex, bool Open, bool ConfirmActive = false);
record ProtectionAction(string Address, int IfIndex, bool Excluded);
record Simulation(string Address, int? IfIndex, bool Value);
record DeviceRequest(string Address);
record AlertAck(long? Id);
public partial class Program;

record ClientInventoryRequest(string Mac);
record RenameRequest(string Address, string Name);
