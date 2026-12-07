using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using OperationException = SwitchGuard.Domain.OperationException;
namespace SwitchGuard.Infrastructure;

// Minimal Telnet CLI session for one vendor command (saving the configuration).
// The socket is bound to the lab interface address; the target is validated by the caller.
// Telnet option negotiation is refused except ECHO/SGA, which switch CLIs require.
public static partial class TelnetCli {
    public sealed record Command(string Text, string? Confirm);
    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]")] private static partial Regex Ansi();
    [GeneratedRegex(@"(?:UserName|Username|User Name|Login)\s*:\s*$", RegexOptions.IgnoreCase)] private static partial Regex LoginPrompt();
    [GeneratedRegex(@"Password\s*:\s*$", RegexOptions.IgnoreCase)] private static partial Regex PasswordPrompt();
    [GeneratedRegex(@"[\w\-/().:]+[#>]\s*$")] private static partial Regex CliPrompt();
    [GeneratedRegex(@"(?i)\b(fail(?:ed|ure)?|invalid|error|incorrect|denied|not allowed)\b")] private static partial Regex Failure();

    public static async Task<string> Run(IPAddress local, IPAddress remote, string user, string password, Command command, CancellationToken ct, int port = 23) {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try {
            socket.Bind(new IPEndPoint(local, 0));
            await socket.ConnectAsync(new IPEndPoint(remote, port), timeout.Token);
            var session = new Session(socket);
            var first = await session.Until(t => LoginPrompt().IsMatch(t) || PasswordPrompt().IsMatch(t) || CliPrompt().IsMatch(t), TimeSpan.FromSeconds(15), timeout.Token);
            if (LoginPrompt().IsMatch(first)) {
                await session.Send(user, timeout.Token);
                first = await session.Until(t => PasswordPrompt().IsMatch(t) || CliPrompt().IsMatch(t), TimeSpan.FromSeconds(10), timeout.Token);
            }
            if (PasswordPrompt().IsMatch(first)) {
                await session.Send(password, timeout.Token);
                var after = await session.Until(t => CliPrompt().IsMatch(t) || LoginPrompt().IsMatch(t), TimeSpan.FromSeconds(10), timeout.Token);
                if (LoginPrompt().IsMatch(after) || !CliPrompt().IsMatch(after)) throw new OperationException("Свич отклонил логин или пароль администратора.");
            }
            await session.Send(command.Text, timeout.Token);
            string output;
            if (command.Confirm is { } confirm) {
                var question = await session.Until(t => t.Contains(confirm, StringComparison.OrdinalIgnoreCase) || CliPrompt().IsMatch(t), TimeSpan.FromSeconds(15), timeout.Token);
                if (!question.Contains(confirm, StringComparison.OrdinalIgnoreCase)) throw new OperationException("Свич не запросил подтверждение сохранения: " + Tail(question));
                await session.Send("y", timeout.Token);
                output = question + await session.Until(t => CliPrompt().IsMatch(t), TimeSpan.FromSeconds(45), timeout.Token);
            } else output = await session.Until(t => CliPrompt().IsMatch(t), TimeSpan.FromSeconds(45), timeout.Token);
            var body = output.Replace(command.Text, "", StringComparison.Ordinal);
            if (Failure().IsMatch(body)) throw new OperationException("Свич сообщил об ошибке сохранения: " + Tail(body));
            try { await session.Send("logout", CancellationToken.None); } catch (SocketException) { }
            return Tail(body);
        } catch (OperationException ex) when (password.Length > 0 && ex.Message.Contains(password, StringComparison.Ordinal)) {
            // Device output is quoted in errors; never let it carry the password into the journal.
            throw new OperationException(ex.Message.Replace(password, "***", StringComparison.Ordinal));
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new OperationException("Свич не ответил по Telnet вовремя."); }
        catch (SocketException) { throw new OperationException("Telnet (порт 23) недоступен через интерфейс стенда."); }
    }
    internal static string Clean(string text) => Ansi().Replace(text, "").Replace("\r", "");
    private static string Tail(string text) {
        var lines = Clean(text).Split('\n').Select(l => l.Trim()).Where(l => l != "" && !CliPrompt().IsMatch(l)).ToList();
        var tail = string.Join(" ", lines.TakeLast(3));
        return tail.Length > 200 ? tail[^200..] : tail;
    }

    private sealed class Session(Socket socket) {
        private readonly StringBuilder screen = new();
        public Task Send(string line, CancellationToken ct) => socket.SendAsync(Encoding.ASCII.GetBytes(line + "\r\n"), SocketFlags.None, ct).AsTask();
        public async Task<string> Until(Func<string, bool> done, TimeSpan limit, CancellationToken ct) {
            screen.Clear();
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct); timer.CancelAfter(limit);
            var buffer = new byte[4096];
            while (true) {
                var text = Clean(screen.ToString());
                if (done(text.TrimEnd('\n'))) return text;
                int read;
                try { read = await socket.ReceiveAsync(buffer, SocketFlags.None, timer.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new OperationException("Свич не ответил ожидаемым образом: " + Tail(text)); }
                if (read == 0) throw new OperationException("Свич закрыл Telnet-сессию: " + Tail(text));
                if (screen.Length > 200_000) throw new OperationException("Слишком длинный ответ свича.");
                await Feed(buffer.AsMemory(0, read), ct);
            }
        }
        private async Task Feed(Memory<byte> data, CancellationToken ct) {
            var bytes = data.ToArray(); var reply = new List<byte>();
            for (int i = 0; i < bytes.Length; i++) {
                if (bytes[i] != 255) { if (bytes[i] != 0) screen.Append((char)bytes[i]); continue; }
                if (i + 1 >= bytes.Length) break;
                var verb = bytes[++i];
                if (verb is >= 251 and <= 254 && i + 1 < bytes.Length) {
                    var option = bytes[++i];
                    bool accept = option is 1 or 3; // ECHO, SUPPRESS-GO-AHEAD
                    byte answer = verb switch { 251 => (byte)(accept ? 253 : 254), 253 => (byte)(accept ? 251 : 252), _ => 0 };
                    if (answer != 0) reply.AddRange([255, answer, option]);
                } else if (verb == 250) { while (i + 1 < bytes.Length && !(bytes[i] == 255 && bytes[i + 1] == 240)) i++; i++; }
                else if (verb == 255) screen.Append('ÿ');
            }
            if (reply.Count > 0) await socket.SendAsync(reply.ToArray(), SocketFlags.None, ct);
        }
    }
}
