using System.Text;
namespace SwitchGuard.Infrastructure;

// Client side of Telnet (RFC 854) for an interactive terminal. Separates option
// negotiation from screen data. The parser state survives across reads, so a
// command split between two TCP segments is still recognised.
// Accepted: remote ECHO and SUPPRESS-GO-AHEAD; local SGA, TERMINAL-TYPE and NAWS.
// Everything else is refused once; an option is answered only when its state
// changes, so two peers cannot loop on negotiation.
public sealed class TelnetProtocol {
    private const byte Se = 240, Sb = 250, Will = 251, Wont = 252, Do = 253, Dont = 254, Iac = 255;
    private const byte Echo = 1, Sga = 3, TerminalType = 24, Naws = 31;
    private enum State { Data, Command, Option, Sub, SubCommand }
    private State state;
    private byte verb;
    private readonly List<byte> sub = [];
    private readonly HashSet<byte> remoteOn = [], localOn = [], refusedRemote = [], refusedLocal = [];
    public int Columns { get; private set; } = 80;
    public int Rows { get; private set; } = 24;
    public string TerminalName { get; init; } = "XTERM";

    // Adds screen bytes to data and protocol answers to reply.
    public void Receive(ReadOnlySpan<byte> input, List<byte> data, List<byte> reply) {
        foreach (var b in input) {
            switch (state) {
                case State.Data:
                    if (b == Iac) state = State.Command; else data.Add(b);
                    break;
                case State.Command:
                    if (b == Iac) { data.Add(Iac); state = State.Data; }
                    else if (b is >= Will and <= Dont) { verb = b; state = State.Option; }
                    else if (b == Sb) { sub.Clear(); state = State.Sub; }
                    else state = State.Data; // NOP, GA, AYT and other one-byte commands
                    break;
                case State.Option:
                    Negotiate(verb, b, reply); state = State.Data;
                    break;
                case State.Sub:
                    if (b == Iac) state = State.SubCommand; else if (sub.Count < 512) sub.Add(b);
                    break;
                case State.SubCommand:
                    if (b == Se) { Subnegotiation(reply); state = State.Data; }
                    else if (b == Iac) { if (sub.Count < 512) sub.Add(Iac); state = State.Sub; }
                    else state = State.Data;
                    break;
            }
        }
    }

    private void Negotiate(byte command, byte option, List<byte> reply) {
        switch (command) {
            case Will:
                if (option is Echo or Sga) { if (remoteOn.Add(option)) reply.AddRange([Iac, Do, option]); }
                else if (refusedRemote.Add(option)) reply.AddRange([Iac, Dont, option]);
                break;
            case Wont:
                if (remoteOn.Remove(option)) reply.AddRange([Iac, Dont, option]);
                break;
            case Do:
                if (option is Sga or TerminalType or Naws) {
                    if (localOn.Add(option)) { reply.AddRange([Iac, Will, option]); if (option == Naws) reply.AddRange(WindowSize()); }
                }
                else if (refusedLocal.Add(option)) reply.AddRange([Iac, Wont, option]);
                break;
            case Dont:
                if (localOn.Remove(option)) reply.AddRange([Iac, Wont, option]);
                break;
        }
    }

    private void Subnegotiation(List<byte> reply) {
        // TERMINAL-TYPE SEND (1) is answered with IS (0) and the name.
        if (sub.Count >= 2 && sub[0] == TerminalType && sub[1] == 1 && localOn.Contains(TerminalType)) {
            reply.AddRange([Iac, Sb, TerminalType, 0]); reply.AddRange(Encoding.ASCII.GetBytes(TerminalName)); reply.AddRange([Iac, Se]);
        }
    }

    // Returns the NAWS report to send, or nothing if the server did not ask for it.
    public byte[] Resize(int columns, int rows) {
        Columns = Math.Clamp(columns, 20, 500); Rows = Math.Clamp(rows, 5, 300);
        return localOn.Contains(Naws) ? WindowSize() : [];
    }

    private byte[] WindowSize() {
        var result = new List<byte> { Iac, Sb, Naws };
        foreach (var b in new[] { (byte)(Columns >> 8), (byte)Columns, (byte)(Rows >> 8), (byte)Rows }) { result.Add(b); if (b == Iac) result.Add(Iac); }
        result.AddRange([Iac, Se]);
        return [.. result];
    }

    // Keyboard input from the terminal. Enter (CR) becomes CR LF as in PuTTY;
    // a data byte 255 is doubled so it is not read as a command.
    public static byte[] Encode(string input) {
        var bytes = Encoding.UTF8.GetBytes(input);
        var result = new List<byte>(bytes.Length + 4);
        for (int i = 0; i < bytes.Length; i++) {
            var b = bytes[i];
            if (b == Iac) { result.Add(Iac); result.Add(Iac); }
            else if (b == '\r') { result.Add((byte)'\r'); result.Add((byte)'\n'); if (i + 1 < bytes.Length && bytes[i + 1] == '\n') i++; }
            else result.Add(b);
        }
        return [.. result];
    }
}
