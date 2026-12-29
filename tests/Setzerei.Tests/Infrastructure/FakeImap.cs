// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace Setzerei.Tests;

/// <summary>Kleines Postfach auf 127.0.0.1: so viel IMAP, wie zum Lesen, Kennzeichnen, Verschieben und Löschen nötig ist.</summary>
internal sealed partial class FakeImap : IAsyncDisposable
{
    public const string Password = "Postfach-42";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<Mail>> _folders = new(StringComparer.OrdinalIgnoreCase) { ["INBOX"] = [], ["Gedruckt"] = [] };
    private uint _next = 1;
    private int _connections;

    public FakeImap()
    {
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    public sealed record Mail(uint Uid, byte[] Bytes, string From, string Subject)
    {
        public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Ab diesem Befehl („GREETING“: von Anfang an) antwortet der Server nicht mehr.</summary>
    public string? SilentAt { get; set; }

    /// <summary>Läuft zwischen der Suche nach ungelesenen Mails und ihrer Antwort.</summary>
    public Func<Task>? AfterSearch { get; set; }

    /// <summary>Läuft, bevor eine Mail gekennzeichnet wird.</summary>
    public Func<Task>? BeforeStore { get; set; }

    /// <summary>Verbindungen bisher.</summary>
    public int Connections => _connections;

    /// <summary>Kennwörter, mit denen sich jemand anmelden wollte.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Passwords { get; } = new();

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public IReadOnlyList<Mail> In(string folder)
    {
        lock (_gate) return [.. _folders[folder]];
    }

    /// <summary>Legt eine Mail in den Posteingang.</summary>
    public void Deliver(string from, string subject, string body, params (string Name, string Content)[] attachments)
    {
        var builder = new BodyBuilder { TextBody = body };
        foreach (var (name, content) in attachments) builder.Attachments.Add(name, Encoding.UTF8.GetBytes(content));
        using var message = new MimeMessage([MailboxAddress.Parse(from)], [MailboxAddress.Parse("etiketten@firma.example")], subject, builder.ToMessageBody());
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        lock (_gate) _folders["INBOX"].Add(new Mail(_next++, stream.ToArray(), from, subject));
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
        _stop.Dispose();
    }

    private async Task LoopAsync()
    {
        try
        {
            while (true) _ = TalkAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or InvalidOperationException) // auch „Not listening“, wenn das Ende zwischen zwei Verbindungen fällt
        {
            // beendet
        }
    }

    private async Task TalkAsync(TcpClient client)
    {
        Interlocked.Increment(ref _connections);
        try
        {
            using (client)
            {
                if (SilentAt == "GREETING") await Task.Delay(Timeout.Infinite, _stop.Token);
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.Latin1);
                var folder = "INBOX";
                await SendAsync(stream, "* OK bereit\r\n");
                while (await reader.ReadLineAsync(_stop.Token) is { } line)
                {
                    var parts = line.Split(' ', 3);
                    var (tag, command, rest) = (parts[0], parts[1].ToUpperInvariant(), parts.Length > 2 ? parts[2] : "");
                    if (command == "UID")
                    {
                        var inner = rest.Split(' ', 2);
                        (command, rest) = ("UID " + inner[0].ToUpperInvariant(), inner.Length > 1 ? inner[1] : "");
                    }
                    if (SilentAt == command) await Task.Delay(Timeout.Infinite, _stop.Token);
                    var answer = "OK fertig";
                    switch (command)
                    {
                        case "CAPABILITY":
                            await SendAsync(stream, "* CAPABILITY IMAP4rev1 UIDPLUS MOVE AUTH=PLAIN SASL-IR\r\n");
                            break;
                        case "AUTHENTICATE":
                            Passwords.Enqueue(Encoding.UTF8.GetString(Convert.FromBase64String(rest.Split(' ')[^1])).Split('\0')[^1]);
                            if (Passwords.Last() != Password) answer = "NO [AUTHENTICATIONFAILED] falsches Kennwort";
                            break;
                        case "LIST":
                            var wanted = rest.Split(' ')[^1].Trim('"');
                            lock (_gate)
                            {
                                if (wanted.Length == 0) Send(stream, "* LIST (\\Noselect) \"/\" \"\"\r\n");
                                foreach (var name in _folders.Keys.Where(f => wanted == "*" || f.Equals(wanted, StringComparison.OrdinalIgnoreCase))) Send(stream, $"* LIST () \"/\" \"{name}\"\r\n");
                            }
                            break;
                        case "SELECT" or "EXAMINE":
                            folder = rest.Trim('"', ' ');
                            await SendAsync(stream, $"* FLAGS (\\Seen \\Deleted)\r\n* OK [PERMANENTFLAGS (\\Seen \\Deleted)] ok\r\n* {In(folder).Count} EXISTS\r\n* 0 RECENT\r\n* OK [UIDVALIDITY 7] ok\r\n* OK [UIDNEXT {_next}] ok\r\n");
                            answer = command == "SELECT" ? "OK [READ-WRITE] offen" : "OK [READ-ONLY] offen";
                            break;
                        case "UID SEARCH":
                            var found = string.Concat(In(folder).Where(m => !m.Flags.Contains("\\Seen") && !m.Flags.Contains("\\Deleted")).Select(m => $" {m.Uid}"));
                            if (AfterSearch is { } after) await after();
                            await SendAsync(stream, $"* SEARCH{found}\r\n");
                            break;
                        case "UID FETCH":
                            await FetchAsync(stream, folder, rest);
                            break;
                        case "UID STORE":
                            if (BeforeStore is { } before) await before();
                            lock (_gate) foreach (var mail in Pick(folder, rest)) foreach (Match flag in Flag().Matches(rest)) mail.Flags.Add(flag.Value);
                            break;
                        case "UID MOVE":
                            var target = rest.Split(' ', 2)[1].Trim('"');
                            lock (_gate)
                            {
                                foreach (var mail in Pick(folder, rest).ToList())
                                {
                                    Send(stream, $"* {_folders[folder].IndexOf(mail) + 1} EXPUNGE\r\n");
                                    _folders[folder].Remove(mail);
                                    _folders[target].Add(mail);
                                }
                            }
                            break;
                        case "UID EXPUNGE":
                            lock (_gate) foreach (var mail in Pick(folder, rest).Where(m => m.Flags.Contains("\\Deleted")).ToList()) _folders[folder].Remove(mail);
                            break;
                        case "LOGOUT":
                            await SendAsync(stream, $"* BYE\r\n{tag} OK\r\n");
                            return;
                        case "NOOP" or "CLOSE" or "UNSELECT" or "ID":
                            break;
                        default:
                            answer = "BAD unbekannt";
                            break;
                    }
                    await SendAsync(stream, $"{tag} {answer}\r\n");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Gegenstelle weg oder beendet
        }
    }

    private async Task FetchAsync(NetworkStream stream, string folder, string rest)
    {
        List<(int Number, Mail Mail)> picked;
        lock (_gate) picked = [.. Pick(folder, rest).Select(m => (_folders[folder].IndexOf(m) + 1, m))];
        foreach (var (number, mail) in picked)
        {
            if (rest.Contains("BODY", StringComparison.OrdinalIgnoreCase))
            {
                await SendAsync(stream, $"* {number} FETCH (UID {mail.Uid} BODY[] {{{mail.Bytes.Length}}}\r\n");
                await stream.WriteAsync(mail.Bytes, _stop.Token);
                await SendAsync(stream, ")\r\n");
                continue;
            }
            var address = mail.From.Split('@');
            var from = $"((NIL NIL \"{address[0]}\" \"{address[1]}\"))";
            await SendAsync(stream, $"* {number} FETCH (UID {mail.Uid} RFC822.SIZE {mail.Bytes.Length} ENVELOPE (NIL \"{mail.Subject}\" {from} {from} {from} NIL NIL NIL NIL NIL))\r\n");
        }
    }

    private IEnumerable<Mail> Pick(string folder, string rest)
    {
        var ranges = rest.Split(' ')[0].Split(',').Select(r => r.Split(':').Select(n => uint.Parse(n, CultureInfo.InvariantCulture)).ToArray()).ToList();
        return _folders[folder].Where(m => ranges.Any(r => m.Uid >= r[0] && m.Uid <= r[^1]));
    }

    private Task SendAsync(NetworkStream stream, string text) => stream.WriteAsync(Encoding.UTF8.GetBytes(text), _stop.Token).AsTask();

    private static void Send(NetworkStream stream, string text) => stream.Write(Encoding.UTF8.GetBytes(text));

    [GeneratedRegex(@"\\\w+")]
    private static partial Regex Flag();
}
