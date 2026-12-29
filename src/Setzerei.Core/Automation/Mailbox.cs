// SPDX-License-Identifier: MIT
using System.Net.Sockets;
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using Setzerei.Core.History;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Automation;

/// <summary>
/// Liest ein Postfach über IMAP. Das Zertifikat wird immer geprüft; Mails werden gelesen, ohne sie als gelesen zu markieren – das geschieht erst,
/// wenn ihr Druck feststeht.
/// </summary>
internal static class Mailbox
{
    /// <summary>Verbindet, meldet an und öffnet den Ordner. Fehler sind übersetzt. Nur zu Servern, die der Verwalter eingetragen hat.</summary>
    public static async Task<Session> OpenAsync(AutomationAccessSettings access, MailSource source, string? password, bool write, TimeSpan timeout, ILogger log, CancellationToken ct)
    {
        if (!MailServers.Allows(access.MailServers, source.Host, source.Port)) throw AutomationErrors.MailServerNotAllowed.With(("server", MailServers.Text(source.Host, source.Port)));
        // Sperrlisten holt sonst niemand im Haus; in abgeschotteten Netzen scheiterte daran jeder Abruf.
        var client = new ImapClient { Timeout = (int)timeout.TotalMilliseconds, CheckCertificateRevocation = false };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            await client.ConnectAsync(source.Host.Trim(), source.Port, source.Security switch
            {
                MailSecurity.Tls => SecureSocketOptions.SslOnConnect,
                MailSecurity.StartTls => SecureSocketOptions.StartTls,
                _ => SecureSocketOptions.None,
            }, limit.Token);
            await client.AuthenticateAsync(Encoding.UTF8, source.UserName, password ?? "", limit.Token);
            var folder = source.Folder.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? client.Inbox : await client.GetFolderAsync(source.Folder, limit.Token);
            await folder.OpenAsync(write ? MailKit.FolderAccess.ReadWrite : MailKit.FolderAccess.ReadOnly, limit.Token);
            return new Session(client, folder);
        }
        catch (Exception ex)
        {
            client.Dispose();
            if (ct.IsCancellationRequested) throw;
            throw Translate(ex, source, source.Folder, timeout, log);
        }
    }

    /// <summary>Etwas am Postfach oder auf dem Weg dorthin, auch eine Zeitüberschreitung.</summary>
    public static bool IsFailure(Exception exception, CancellationToken ct) =>
        exception is CommandException or ProtocolException or FolderNotFoundException or ServiceNotConnectedException or ServiceNotAuthenticatedException or IOException or SocketException or TimeoutException || (exception is OperationCanceledException && !ct.IsCancellationRequested);

    /// <summary>
    /// Fehler des Mailservers in eigenen Worten. Was er selbst geantwortet hat, steht nur im Protokoll des Servers: Wer eine Automatik einrichtet, soll
    /// darüber keine fremden Dienste ausfragen können.
    /// </summary>
    public static ApiException Translate(Exception exception, MailSource source, string folder, TimeSpan timeout, ILogger log)
    {
        if (exception is ApiException known) return known;
        log.LogWarning("Postfach {User} auf {Host}:{Port}: {Kind}: {Message}", source.UserName, source.Host, source.Port, exception.GetType().Name, HistoryRules.Cut(exception.Message.Trim(), 500));
        var reason = exception switch
        {
            FolderNotFoundException => new LocalizedText("automation.mailbox.folder", new Dictionary<string, object?> { ["name"] = folder }),
            AuthenticationException or SaslException => new LocalizedText("automation.mailbox.signIn"),
            SslHandshakeException or System.Security.Authentication.AuthenticationException or NotSupportedException => new LocalizedText("automation.mailbox.tls"),
            SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } => new LocalizedText("automation.mailbox.hostUnknown"),
            TimeoutException or OperationCanceledException => new LocalizedText("automation.mailbox.noAnswer", new Dictionary<string, object?> { ["seconds"] = (int)Math.Ceiling(timeout.TotalSeconds) }),
            SocketException or IOException or ServiceNotConnectedException => new LocalizedText("automation.mailbox.unreachable"),
            _ => new LocalizedText("automation.mailbox.refused"),
        };
        return AutomationErrors.MailboxFailed.With(("detail", reason));
    }

    /// <summary>Absender ist eingetragen: ganze Adresse oder <c>@domain</c>.</summary>
    public static bool IsAllowed(IReadOnlyList<string> senders, string address) =>
        senders.Any(s => s.StartsWith('@') ? address.EndsWith(s, StringComparison.OrdinalIgnoreCase) : address.Equals(s, StringComparison.OrdinalIgnoreCase));

    /// <summary>Inhalte einer Mail, die verarbeitet werden sollen.</summary>
    public static IReadOnlyList<(string? Name, byte[] Bytes)> Contents(MimeMessage message, MailSource source)
    {
        if (source.Content == MailContent.Body) return [(null, Encoding.UTF8.GetBytes(message.TextBody ?? message.HtmlBody ?? ""))];
        var result = new List<(string?, byte[])>();
        foreach (var part in message.BodyParts.OfType<MimePart>())
        {
            // Der Name entscheidet, nicht die Kennzeichnung als Anhang: Manche Programme schicken Dateien ohne sie.
            if (string.IsNullOrEmpty(part.FileName) || part.Content is null) continue;
            var name = ServerFolders.SafeName(part.FileName);
            if (!ServerFolders.Matches(source.Pattern, name)) continue;
            using var stream = new MemoryStream();
            part.Content.DecodeTo(stream);
            result.Add((name, stream.ToArray()));
        }
        return result;
    }

    /// <summary>Offener Ordner.</summary>
    public sealed class Session(ImapClient client, IMailFolder folder) : IAsyncDisposable
    {
        public IMailFolder Folder => folder;

        /// <summary>Ungelesene Mails, die noch nicht zum Löschen vorgemerkt sind.</summary>
        public Task<IList<UniqueId>> UnseenAsync(CancellationToken ct) => folder.SearchAsync(SearchQuery.NotSeen.And(SearchQuery.NotDeleted), ct);

        /// <summary>Erledigt eine Mail so, wie es die Automatik will. Gescheiterte bleiben im Ordner und gelten als gelesen.</summary>
        public async Task SettleAsync(UniqueId uid, MailSource source, bool success, CancellationToken ct)
        {
            await folder.AddFlagsAsync(uid, MessageFlags.Seen, silent: true, ct);
            if (!success) return;
            if (source.Afterwards == MailAfterwards.Move)
            {
                var target = await client.GetFolderAsync(source.MoveTo ?? "", ct);
                await folder.MoveToAsync(uid, target, ct);
            }
            else if (source.Afterwards == MailAfterwards.Delete)
            {
                await folder.AddFlagsAsync(uid, MessageFlags.Deleted, silent: true, ct);
                // Nur diese Mail: Ein Aufräumen des ganzen Ordners träfe auch, was ein Mensch vorgemerkt hat.
                if (client.Capabilities.Contains(ImapCapability.UidPlus)) await folder.ExpungeAsync([uid], ct);
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                if (client.IsConnected) await client.DisconnectAsync(true, limit.Token);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Die Arbeit ist getan; ein unsauberer Abschied schadet nicht.
            }
            client.Dispose();
        }
    }
}

/// <summary>Mailserver, die der Verwalter für Automatiken eingetragen hat: Name oder Adresse mit Port, z. B. <c>imap.example.com:993</c>.</summary>
internal static class MailServers
{
    /// <summary>Taugt als Eintrag.</summary>
    public static bool IsValid(string entry) => TryParse(entry, out _, out _);

    /// <summary>Zerlegt einen Eintrag; IPv6-Adressen stehen in eckigen Klammern.</summary>
    public static bool TryParse(string entry, out string host, out int port)
    {
        var text = entry.Trim();
        var at = text.LastIndexOf(':');
        (host, port) = (at < 0 ? "" : text[..at].Trim('[', ']'), 0);
        return at > 0 && (text[0] == '[') == host.Contains(':') && Uri.CheckHostName(host) != UriHostNameType.Unknown && int.TryParse(text[(at + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65_535;
    }

    /// <summary>Schreibweise eines Eintrags.</summary>
    public static string Text(string host, int port) => host.Trim() is var name && name.Contains(':') ? $"[{name}]:{port}" : $"{name}:{port}";

    /// <summary>Server und Port sind eingetragen.</summary>
    public static bool Allows(IReadOnlyList<string> entries, string host, int port) =>
        entries.Any(e => TryParse(e, out var name, out var number) && number == port && name.Equals(host.Trim(), StringComparison.OrdinalIgnoreCase));
}
