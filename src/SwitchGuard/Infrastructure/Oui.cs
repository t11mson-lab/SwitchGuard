using System.IO.Compression;
namespace SwitchGuard.Infrastructure;

// Offline IEEE MA-L vendor table (Data/oui.tsv.gz, built by scripts/build-oui.py).
// No network lookups: an unknown prefix simply has no vendor.
public static class Oui {
    private static readonly Lazy<Dictionary<string, string>> table = new(Load);
    public const string RandomMac = "Случайный (локальный) MAC";
    public static string Vendor(string mac) {
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length < 6) return "";
        // Locally administered addresses (privacy MAC on phones/laptops, VMs) have no vendor.
        if ((Convert.ToByte(hex[..2], 16) & 0x02) != 0) return RandomMac;
        return table.Value.GetValueOrDefault(hex[..6]) ?? "";
    }
    public static int Count => table.Value.Count;
    private static Dictionary<string, string> Load() {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() }
            .Select(d => Path.Combine(d, "Data", "oui.tsv.gz")).FirstOrDefault(File.Exists);
        if (path is null) return result;
        using var reader = new StreamReader(new GZipStream(File.OpenRead(path), CompressionMode.Decompress));
        while (reader.ReadLine() is { } line) {
            var tab = line.IndexOf('\t');
            if (tab == 6) result[line[..6]] = line[(tab + 1)..];
        }
        return result;
    }
}
