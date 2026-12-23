using System.Text;
using System.Threading.Channels;
using SwitchGuard.Domain;
namespace SwitchGuard.Services;

// In-process Telnet server for the demo stand: a login prompt and a tiny CLI that
// never touches equipment. It speaks real Telnet negotiation so the terminal path
// is the same as on the stand.
public sealed class DemoConsole : Stream {
    private readonly Channel<byte[]> output = Channel.CreateUnbounded<byte[]>();
    private readonly StringBuilder input = new();
    private readonly string model, name;
    private readonly bool router;
    private byte[]? pending; private int offset;
    private enum Stage { User, Password, Cli, Closed }
    private Stage stage = Stage.User;
    private string user = "";
    private int skip; private bool afterIac, inSub, lastWasCr;

    public DemoConsole(string address, string deviceName, string deviceModel, string profile) {
        router = profile == "router";
        name = deviceName == "" ? address : deviceName;
        model = deviceModel == "" ? (router ? "RouterOS" : "D-Link") : deviceModel;
        Emit([255, 251, 1, 255, 251, 3]); // WILL ECHO, WILL SGA
        Text($"\r\n{model}\r\nДемонстрационная консоль SwitchGuard: команды не отправляются на оборудование.\r\n\r\n{(router ? "Login: " : "UserName:")}");
    }

    private void Emit(byte[] bytes) => output.Writer.TryWrite(bytes);
    private void Text(string text) => Emit(Encoding.UTF8.GetBytes(text));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) {
        if (pending is null || offset >= pending.Length) {
            if (!await output.Reader.WaitToReadAsync(ct)) return 0;
            if (!output.Reader.TryRead(out pending)) return 0;
            offset = 0;
        }
        var count = Math.Min(buffer.Length, pending.Length - offset);
        pending.AsMemory(offset, count).CopyTo(buffer); offset += count;
        return count;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) {
        foreach (var b in buffer.Span) Receive(b);
        return ValueTask.CompletedTask;
    }

    private void Receive(byte b) {
        if (stage == Stage.Closed) return;
        // Skip the client's negotiation answers and subnegotiations.
        if (inSub) { if (b == 240) inSub = false; return; }
        if (afterIac) { afterIac = false; if (b == 250) inSub = true; else if (b is >= 251 and <= 254) skip = 1; return; }
        if (skip > 0) { skip--; return; }
        if (b == 255) { afterIac = true; return; }
        if (b == '\n' || b == 0) { if (lastWasCr) { lastWasCr = false; return; } }
        lastWasCr = b == '\r';
        if (b is (byte)'\r' or (byte)'\n') { Line(input.ToString()); input.Clear(); return; }
        if (b is 8 or 127) { if (input.Length > 0) { input.Length--; if (stage != Stage.Password) Text("\b \b"); } return; }
        if (b == 3) { input.Clear(); Text("^C\r\n" + Prompt()); return; }
        if (b < 32 || b > 126 || input.Length >= 200) return;
        input.Append((char)b);
        if (stage != Stage.Password) Emit([b]);
    }

    private string Prompt() => router ? $"[{user}@{name}] > " : $"{name}:{user}#";

    private void Line(string line) {
        line = line.Trim();
        switch (stage) {
            case Stage.User:
                if (line == "") { Text("\r\n" + (router ? "Login: " : "UserName:")); return; }
                user = line; stage = Stage.Password; Text("\r\n" + (router ? "Password: " : "PassWord:"));
                return;
            case Stage.Password:
                stage = Stage.Cli; Text($"\r\n\r\nДобро пожаловать, {user}. Это демо: можно попробовать help, show switch, logout.\r\n\r\n{Prompt()}");
                return;
        }
        var command = line.ToLowerInvariant();
        string answer;
        if (command == "") answer = "";
        else if (command is "logout" or "exit" or "quit" or "/quit") {
            Text("\r\nСессия завершена.\r\n"); stage = Stage.Closed; output.Writer.TryComplete(); return;
        }
        else if (command is "help" or "?" or "/?") answer = "Доступно в демо: help, show switch (или /system resource print), logout.";
        else if (command is "show switch" or "/system resource print" or "/system identity print") answer = $"Device Type  : {model}\r\nSystem Name  : {name}\r\nRunning in   : SwitchGuard demo";
        else answer = $"Демо-стенд: команда «{line}» не отправлена на оборудование.";
        Text("\r\n" + (answer == "" ? "" : answer + "\r\n") + Prompt());
    }

    protected override void Dispose(bool disposing) { output.Writer.TryComplete(); base.Dispose(disposing); }
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) { foreach (var b in buffer.AsSpan(offset, count)) Receive(b); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
