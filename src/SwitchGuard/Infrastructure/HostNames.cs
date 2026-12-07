using System.Net;
using System.Net.Sockets;
using System.Text;
namespace SwitchGuard.Infrastructure;

// Asks a client host for its own name: NetBIOS node status (UDP 137, answered by
// Windows) and a unicast mDNS reverse query (UDP 5353, Avahi/Bonjour/Windows).
// One datagram per protocol to one known address; no broadcast, DNS or scanning.
public static class HostNames {
    public sealed record Result(string Name, string Source, string Workgroup = "", string Model = "", string Os = "");
    public static async Task<Result?> Resolve(IPAddress local, IPAddress target, int? interfaceIndex, CancellationToken ct) {
        var results = await Task.WhenAll(NetBios(local, target, interfaceIndex, ct), Mdns(local, target, interfaceIndex, ct));
        // NetBIOS names are uppercase and 15 chars; prefer the mDNS spelling when both answer.
        if (results[0] is { } nb && results[1] is { } md) return md with { Workgroup = nb.Workgroup, Source = "mDNS + NetBIOS" };
        return results[0] ?? results[1];
    }
    private static async Task<byte[]?> Exchange(IPAddress local, IPAddress target, int port, byte[] query, int? interfaceIndex, CancellationToken ct) {
        try {
            using var udp = new UdpClient(new IPEndPoint(local, 0));
            if (interfaceIndex is { } index) SnmpClient.BindInterface(udp.Client, index);
            udp.Connect(new IPEndPoint(target, port));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(900);
            await udp.SendAsync(query, timeout.Token);
            var answer = await udp.ReceiveAsync(timeout.Token);
            return answer.RemoteEndPoint.Address.Equals(target) ? answer.Buffer : null;
        } catch (Exception ex) when (ex is SocketException or OperationCanceledException or Domain.OperationException) {
            ct.ThrowIfCancellationRequested(); return null;
        }
    }

    // RFC 1002 NBSTAT for "*": the unique <00> name is the computer name.
    public static byte[] NetBiosQuery(ushort id) {
        var q = new List<byte> { (byte)(id >> 8), (byte)id, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 32 };
        var name = new byte[16]; name[0] = (byte)'*';
        foreach (var b in name) { q.Add((byte)('A' + (b >> 4))); q.Add((byte)('A' + (b & 15))); }
        q.AddRange([0, 0, 0x21, 0, 1]);
        return [.. q];
    }
    public static string? ParseNetBios(byte[] r, ushort id) {
        if (r.Length < 57 || r[0] != (byte)(id >> 8) || r[1] != (byte)id || (r[2] & 0x80) == 0) return null;
        int i = 12; i = SkipName(r, i); if (i < 0 || i + 10 > r.Length) return null;
        if (r[i] != 0 || r[i + 1] != 0x21) return null;
        i += 10; // type, class, ttl, rdlength
        if (i >= r.Length) return null;
        int count = r[i++];
        for (int n = 0; n < count && i + 18 <= r.Length; n++, i += 18) {
            bool group = (r[i + 16] & 0x80) != 0;
            if (r[i + 15] == 0x00 && !group) return Clean(Encoding.ASCII.GetString(r, i, 15));
        }
        return null;
    }
    // The group <00> name is the workgroup or domain.
    public static string ParseNetBiosGroup(byte[] r, ushort id) {
        if (ParseNetBios(r, id) is null) return "";
        int i = SkipName(r, 12) + 10; int count = r[i++];
        for (int n = 0; n < count && i + 18 <= r.Length; n++, i += 18)
            if (r[i + 15] == 0x00 && (r[i + 16] & 0x80) != 0) return Clean(Encoding.ASCII.GetString(r, i, 15)) ?? "";
        return "";
    }
    private static async Task<Result?> NetBios(IPAddress local, IPAddress target, int? nic, CancellationToken ct) {
        var id = (ushort)Random.Shared.Next(1, 65535);
        var r = await Exchange(local, target, 137, NetBiosQuery(id), nic, ct);
        // Only Windows and Samba answer NetBIOS node status.
        return r is not null && ParseNetBios(r, id) is { } name ? new(name, "NetBIOS", ParseNetBiosGroup(r, id), "", "Windows") : null;
    }

    // Legacy unicast mDNS (source port != 5353): the responder answers directly.
    public static byte[] MdnsQuery(IPAddress target, ushort id) {
        var q = new List<byte> { (byte)(id >> 8), (byte)id, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in target.GetAddressBytes().Reverse().Select(b => b.ToString()).Concat(["in-addr", "arpa"])) {
            q.Add((byte)label.Length); q.AddRange(Encoding.ASCII.GetBytes(label));
        }
        q.AddRange([0, 0, 12, 0, 1]);
        return [.. q];
    }
    public static string? ParseMdns(byte[] r, ushort id) {
        if (r.Length < 12 || (r[2] & 0x80) == 0) return null;
        if (r[0] != (byte)(id >> 8) || r[1] != (byte)id) return null;
        int questions = r[4] << 8 | r[5], answers = r[6] << 8 | r[7], i = 12;
        for (int q = 0; q < questions; q++) { i = SkipName(r, i); if (i < 0) return null; i += 4; }
        for (int a = 0; a < answers && i + 10 <= r.Length; a++) {
            i = SkipName(r, i); if (i < 0 || i + 10 > r.Length) return null;
            int type = r[i] << 8 | r[i + 1], length = r[i + 8] << 8 | r[i + 9]; i += 10;
            if (type == 12 && ReadName(r, i) is { } name) {
                name = name.TrimEnd('.');
                if (name.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) name = name[..^6];
                return Clean(name);
            }
            i += length;
        }
        return null;
    }
    private static async Task<Result?> Mdns(IPAddress local, IPAddress target, int? nic, CancellationToken ct) {
        var id = (ushort)Random.Shared.Next(1, 65535);
        var r = await Exchange(local, target, 5353, MdnsQuery(target, id), nic, ct);
        if (r is null || ParseMdns(r, id) is not { } name) return null;
        // Optional details the host may publish: HINFO (cpu/os) and the Bonjour device-info model.
        var detailsId = (ushort)Random.Shared.Next(1, 65535);
        var d = await Exchange(local, target, 5353, MdnsDetailsQuery(name, detailsId), nic, ct);
        var (model, os) = d is null ? ("", "") : ParseMdnsDetails(d, detailsId);
        return new(name, "mDNS", "", model, os);
    }
    public static byte[] MdnsDetailsQuery(string host, ushort id) {
        var q = new List<byte> { (byte)(id >> 8), (byte)id, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0 };
        void Name(params string[] labels) { foreach (var l in labels) { var b = Encoding.UTF8.GetBytes(l); q.Add((byte)Math.Min(b.Length, 63)); q.AddRange(b.Take(63)); } q.Add(0); }
        Name(host, "local"); q.AddRange([0, 13, 0, 1]);                              // HINFO
        Name(host, "_device-info", "_tcp", "local"); q.AddRange([0, 16, 0, 1]);       // TXT
        return [.. q];
    }
    public static (string Model, string Os) ParseMdnsDetails(byte[] r, ushort id) {
        string model = "", os = "";
        if (r.Length < 12 || r[0] != (byte)(id >> 8) || r[1] != (byte)id || (r[2] & 0x80) == 0) return (model, os);
        int questions = r[4] << 8 | r[5], records = (r[6] << 8 | r[7]) + (r[10] << 8 | r[11]), i = 12;
        for (int q = 0; q < questions; q++) { i = SkipName(r, i); if (i < 0) return (model, os); i += 4; }
        for (int a = 0; a < records && i + 10 <= r.Length; a++) {
            i = SkipName(r, i); if (i < 0 || i + 10 > r.Length) break;
            int type = r[i] << 8 | r[i + 1], length = r[i + 8] << 8 | r[i + 9]; i += 10;
            if (i + length > r.Length) break;
            var strings = new List<string>();
            for (int j = i; j < i + length;) { int l = r[j]; if (j + 1 + l > i + length) break; strings.Add(Encoding.UTF8.GetString(r, j + 1, l)); j += l + 1; }
            if (type == 13 && strings.Count >= 2) os = Clean(strings[1] + (strings[0] != "" ? " · " + strings[0] : "")) ?? "";
            if (type == 16 && strings.FirstOrDefault(t => t.StartsWith("model=", StringComparison.OrdinalIgnoreCase)) is { } m) model = Clean(m[6..]) ?? "";
            i += length;
        }
        return (model, os);
    }

    private static int SkipName(byte[] r, int i) {
        for (int guard = 0; i < r.Length && guard < 128; guard++) {
            int len = r[i];
            if (len == 0) return i + 1;
            if ((len & 0xC0) == 0xC0) return i + 2 <= r.Length ? i + 2 : -1;
            i += len + 1;
        }
        return -1;
    }
    private static string? ReadName(byte[] r, int i) {
        var parts = new List<string>();
        for (int guard = 0; i < r.Length && guard < 64; guard++) {
            int len = r[i];
            if (len == 0) return string.Join('.', parts);
            if ((len & 0xC0) == 0xC0) { if (i + 1 >= r.Length) return null; i = (len & 0x3F) << 8 | r[i + 1]; continue; }
            if (i + 1 + len > r.Length) return null;
            parts.Add(Encoding.UTF8.GetString(r, i + 1, len)); i += len + 1;
        }
        return null;
    }
    // Names are displayed in the UI: printable characters only, bounded length.
    private static string? Clean(string name) {
        var text = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (text.Length > 63) text = text[..63];
        return text == "" ? null : text;
    }
}
