using SwitchGuard.Domain;
namespace SwitchGuard.Services;

// Load history of every port, kept in memory: each sample for the last hour and
// one-minute averages for the last 24 hours. A restart starts a new history.
public sealed class TrafficHistory {
    public static readonly TimeSpan FineWindow = TimeSpan.FromHours(1), CoarseWindow = TimeSpan.FromHours(24);
    private sealed class Series {
        public readonly Queue<TrafficSample> Fine = new(), Coarse = new();
        public DateTimeOffset Minute; public long InSum, OutSum, Errors; public int Count;
    }
    private readonly object sync = new();
    private readonly Dictionary<string, Series> ports = [];
    private static string Key(string address, int ifIndex) => address + "#" + ifIndex;

    public void Add(string address, int ifIndex, TrafficSample sample) {
        lock (sync) {
            if (!ports.TryGetValue(Key(address, ifIndex), out var s)) {
                if (ports.Count >= 4096) return;
                ports[Key(address, ifIndex)] = s = new();
            }
            s.Fine.Enqueue(sample);
            while (s.Fine.Count > 0 && sample.At - s.Fine.Peek().At > FineWindow) s.Fine.Dequeue();
            var minute = new DateTimeOffset(sample.At.Year, sample.At.Month, sample.At.Day, sample.At.Hour, sample.At.Minute, 0, TimeSpan.Zero);
            if (s.Count > 0 && minute != s.Minute) Close(s);
            if (s.Count == 0) s.Minute = minute;
            s.InSum += sample.InBps; s.OutSum += sample.OutBps; s.Errors += sample.Errors; s.Count++;
            while (s.Coarse.Count > 0 && sample.At - s.Coarse.Peek().At > CoarseWindow) s.Coarse.Dequeue();
        }
    }
    private static void Close(Series s) {
        s.Coarse.Enqueue(new(s.Minute, s.InSum / s.Count, s.OutSum / s.Count, s.Errors));
        s.InSum = s.OutSum = s.Errors = 0; s.Count = 0;
    }
    // Samples of one port; windows above one hour use one-minute averages.
    public List<TrafficSample> Port(string address, int ifIndex, TimeSpan window, DateTimeOffset now) {
        lock (sync) return ports.TryGetValue(Key(address, ifIndex), out var s) ? Pick(s, window, now) : [];
    }
    private static List<TrafficSample> Pick(Series s, TimeSpan window, DateTimeOffset now) {
        if (window <= FineWindow) return s.Fine.Where(x => now - x.At <= window).ToList();
        var list = s.Coarse.Where(x => now - x.At <= window).ToList();
        if (s.Count > 0) list.Add(new(s.Minute, s.InSum / s.Count, s.OutSum / s.Count, s.Errors));
        return list;
    }
    // Sum over the given ports, aligned to time buckets (sample interval or one minute).
    public List<TrafficSample> Total(IEnumerable<(string Address, int IfIndex)> keys, TimeSpan window, DateTimeOffset now, TimeSpan bucket) {
        var sums = new SortedDictionary<long, (long In, long Out, long Errors)>();
        long size = Math.Max(1, (long)bucket.TotalSeconds);
        lock (sync) foreach (var (address, index) in keys) {
            if (!ports.TryGetValue(Key(address, index), out var s)) continue;
            // One value per port and bucket, so a bucket with two samples of one port is not doubled.
            foreach (var g in Pick(s, window, now).GroupBy(x => x.At.ToUnixTimeSeconds() / size)) {
                var t = sums.GetValueOrDefault(g.Key);
                sums[g.Key] = (t.In + (long)g.Average(x => x.InBps), t.Out + (long)g.Average(x => x.OutBps), t.Errors + g.Sum(x => x.Errors));
            }
        }
        return sums.Select(kv => new TrafficSample(DateTimeOffset.FromUnixTimeSeconds(kv.Key * size), kv.Value.In, kv.Value.Out, kv.Value.Errors)).ToList();
    }
    public void Forget(Func<string, bool> addressGone) {
        lock (sync) foreach (var key in ports.Keys.Where(k => addressGone(k[..k.IndexOf('#')])).ToList()) ports.Remove(key);
    }
    public void Clear() { lock (sync) ports.Clear(); }
}
