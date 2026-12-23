using System.Net;
using System.Runtime.InteropServices;
using System.Net.Sockets;
using Lextm.SharpSnmpLib;
using OperationException = SwitchGuard.Domain.OperationException;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using SwitchGuard.Domain;
using SwitchGuard.Services;
namespace SwitchGuard.Infrastructure;

// Packet encoding/decoding uses SharpSnmpLib. The transport binds every datagram
// to the selected lab address and interface; it never broadcasts or follows DNS.
public sealed class SnmpClient(IPAddress local, IPAddress remote, string community, int? interfaceIndex = null, int port = 161) {
    public static SnmpClient Create(Settings settings, string target, string community) {
        var nic = NetworkScope.ValidateBinding(settings);
        var ip = NetworkScope.TargetAddress(target, settings.DiscoveryCidr);
        return new(IPAddress.Parse(settings.LocalAddress), ip, community, nic.GetIPProperties().GetIPv4Properties()?.Index);
    }
    // Client computers live in other stand VLANs: any private unicast address, same bound interface.
    public static SnmpClient CreateForHost(Settings settings, string host, string community) {
        var nic = NetworkScope.ValidateBinding(settings);
        if (!NetworkScope.IsPrivateHost(host)) throw new OperationException("Запросы к компьютерам разрешены только на частные адреса.");
        return new(IPAddress.Parse(settings.LocalAddress), IPAddress.Parse(host), community, nic.GetIPProperties().GetIPv4Properties()?.Index);
    }
    private async Task<IList<Variable>> Exchange(string operation, IList<Variable> variables, CancellationToken ct) {
        if (string.IsNullOrEmpty(community)) throw new OperationException("Не задана SNMP community.");
        var id = Random.Shared.Next(1, int.MaxValue);
        ISnmpMessage message = operation switch {
            "set" => new SetRequestMessage(id, VersionCode.V2, new OctetString(community), variables),
            "bulk" => new GetBulkRequestMessage(id, VersionCode.V2, new OctetString(community), 0, 24, variables),
            _ => new GetRequestMessage(id, VersionCode.V2, new OctetString(community), variables)
        };
        using var udp = new UdpClient(new IPEndPoint(local, 0));
        if (interfaceIndex is not null)
            BindInterface(udp.Client, interfaceIndex.Value);
        udp.Connect(new IPEndPoint(remote, port));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromMilliseconds(1600));
        try {
            await udp.SendAsync(message.ToBytes(), timeout.Token);
            while (true) {
                var packet = await udp.ReceiveAsync(timeout.Token);
                var parsed = MessageFactory.ParseMessages(packet.Buffer, new UserRegistry());
                var response = parsed.FirstOrDefault(m => m.Pdu().RequestId.ToInt32() == id && m.Version == VersionCode.V2 && m.Community().ToString() == community && m.TypeCode() == SnmpType.ResponsePdu);
                if (response is null) continue;
                if (response.Pdu().ErrorStatus.ToInt32() != 0)
                    throw new OperationException($"SNMP вернул ошибку {response.Pdu().ErrorStatus.ToInt32()}, поле {response.Pdu().ErrorIndex.ToInt32()}.");
                return response.Pdu().Variables;
            }
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new OperationException("Нет ответа SNMP за 1,6 с."); }
        catch (SocketException) { throw new OperationException("SNMP недоступен через выбранный интерфейс стенда."); }
        catch (Exception ex) when (ex is not OperationException && ex is not OperationCanceledException) {
            throw new OperationException("Получен некорректный ответ SNMP.");
        }
    }
    public Task<IList<Variable>> Set(IList<Variable> variables, CancellationToken ct) => Exchange("set", variables, ct);
    public Task<IList<Variable>> Get(IEnumerable<string> oids, CancellationToken ct) => Exchange("get", oids.Select(o => new Variable(new ObjectIdentifier(o))).ToList(), ct);
    public Task<IList<Variable>> SetAdmin(int index, bool open, CancellationToken ct) => Exchange("set", [new(new ObjectIdentifier($"1.3.6.1.2.1.2.2.1.7.{index}"), new Integer32(open ? 1 : 2))], ct);
    public async Task<List<Variable>> Walk(string root, CancellationToken ct) {
        var list = new List<Variable>(); var cursor = root;
        for (int page = 0; page < 500; page++) {
            var batch = await Exchange("bulk", [new(new ObjectIdentifier(cursor))], ct);
            if (batch.Count == 0) throw new OperationException("SNMP вернул пустой ответ таблицы.");
            foreach (var value in batch) {
                if (value.Data.TypeCode is SnmpType.NoSuchObject or SnmpType.NoSuchInstance) throw new OperationException($"Таблица {root} не поддерживается или недоступна.");
                if (value.Data.TypeCode == SnmpType.EndOfMibView) return list;
                if (CompareOid(value.Id.ToString(), cursor) <= 0) throw new OperationException("SNMP-таблица не продвигается, опрос прерван.");
                if (!value.Id.ToString().StartsWith(root + ".", StringComparison.Ordinal)) return list;
                list.Add(value); cursor = value.Id.ToString();
                if (list.Count > 10000) throw new OperationException("SNMP-таблица превышает предел в 10000 записей.");
            }
        }
        throw new OperationException("SNMP-таблица не завершена.");
    }
    [DllImport("libc", EntryPoint = "setsockopt", SetLastError = true)]
    private static extern int SetSocketOption(nint socket, int level, int option, ref int value, uint length);
    internal static void BindInterface(Socket socket, int index) {
        var value = IPAddress.HostToNetworkOrder(index);
        if (OperatingSystem.IsLinux()) {
            // Linux IP_UNICAST_IF = 50. The kernel expects a network-byte-order index.
            if (SetSocketOption(socket.Handle, 0, 50, ref value, 4) != 0)
                throw new OperationException("Не удалось привязать SNMP к интерфейсу стенда.");
        } else if (OperatingSystem.IsWindows()) {
            // Winsock IP_UNICAST_IF = 31.
            socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, value);
        } else throw new OperationException("Сетевой режим поддерживает Linux и Windows.");
    }
    private static int CompareOid(string a, string b) {
        var x = a.Split('.').Select(uint.Parse).ToArray(); var y = b.Split('.').Select(uint.Parse).ToArray();
        for (int i = 0; i < Math.Min(x.Length, y.Length); i++) if (x[i] != y[i]) return x[i].CompareTo(y[i]);
        return x.Length.CompareTo(y.Length);
    }
    public static int Int(ISnmpData data) => int.TryParse(data.ToString(), out var value) ? value : 0;
    public static string Mac(ISnmpData data) {
        if (data is not OctetString octets) return "";
        return NativeMac.Parse(octets.GetRaw().Length == 6 ? Convert.ToHexString(octets.GetRaw()) : Text(octets)) ?? "";
    }
    public static string Text(ISnmpData data) => data is OctetString octets ? System.Text.Encoding.UTF8.GetString(octets.GetRaw()).TrimEnd('\0') : data.ToString() ?? "";
}
