using System.Text;
namespace SwitchGuard.Infrastructure;

// Text transcript of one terminal session: what the device printed, line by line,
// with the local time. Commands appear because the device echoes them; a password
// is not echoed by the device and therefore never reaches the file. Keystrokes are
// deliberately not recorded.
public sealed class TerminalLog : IDisposable {
    public const long MaximumBytes = 10 * 1024 * 1024;
    private readonly StreamWriter? writer;
    private readonly TimeProvider clock;
    private readonly List<char> line = [];
    private int cursor;
    private enum Escape { None, Start, Csi, Osc, OscEscape, Charset }
    private Escape escape;
    private readonly StringBuilder parameters = new();
    private bool truncated;
    public string FilePath { get; } = "";
    public string FileName => Path.GetFileName(FilePath);

    public TerminalLog(string directory, string device, string endpoint, TimeProvider? clock = null) {
        this.clock = clock ?? TimeProvider.System;
        var now = this.clock.GetLocalNow();
        Directory.CreateDirectory(directory);
        var safe = string.Concat(device.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' ? c : '_'));
        FilePath = Path.Combine(directory, $"{safe}_{now:yyyy-MM-dd_HH-mm-ss}.log");
        for (var n = 2; File.Exists(FilePath); n++) FilePath = Path.Combine(directory, $"{safe}_{now:yyyy-MM-dd_HH-mm-ss}_{n}.log");
        writer = new StreamWriter(new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
        writer.WriteLine($"# SwitchGuard · сессия терминала");
        writer.WriteLine($"# Устройство: {device} · подключение: {endpoint}");
        writer.WriteLine($"# Начало: {now:yyyy-MM-dd HH:mm:ss zzz}");
        writer.WriteLine("# Записан вывод устройства (включая эхо введённых команд). Нажатия клавиш и пароли не записываются.");
        writer.WriteLine();
    }

    public void Write(string text) {
        foreach (var c in text) {
            switch (escape) {
                case Escape.Start:
                    escape = c switch { '[' => Escape.Csi, ']' => Escape.Osc, '(' or ')' or '*' or '+' => Escape.Charset, _ => Escape.None };
                    parameters.Clear();
                    continue;
                case Escape.Csi:
                    if (c is >= '@' and <= '~') { Csi(c); escape = Escape.None; } else if (parameters.Length < 32) parameters.Append(c);
                    continue;
                case Escape.Osc:
                    if (c == '\a') escape = Escape.None; else if (c == '\x1b') escape = Escape.OscEscape;
                    continue;
                case Escape.OscEscape:
                    escape = c == '\\' ? Escape.None : Escape.Osc;
                    continue;
                case Escape.Charset:
                    escape = Escape.None;
                    continue;
            }
            switch (c) {
                case '\x1b': escape = Escape.Start; break;
                case '\n': Flush(); break;
                case '\r': cursor = 0; break;
                case '\b': if (cursor > 0) cursor--; break;
                case '\t': Put(' '); while (cursor % 8 != 0) Put(' '); break;
                default: if (!char.IsControl(c)) Put(c); break;
            }
        }
    }

    private void Put(char c) {
        if (cursor < line.Count) line[cursor] = c; else { while (line.Count < cursor) line.Add(' '); line.Add(c); }
        cursor++;
        if (line.Count > 4000) Flush();
    }

    private void Csi(char final) {
        var text = parameters.ToString().TrimStart('?');
        var n = int.TryParse(text.Split(';')[0], out var value) && value > 0 ? value : 1;
        switch (final) {
            case 'D': cursor = Math.Max(0, cursor - n); break;
            case 'C': cursor += n; break;
            case 'G': cursor = n - 1; break;
            case 'K':
                if (text is "" or "0") { if (cursor < line.Count) line.RemoveRange(cursor, line.Count - cursor); }
                else if (text == "2") { line.Clear(); }
                break;
            case 'P': if (cursor < line.Count) line.RemoveRange(cursor, Math.Min(n, line.Count - cursor)); break;
            case '@': if (cursor < line.Count) line.InsertRange(cursor, Enumerable.Repeat(' ', n)); break;
            case 'J': if (text == "2") { line.Clear(); cursor = 0; } break;
        }
    }

    private void Flush() {
        var text = new string([.. line]).TrimEnd();
        line.Clear(); cursor = 0;
        if (text.Length == 0 || writer is null || truncated) return;
        if (writer.BaseStream.Length > MaximumBytes) { truncated = true; writer.WriteLine("# Достигнут предел размера файла (10 МБ), дальнейший вывод не записывается."); return; }
        writer.WriteLine($"[{clock.GetLocalNow():HH:mm:ss}] {text}");
    }

    public void Note(string text) {
        Flush();
        writer?.WriteLine($"# {clock.GetLocalNow():yyyy-MM-dd HH:mm:ss}: {text}");
    }

    public void Dispose() {
        Flush();
        writer?.Dispose();
    }
}
