using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using SwitchGuard.Domain;
namespace SwitchGuard.Services;

public sealed class NetworkScope {
    public static (uint Network, uint Mask, int Prefix) ParseCidr(string cidr) {
        var parts = cidr.Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || !int.TryParse(parts[1], out var prefix) || prefix < 22 || prefix > 30)
            throw new OperationException("Укажите отдельную IPv4-подсеть стенда с маской /22–/30.");
        uint mask = uint.MaxValue << (32 - prefix), number = Number(ip);
        if ((number & mask) != number) throw new OperationException("В диапазоне укажите адрес сети, например 172.30.99.0/24.");
        var bytes = ip.GetAddressBytes();
        if (!(bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 || bytes[0] == 192 && bytes[1] == 168))
            throw new OperationException("Для стенда разрешены только частные IPv4-подсети.");
        return (number, mask, prefix);
    }
    private static uint Number(IPAddress ip) { var b = ip.GetAddressBytes(); return (uint)b[0] << 24 | (uint)b[1] << 16 | (uint)b[2] << 8 | b[3]; }
    public static IPAddress TargetAddress(string value, string cidr) {
        if (!IPAddress.TryParse(value, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) throw new OperationException("Нужен явный IPv4-адрес устройства.");
        var (network, mask, _) = ParseCidr(cidr); var number = Number(ip);
        if ((number & mask) != network || number == network || number == (network | ~mask)) throw new OperationException($"Адрес {value} находится вне диапазона стенда или является служебным адресом сети.");
        return ip;
    }
    // Client name queries go only to RFC 1918 unicast hosts learned from stand ARP tables.
    public static bool IsPrivateHost(string value) {
        if (!IPAddress.TryParse(value, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return (b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168) && b[3] is not (0 or 255);
    }
    public static IEnumerable<string> Hosts(string cidr) {
        var (network, mask, _) = ParseCidr(cidr);
        for (uint n = network + 1; n < (network | ~mask); n++) yield return new IPAddress(new byte[] { (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n }).ToString();
    }
    public static List<object> Interfaces() => NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
            .Select(a => (object)new { name = n.Name, address = a.Address.ToString(), prefix = a.PrefixLength })).ToList();
    public static NetworkInterface ValidateBinding(Settings settings) {
        if (string.IsNullOrWhiteSpace(settings.LocalAddress)) throw new OperationException("Не выбран локальный IPv4-адрес компьютера. В настройках выберите Ethernet-интерфейс стенда с адресом из " + settings.DiscoveryCidr + ".");
        var local = TargetAddress(settings.LocalAddress, settings.DiscoveryCidr);
        var cidr = ParseCidr(settings.DiscoveryCidr);
        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up && n.GetIPProperties().UnicastAddresses.Any(a => a.Address.Equals(local) && a.PrefixLength == cidr.Prefix));
        if (nic is null) throw new OperationException("Выбранный локальный адрес отсутствует на активном интерфейсе или его маска не совпадает с диапазоном стенда. Подключите отдельный интерфейс к стенду.");
        return nic;
    }
    public static void ValidateSettings(Settings s) {
        if (s.Mode is not ("demo" or "network")) throw new OperationException("Неизвестный режим.");
        if (s.ScanIntervalSeconds is < 10 or > 3600 || s.DiscoveryIntervalSeconds is < 30 or > 86400 || s.InactiveMinutes is < 1 or > 10080 || s.RequiredDownObservations is < 2 or > 100 || s.ManualOpenGraceMinutes is < 1 or > 1440)
            throw new OperationException("Проверьте интервалы: опрос 10–3600 с, простой 1–10080 мин, наблюдения 2–100, защита 1–1440 мин.");
        if (s.ClosePortMode is not ("quarantine" or "shutdown")) throw new OperationException("Неизвестный способ закрытия порта.");
        if (s.QuarantineVlan is < 2 or > 4094) throw new OperationException("VLAN карантина: от 2 до 4094 (VLAN 1 не подходит).");
        if (s.ForgetDiscoveredHours is < 0 or > 8760) throw new OperationException("Срок забывания найденных устройств: 0–8760 часов (0 — не забывать).");
        if (s.TrafficSampleSeconds is not 0 and (< 5 or > 300)) throw new OperationException("Замер нагрузки: от 5 до 300 секунд (0 — выключить).");
        if (s.HighLoadPercent is < 10 or > 100) throw new OperationException("Порог нагрузки: от 10 до 100 %.");
        if (s.ErrorThreshold is < 1 or > 100000) throw new OperationException("Порог ошибок: от 1 до 100000 за 5 минут.");
        if ((s.TelegramChatId ?? "") != "" && !System.Text.RegularExpressions.Regex.IsMatch(s.TelegramChatId!, @"^(-?\d{1,20}|@[A-Za-z][A-Za-z0-9_]{4,31})$"))
            throw new OperationException("ID чата Telegram — число (например 123456789 или -1001234567890) или @имя_канала.");
        if (s.TelegramEnabled && (s.TelegramChatId ?? "") == "") throw new OperationException("Для уведомлений в Telegram укажите ID чата (кнопка «Найти чат»).");
        if ((s.TelegramEvents ?? []).Any(e => !NotificationKinds.All.Contains(e))) throw new OperationException("Неизвестный тип уведомления.");
        ParseCidr(s.DiscoveryCidr);
        if (s.Targets.Count > 64 || s.Targets.Select(t => t.Address).Distinct().Count() != s.Targets.Count) throw new OperationException("Допускается до 64 различных адресов устройств.");
        foreach (var t in s.Targets) {
            TargetAddress(t.Address, s.DiscoveryCidr);
            if (t.Profile is not ("observe" or "dlink1210" or "dlink1250" or "router")) throw new OperationException("Неизвестный профиль устройства.");
        }
        // A dry run never writes, so it does not need write permission.
        if (s.Mode == "network" && s.AutomationEnabled && !s.AutomationDryRun && !s.NetworkWritesEnabled) throw new OperationException("Для автоматики на стенде сначала разрешите изменение реальных портов.");
        if ((s.WinBoxPath ?? "") != "" && (s.WinBoxPath!.Length > 260 || s.WinBoxPath.Any(char.IsControl) || !Path.IsPathFullyQualified(s.WinBoxPath) ||
            !Path.GetFileName(s.WinBoxPath).StartsWith("winbox", StringComparison.OrdinalIgnoreCase)))
            throw new OperationException("Укажите полный путь к программе WinBox, например C:\\Tools\\winbox64.exe.");
        if (s.Mode == "network") { ValidateBinding(s); if (s.Targets.Any(t => t.Address == s.LocalAddress)) throw new OperationException("Адрес компьютера не должен совпадать с адресом устройства."); }
    }
}
