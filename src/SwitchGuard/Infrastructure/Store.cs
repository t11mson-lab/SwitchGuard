using System.Text.Json;
using Microsoft.Data.Sqlite;
using SwitchGuard.Domain;
namespace SwitchGuard.Infrastructure;

public sealed class Store {
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string connection;
    public string DirectoryPath { get; }
    public Store() : this(Environment.GetEnvironmentVariable("SWITCHGUARD_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SwitchGuard")) { }
    public Store(string directory) {
        DirectoryPath = directory;
        Directory.CreateDirectory(directory);
        connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "switchguard.db") }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE IF NOT EXISTS state (key TEXT PRIMARY KEY, value TEXT NOT NULL); CREATE TABLE IF NOT EXISTS audit (id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL, action TEXT NOT NULL, device TEXT NOT NULL, port TEXT NOT NULL, reason TEXT NOT NULL, result TEXT NOT NULL, mode TEXT NOT NULL);";
        cmd.ExecuteNonQuery();
    }
    private SqliteConnection Open() { var db = new SqliteConnection(connection); db.Open(); return db; }
    public T? Read<T>(string key) {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT value FROM state WHERE key=$key"; cmd.Parameters.AddWithValue("$key", key);
        var value = cmd.ExecuteScalar() as string;
        return value is null ? default : JsonSerializer.Deserialize<T>(value, Json);
    }
    public void Save<T>(string key, T value) {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO state(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
        cmd.Parameters.AddWithValue("$key", key); cmd.Parameters.AddWithValue("$value", JsonSerializer.Serialize(value, Json)); cmd.ExecuteNonQuery();
    }
    public void Audit(string action, string device, string port, string reason, string result, string mode) {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO audit(at,action,device,port,reason,result,mode) VALUES($at,$action,$device,$port,$reason,$result,$mode); DELETE FROM audit WHERE id <= (SELECT COALESCE(MAX(id),0)-10000 FROM audit);";
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O")); cmd.Parameters.AddWithValue("$action", action);
        cmd.Parameters.AddWithValue("$device", device); cmd.Parameters.AddWithValue("$port", port); cmd.Parameters.AddWithValue("$reason", reason);
        cmd.Parameters.AddWithValue("$result", result); cmd.Parameters.AddWithValue("$mode", mode); cmd.ExecuteNonQuery();
    }
    public List<AuditEvent> AuditLog(int limit = 200, DateTimeOffset? since = null) {
        using var db = Open(); using var cmd = db.CreateCommand();
        // "at" is stored as UTC ISO-8601, so string order equals time order.
        cmd.CommandText = "SELECT id,at,action,device,port,reason,result,mode FROM audit WHERE at >= $since ORDER BY id DESC LIMIT $limit"; cmd.Parameters.AddWithValue("$limit", limit);
        cmd.Parameters.AddWithValue("$since", (since ?? DateTimeOffset.MinValue).ToUniversalTime().ToString("O"));
        using var r = cmd.ExecuteReader(); var list = new List<AuditEvent>();
        while (r.Read()) list.Add(new(r.GetInt64(0), DateTimeOffset.Parse(r.GetString(1)), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7)));
        return list;
    }
}
// HostCommunity is for client computers only: the switch community is never sent to them.
public sealed record Credentials(string ReadCommunity = "", string WriteCommunity = "", string AdminUser = "", string AdminPassword = "", string HostCommunity = "", string TelegramToken = "");
// Null fields keep the stored value; an empty string clears it.
public sealed record CredentialsUpdate(string? ReadCommunity = null, string? WriteCommunity = null, string? AdminUser = null, string? AdminPassword = null, string? HostCommunity = null, string? TelegramToken = null);
public sealed class CredentialStore(Store store) {
    private readonly string file = Path.Combine(store.DirectoryPath, "secrets.json");
    public Credentials Read() {
        var saved = File.Exists(file) ? JsonSerializer.Deserialize<Credentials>(File.ReadAllText(file), Store.Json) ?? new() : new();
        return new(Environment.GetEnvironmentVariable("SWITCHGUARD_SNMP_READ") ?? saved.ReadCommunity,
            Environment.GetEnvironmentVariable("SWITCHGUARD_SNMP_WRITE") ?? saved.WriteCommunity,
            Environment.GetEnvironmentVariable("SWITCHGUARD_ADMIN_USER") ?? saved.AdminUser ?? "",
            Environment.GetEnvironmentVariable("SWITCHGUARD_ADMIN_PASSWORD") ?? saved.AdminPassword ?? "",
            Environment.GetEnvironmentVariable("SWITCHGUARD_HOST_COMMUNITY") ?? saved.HostCommunity ?? "",
            Environment.GetEnvironmentVariable("SWITCHGUARD_TELEGRAM_TOKEN") ?? saved.TelegramToken ?? "");
    }
    public void Update(CredentialsUpdate update) {
        var saved = File.Exists(file) ? JsonSerializer.Deserialize<Credentials>(File.ReadAllText(file), Store.Json) ?? new() : new();
        Save(new(update.ReadCommunity ?? saved.ReadCommunity, update.WriteCommunity ?? saved.WriteCommunity, update.AdminUser ?? saved.AdminUser ?? "", update.AdminPassword ?? saved.AdminPassword ?? "", update.HostCommunity ?? saved.HostCommunity ?? "", update.TelegramToken ?? saved.TelegramToken ?? ""));
    }
    public void Save(Credentials value) {
        if (value.ReadCommunity.Length > 128 || value.WriteCommunity.Length > 128 || value.HostCommunity.Length > 128) throw new OperationException("SNMP community не должна превышать 128 символов.");
        if (value.AdminUser.Length > 64 || value.AdminPassword.Length > 128 || value.AdminUser.Any(char.IsControl) || value.AdminPassword.Any(char.IsControl)) throw new OperationException("Некорректный логин или пароль администратора.");
        if (value.TelegramToken != "" && !System.Text.RegularExpressions.Regex.IsMatch(value.TelegramToken, @"^\d{5,16}:[A-Za-z0-9_-]{30,64}$")) throw new OperationException("Токен Telegram-бота выглядит как 123456789:AA… — скопируйте его из @BotFather целиком.");
        var temporary = file + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(temporary, options)) { JsonSerializer.Serialize(stream, value, Store.Json); }
        File.Move(temporary, file, true);
    }
}
