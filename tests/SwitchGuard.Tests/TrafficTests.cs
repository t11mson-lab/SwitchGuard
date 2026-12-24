using System.Net;
using System.Text;
using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
using SwitchGuard.Services;
using Xunit;
namespace SwitchGuard.Tests;

// Live load, port/cable health, cable tests and Telegram notifications.
public sealed class TrafficTests {
    private const string Sw2 = "172.30.99.12";
    private static (NetworkManager M, Store S, ManualClock C, List<Notification> Sent) Create() {
        var store = new Store(Path.Combine(Path.GetTempPath(), "switchguard-tests", Guid.NewGuid().ToString("N")));
        var clock = new ManualClock();
        var m = new NetworkManager(store, new(store), new(new(store)), clock);
        var sent = new List<Notification>(); m.Notified += sent.Add;
        return (m, store, clock, sent);
    }
    private static Port Port(NetworkManager m, int number) => m.Snapshot.Devices.Single(d => d.Address == Sw2).Ports.Single(p => p.Number == number);
    private static async Task Samples(NetworkManager m, ManualClock c, int count) {
        for (int i = 0; i < count; i++) { c.AdvanceSeconds(10); await m.SampleTraffic(default); }
    }

    [Fact] public async Task SamplerComputesRatesLoadAndHistory() {
        var (m, _, c, _) = Create();
        await m.Scan(default); await Samples(m, c, 3);
        var phone = Port(m, 5);
        Assert.True(phone.InBps > 0); Assert.NotNull(phone.LoadPercent); Assert.Equal("full", phone.Duplex);
        var view = m.TrafficOverview(15);
        var sw2 = view.Devices.Single(d => d.Address == Sw2);
        Assert.True(sw2.Series.Count >= 3); Assert.True(sw2.InBps > 0);
        Assert.Equal("eth1/0/1", view.Top[0].Port);
        Assert.Equal(3, m.PortTraffic(Sw2, 505, 60).Samples.Count);
        // The demo uplink carries 800–960 Mbit/s on a 1 Gbit link.
        Assert.True(Port(m, 1).LoadPercent >= 80);
        Assert.Contains(view.Issues, i => i.Kind == "load" && i.Port == "eth1/0/1");
    }
    [Fact] public async Task HighLoadIsReportedOnlyAfterAMinute() {
        var (m, _, c, sent) = Create();
        await m.Scan(default); await Samples(m, c, 3);
        Assert.DoesNotContain(sent, n => n.Kind == NotificationKinds.HighLoad);
        await Samples(m, c, 6);
        Assert.Single(sent, n => n.Kind == NotificationKinds.HighLoad);
        await Samples(m, c, 6);
        Assert.Single(sent, n => n.Kind == NotificationKinds.HighLoad);
    }
    [Fact] public async Task GrowingErrorsMarkTheCableOnce() {
        var (m, _, c, sent) = Create();
        await m.Scan(default); await Samples(m, c, 6);
        var pc = Port(m, 15);
        Assert.StartsWith("Ошибки приёма", pc.Issue);
        Assert.Contains(m.TrafficOverview(15).Ports, p => p.IfIndex == 515 && p.RecentErrors >= 10);
        await Samples(m, c, 6);
        var errors = Assert.Single(sent, n => n.Kind == NotificationKinds.PortErrors);
        Assert.Contains("eth1/0/15", errors.Text);
        Assert.Equal("", Port(m, 4).Issue);
    }
    [Fact] public async Task DeviceDownAndBackAreNotified() {
        var (m, _, _, sent) = Create();
        await m.Scan(default);
        await m.Simulate(Sw2, null, false, default);
        var down = Assert.Single(sent, n => n.Kind == NotificationKinds.DeviceDown);
        Assert.Contains(Sw2, down.Text);
        await m.Simulate(Sw2, null, true, default);
        Assert.Single(sent, n => n.Kind == NotificationKinds.DeviceUp);
    }
    [Fact] public async Task CableTestNeedsConfirmationAndReportsFaults() {
        var (m, _, _, sent) = Create();
        await m.Scan(default);
        var ask = await Assert.ThrowsAsync<OperationException>(() => m.TestCable(Sw2, 515, false, default));
        Assert.Equal("confirmation_required", ask.Code);
        var bad = await m.TestCable(Sw2, 515, true, default);
        Assert.True(bad.Fault); Assert.Contains("пара 2 — обрыв на 7 м", bad.Summary);
        Assert.Single(sent, n => n.Kind == NotificationKinds.CableFault);
        Assert.StartsWith("Тест кабеля", Port(m, 15).Issue);
        Assert.Equal(bad, m.PortTraffic(Sw2, 515, 60).LastTest);
        var empty = await m.TestCable(Sw2, 504, false, default);
        Assert.False(empty.Fault); Assert.Contains("не подключён", empty.Summary);
        var farEnd = await m.TestCable(Sw2, 506, false, default);
        Assert.False(farEnd.Fault); Assert.Contains("на другом конце нет устройства", farEnd.Summary);
        // The uplink to LAB-SW1: the test would cut the stand off.
        await Assert.ThrowsAsync<OperationException>(() => m.TestCable(Sw2, 501, true, default));
    }
    [Fact] public void VerdictsForTypicalCables() {
        var d = new Device { Address = "1", Name = "sw", Profile = "dlink1210" };
        var gig = new Port { IfIndex = 3, Name = "3", IfType = 6, SpeedMbps = 1000 };
        Assert.Equal("Кабель исправен, длина около 15 м.", CableDiagnostics.Describe(d, gig, true, [new(1, "ok", 15), new(2, "ok", 15), new(3, "ok", 16), new(4, "ok", 15)], "t").Summary);
        var fast = gig with { SpeedMbps = 100 };
        Assert.False(CableDiagnostics.Describe(d, fast, true, [new(1, "ok", 15), new(2, "ok", 15), new(3, "open", 15), new(4, "open", 15)], "t").Fault);
        var shortPair = CableDiagnostics.Describe(d, gig, true, [new(1, "ok", 15), new(2, "short", 3), new(3, "ok", 15), new(4, "ok", 15)], "t");
        Assert.True(shortPair.Fault); Assert.Contains("пара 2 — замыкание на 3 м", shortPair.Summary);
        // DGS-1250 port 8 on the stand, a patch cord plugged in at one end only.
        var dangling = CableDiagnostics.Describe(d, gig with { Oper = "down" }, false, [new(1, "open", 4), new(2, "open", 4), new(3, "open", 5), new(4, "open", 3)], "t");
        Assert.False(dangling.Fault); Assert.Contains("на другом конце нет устройства", dangling.Summary); Assert.Contains("на 4 м", dangling.Summary);
    }
    [Fact] public void TelegramSettingsAreValidated() {
        var s = new Settings();
        Assert.Throws<OperationException>(() => NetworkScope.ValidateSettings(s with { TelegramEnabled = true }));
        Assert.Throws<OperationException>(() => NetworkScope.ValidateSettings(s with { TelegramChatId = "not a chat" }));
        Assert.Throws<OperationException>(() => NetworkScope.ValidateSettings(s with { TelegramEvents = ["spam"] }));
        NetworkScope.ValidateSettings(s with { TelegramEnabled = true, TelegramChatId = "-1001234567890" });
        NetworkScope.ValidateSettings(s with { TelegramChatId = "@lab_alerts" });
        var store = new Store(Path.Combine(Path.GetTempPath(), "switchguard-tests", Guid.NewGuid().ToString("N")));
        var credentials = new CredentialStore(store);
        Assert.Throws<OperationException>(() => credentials.Update(new(TelegramToken: "12345")));
        credentials.Update(new(TelegramToken: "123456789:AAH8gvXUbqE2gYV0hbkD0ZtFVlrUZ1dVq4c"));
        Assert.Equal("123456789:AAH8gvXUbqE2gYV0hbkD0ZtFVlrUZ1dVq4c", credentials.Read().TelegramToken);
    }

    private sealed class FakeTelegram(Func<HttpRequestMessage, string, (HttpStatusCode, string)> reply) : HttpMessageHandler {
        public readonly List<(string Url, string Body)> Requests = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (Requests) Requests.Add((request.RequestUri!.ToString(), body));
            var (code, json) = reply(request, body);
            return new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
    private const string Token = "123456789:AAH8gvXUbqE2gYV0hbkD0ZtFVlrUZ1dVq4c";
    private static (NetworkManager, TelegramNotifier, FakeTelegram) Telegram(Func<HttpRequestMessage, string, (HttpStatusCode, string)> reply, ManualClock? clock = null) {
        var store = new Store(Path.Combine(Path.GetTempPath(), "switchguard-tests", Guid.NewGuid().ToString("N")));
        var credentials = new CredentialStore(store); credentials.Update(new(TelegramToken: Token));
        var m = new NetworkManager(store, new(store), new(credentials), clock ?? new ManualClock());
        var fake = new FakeTelegram(reply);
        return (m, new TelegramNotifier(m, credentials, null, fake) { ApiBase = "https://telegram.test", BatchDelay = TimeSpan.FromMilliseconds(20) }, fake);
    }
    [Fact] public async Task EnabledEventsAreSentToTheChat() {
        var (m, t, fake) = Telegram((_, _) => (HttpStatusCode.OK, """{"ok":true,"result":{}}"""));
        await m.Configure(m.Settings with { TelegramEnabled = true, TelegramChatId = "4242", TelegramEvents = [NotificationKinds.DeviceDown] }, default);
        await t.StartAsync(default);
        await m.Scan(default);
        await m.Simulate(Sw2, null, false, default);
        await m.Simulate(Sw2, null, true, default);
        for (int i = 0; i < 100 && fake.Requests.Count == 0; i++) await Task.Delay(30);
        await Task.Delay(100);
        var request = Assert.Single(fake.Requests);
        Assert.Equal($"https://telegram.test/bot{Token}/sendMessage", request.Url);
        Assert.Contains("\"chat_id\":\"4242\"", request.Body);
        Assert.Contains("Устройство не отвечает", System.Text.Json.JsonDocument.Parse(request.Body).RootElement.GetProperty("text").GetString());
        Assert.Equal(1, t.Status.Sent); Assert.Null(t.Status.LastError);
        await t.StopAsync(default);
    }
    [Fact] public async Task RejectedTokenIsExplainedAndChatsAreFound() {
        var (_, bad, _) = Telegram((_, _) => (HttpStatusCode.Unauthorized, """{"ok":false,"error_code":401,"description":"Unauthorized"}"""));
        var error = await Assert.ThrowsAsync<OperationException>(() => bad.Test("4242", default));
        Assert.Contains("не принял токен", error.Message);
        Assert.NotNull(bad.Status.LastError);
        var (_, good, _) = Telegram((r, _) => r.RequestUri!.AbsolutePath.EndsWith("getMe") ? (HttpStatusCode.OK, """{"ok":true,"result":{"username":"lab_guard_bot"}}""")
            : (HttpStatusCode.OK, """{"ok":true,"result":[{"update_id":1,"message":{"chat":{"id":4242,"type":"private","first_name":"Тимур"},"text":"/start"}},{"update_id":2,"my_chat_member":{"chat":{"id":-100777,"type":"supergroup","title":"Стенд"}}}]}"""));
        var chats = await good.FindChats(default);
        Assert.Equal(["4242", "-100777"], chats.Select(c => c.Id));
        Assert.Equal("Стенд", chats[1].Title);
        Assert.Equal("@lab_guard_bot", good.Status.Bot);
    }
    [Fact] public void BurstsBecomeOneMessage() {
        var batch = Enumerable.Range(1, 12).Select(i => new Notification("new-device", $"событие {i}", DateTimeOffset.UtcNow)).ToList();
        var text = TelegramNotifier.Compose(batch);
        Assert.StartsWith("SwitchGuard · событий: 12", text);
        Assert.Contains("событие 10", text); Assert.DoesNotContain("событие 11", text); Assert.Contains("…и ещё 2", text);
    }
}
