using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using SwitchGuard.Domain;
using SwitchGuard.Infrastructure;
namespace SwitchGuard.Services;

// Sends SwitchGuard events to a Telegram chat through the Bot API. Events are queued and
// sent in the background; events that arrive together are combined into one message.
// The bot token is never returned to the browser.
public sealed class TelegramNotifier : BackgroundService {
    private readonly NetworkManager manager;
    private readonly CredentialStore credentials;
    private readonly HttpClient http;
    private readonly ILogger<TelegramNotifier>? logger;
    private readonly Channel<Notification> queue = Channel.CreateBounded<Notification>(new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly object sync = new();
    private TelegramStatus status = new();
    // Overridable for tests.
    public string ApiBase { get; init; } = "https://api.telegram.org";
    public TimeSpan BatchDelay { get; init; } = TimeSpan.FromSeconds(2);
    public TelegramNotifier(NetworkManager manager, CredentialStore credentials, ILogger<TelegramNotifier>? logger = null, HttpMessageHandler? handler = null) {
        this.manager = manager; this.credentials = credentials; this.logger = logger;
        http = handler is null ? new() : new(handler);
        http.Timeout = TimeSpan.FromSeconds(15);
        manager.Notified += Enqueue;
    }
    public TelegramStatus Status { get { lock (sync) return status with { TokenConfigured = credentials.Read().TelegramToken != "" }; } }
    private void Enqueue(Notification n) {
        var s = manager.Settings;
        if (!s.TelegramEnabled || s.TelegramChatId == "" || !s.TelegramEvents.Contains(n.Kind)) return;
        queue.Writer.TryWrite(n);
        lock (sync) status = status with { Queued = status.Queued + 1 };
    }
    protected override async Task ExecuteAsync(CancellationToken token) {
        try {
            while (await queue.Reader.WaitToReadAsync(token)) {
                // Wait a moment so a burst (several ports at once) becomes one message.
                await Task.Delay(BatchDelay, token);
                var batch = new List<Notification>();
                while (batch.Count < 20 && queue.Reader.TryRead(out var n)) batch.Add(n);
                if (batch.Count == 0) continue;
                await Deliver(batch, token);
            }
        } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
    public static string Compose(IReadOnlyList<Notification> batch) {
        if (batch.Count == 1) return "SwitchGuard\n" + batch[0].Text;
        var text = $"SwitchGuard · событий: {batch.Count}\n\n" + string.Join("\n\n", batch.Take(10).Select(n => n.Text));
        return batch.Count > 10 ? text + $"\n\n…и ещё {batch.Count - 10}. Подробности в журнале SwitchGuard." : text;
    }
    // Delivery is retried a few times; a failure is shown in the settings page and logged.
    internal async Task Deliver(IReadOnlyList<Notification> batch, CancellationToken token) {
        var text = Compose(batch);
        for (int attempt = 1; attempt <= 3; attempt++) {
            var s = manager.Settings;
            if (!s.TelegramEnabled || s.TelegramChatId == "") return;
            try {
                await Send(s.TelegramChatId, text, token);
                lock (sync) status = status with { LastSent = DateTimeOffset.UtcNow, Sent = status.Sent + batch.Count, LastError = null, Queued = Math.Max(0, status.Queued - batch.Count) };
                return;
            } catch (TelegramException ex) {
                lock (sync) status = status with { LastError = ex.Message, LastErrorAt = DateTimeOffset.UtcNow };
                logger?.LogWarning("Telegram: {Message}", ex.Message);
                if (!ex.Retry || attempt == 3) break;
                await Task.Delay(ex.RetryAfter ?? TimeSpan.FromSeconds(5 * attempt), token);
            }
        }
        lock (sync) status = status with { Failed = status.Failed + batch.Count, Queued = Math.Max(0, status.Queued - batch.Count) };
    }
    private string Token() => credentials.Read().TelegramToken is { Length: > 0 } t ? t : throw new TelegramException("Не задан токен бота. Создайте бота в @BotFather и вставьте токен в настройках.", false);
    private async Task<JsonElement> Call(string method, object? body, CancellationToken token) {
        HttpResponseMessage response;
        try {
            var url = $"{ApiBase}/bot{Token()}/{method}";
            response = body is null ? await http.GetAsync(url, token) : await http.PostAsJsonAsync(url, body, token);
        } catch (HttpRequestException) { throw new TelegramException("Нет связи с api.telegram.org. Проверьте доступ в интернет с этого компьютера.", true); }
        catch (TaskCanceledException) when (!token.IsCancellationRequested) { throw new TelegramException("Telegram не ответил за 15 секунд.", true); }
        using (response) {
            JsonElement json;
            try { json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token)).RootElement.Clone(); }
            catch (JsonException) { throw new TelegramException($"Telegram вернул некорректный ответ (HTTP {(int)response.StatusCode}).", response.StatusCode >= HttpStatusCode.InternalServerError); }
            if (json.TryGetProperty("ok", out var ok) && ok.GetBoolean()) return json.GetProperty("result");
            var description = json.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
            TimeSpan? retry = json.TryGetProperty("parameters", out var p) && p.TryGetProperty("retry_after", out var r) ? TimeSpan.FromSeconds(Math.Min(r.GetInt32(), 60)) : null;
            throw (int)response.StatusCode switch {
                401 or 404 => new TelegramException("Telegram не принял токен бота. Скопируйте его из @BotFather заново.", false),
                400 when description.Contains("chat not found", StringComparison.OrdinalIgnoreCase) => new TelegramException("Чат не найден. Напишите боту /start и нажмите «Найти чат».", false),
                403 => new TelegramException("Бот не может писать в этот чат: напишите ему /start или добавьте его в группу.", false),
                409 => new TelegramException("У бота настроен webhook: поиск чата через getUpdates недоступен. Укажите ID чата вручную.", false),
                429 => new TelegramException("Telegram ограничил частоту сообщений.", true) { RetryAfter = retry },
                _ => new TelegramException("Telegram: " + (description == "" ? $"HTTP {(int)response.StatusCode}" : description), response.StatusCode >= HttpStatusCode.InternalServerError)
            };
        }
    }
    private Task Send(string chatId, string text, CancellationToken token) =>
        Call("sendMessage", new { chat_id = chatId, text = text.Length > 4000 ? text[..4000] + "…" : text, disable_web_page_preview = true }, token);
    // A test message to the given chat (or the saved one); also checks the token.
    public async Task<string> Test(string? chatId, CancellationToken token) {
        var chat = string.IsNullOrWhiteSpace(chatId) ? manager.Settings.TelegramChatId : chatId.Trim();
        if (chat == "") throw new OperationException("Укажите ID чата или нажмите «Найти чат».");
        try {
            var me = await Call("getMe", null, token);
            var bot = me.TryGetProperty("username", out var u) ? "@" + u.GetString() : "бот";
            await Send(chat, $"✅ SwitchGuard: тестовое сообщение.\nУведомления о сети будут приходить сюда от {bot}.", token);
            lock (sync) status = status with { Bot = bot, LastSent = DateTimeOffset.UtcNow, LastError = null };
            return $"Сообщение отправлено через {bot}.";
        } catch (TelegramException ex) {
            lock (sync) status = status with { LastError = ex.Message, LastErrorAt = DateTimeOffset.UtcNow };
            throw new OperationException(ex.Message);
        }
    }
    // Chats that wrote to the bot recently (getUpdates keeps them for 24 hours).
    public async Task<List<TelegramChat>> FindChats(CancellationToken token) {
        try {
            var me = await Call("getMe", null, token);
            lock (sync) status = status with { Bot = me.TryGetProperty("username", out var u) ? "@" + u.GetString() : status.Bot };
            var updates = await Call("getUpdates", new { limit = 100, allowed_updates = new[] { "message", "channel_post", "my_chat_member" } }, token);
            var chats = new Dictionary<string, TelegramChat>();
            foreach (var update in updates.EnumerateArray())
                foreach (var field in new[] { "message", "channel_post", "my_chat_member" })
                    if (update.TryGetProperty(field, out var item) && item.TryGetProperty("chat", out var chat)) {
                        var id = chat.GetProperty("id").GetRawText();
                        string Text(string name) => chat.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";
                        var title = Text("title") is { Length: > 0 } t ? t : string.Join(" ", new[] { Text("first_name"), Text("last_name") }.Where(x => x != "")) is { Length: > 0 } n ? n : Text("username");
                        chats[id] = new(id, title, Text("type"), Text("username"));
                    }
            return chats.Values.ToList();
        } catch (TelegramException ex) { throw new OperationException(ex.Message); }
    }
    public override void Dispose() { manager.Notified -= Enqueue; http.Dispose(); base.Dispose(); }
}
public sealed record TelegramStatus {
    public bool TokenConfigured { get; init; }
    public string Bot { get; init; } = "";
    public DateTimeOffset? LastSent { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? LastErrorAt { get; init; }
    public int Sent { get; init; }
    public int Failed { get; init; }
    public int Queued { get; init; }
}
public sealed record TelegramChat(string Id, string Title, string Type, string Username);
public sealed record TelegramTestRequest(string? ChatId);
public sealed class TelegramException(string message, bool retry) : Exception(message) {
    public bool Retry { get; } = retry;
    public TimeSpan? RetryAfter { get; init; }
}
