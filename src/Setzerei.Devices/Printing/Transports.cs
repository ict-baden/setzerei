// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Plakette.Core.Devices;
using Plakette.Core.Model;
using Plakette.Core.Platform;
using Plakette.Core.Printing;
using Setzerei.Core.Printers;

namespace Setzerei.Core.Printing;

/// <summary>Was ein Übertragungsweg über den Auftrag wissen muss.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Bezeichnung.</param>
/// <param name="User">Wer gedruckt hat.</param>
/// <param name="Language">Sprache der Daten.</param>
/// <param name="DataSha256">Prüfsumme der Druckdaten; nötig, wenn ein anderer Computer sie abholt.</param>
/// <param name="DataSize">Größe der Druckdaten in Bytes, für Angaben zum Fortschritt.</param>
internal sealed record TransportJob(string Id, string Name, string User, PrinterLanguage Language, string? DataSha256 = null, long DataSize = 0);

/// <summary>Fehler beim Übertragen. <see cref="Started"/> entscheidet, ob der Auftrag wiederholt werden darf.</summary>
internal sealed class TransportException(ErrorInfo error, bool started, Exception? inner = null) : Exception($"{error.Code} {error.Key}", inner)
{
    /// <summary>Grund.</summary>
    public ErrorInfo Error { get; } = error;

    /// <summary>Druckdaten können beim Drucker angekommen sein; nie automatisch wiederholen.</summary>
    public bool Started { get; } = started;

    /// <summary>Mehrere Versuche sind ohne Fortschritt gescheitert. Der Auftrag soll angehalten werden, damit die nächsten drankommen.</summary>
    public bool GiveUp { get; init; }

    /// <summary>Die Daten sind sicher nicht vollständig; der Drucker kann mitten in einem Format stehen.</summary>
    public bool Incomplete => Started && Error.Code == PrintingErrors.Interrupted.Code;
}

/// <summary>
/// Weg zum Drucker. Verbinden und Übertragen sind getrennt, weil dazwischen der Auftrag in der Datenbank auf <c>sending</c> wechselt: Bis
/// dahin ist nichts beim Drucker, danach gilt jeder Abbruch als unklar.
/// </summary>
internal interface IPrintTransport
{
    /// <summary>Art des Weges.</summary>
    PrinterConnection Connection { get; }

    /// <summary>Verbindet. Wirft <see cref="TransportException"/> mit <see cref="TransportException.Started"/> = <c>false</c>.</summary>
    Task<IPrintLink> OpenAsync(PrinterTarget printer, TransportJob job, CancellationToken ct);

    /// <summary>
    /// Nach einem Abbruch lässt sich ein halb übertragenes Format mit <see cref="DiscardAsync"/> verwerfen. Das leert den ganzen Puffer des
    /// Druckers, auch frühere Aufträge darin.
    /// </summary>
    bool CanDiscard(PrinterTarget printer, PrinterLanguage language) => false;

    /// <summary>Fragt einen ZPL-Drucker nach seinem Puffer (<see cref="PrintedQuery"/>); <c>null</c>, wenn er nicht antwortet oder der Weg das nicht kann.</summary>
    Task<Plakette.Core.Printing.Jobs.PrinterStatus?> AskAsync(PrinterTarget printer, CancellationToken ct) => Task.FromResult<Plakette.Core.Printing.Jobs.PrinterStatus?>(null);

    /// <summary>Leert den Puffer des Druckers, nach bestem Bemühen. Erst aufrufen, wenn alle betroffenen Aufträge als unklar gespeichert sind.</summary>
    Task DiscardAsync(PrinterTarget printer, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Offene Verbindung für genau einen Auftrag.</summary>
internal interface IPrintLink : IAsyncDisposable
{
    /// <summary>
    /// Überträgt alles. Kehrt zurück, wenn der Drucker alles angenommen hat; sonst <see cref="TransportException"/>.
    /// <paramref name="abort"/> bricht auch mitten in den Daten ab und ist nur für den Verlust des Alleinrechts da.
    /// </summary>
    Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken abort);
}

/// <summary>Gemeinsames der Wege über TCP: Verbinden mit Frist, Schreiben in Stücken mit Frist je Stück, Fehler in Klartextcodes.</summary>
internal abstract class SocketTransport(QueueTimes times)
{
    private const int ChunkSize = 64 * 1024;

    protected QueueTimes Times { get; } = times;

    protected async Task<TcpClient> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var client = new TcpClient { NoDelay = true };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Times.Connect);
        try
        {
            await client.ConnectAsync(host, port, limit.Token);
            return client;
        }
        catch (Exception ex)
        {
            client.Dispose();
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new TransportException(Describe(ex, host, port), started: false, ex);
        }
    }

    /// <summary>Schreibt alle Daten; <paramref name="progress"/> erfährt die Zahl der übergebenen Bytes.</summary>
    protected async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> data, Action<long> progress, CancellationToken abort)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(abort);
        for (var offset = 0; offset < data.Length; offset += ChunkSize)
        {
            limit.CancelAfter(Times.Progress); // die Frist gilt je Stück: Ein langsamer Drucker darf lange brauchen, ein stehender nicht
            var length = Math.Min(ChunkSize, data.Length - offset);
            await stream.WriteAsync(data.Slice(offset, length), limit.Token);
            progress(offset + length);
        }
        limit.CancelAfter(Times.Progress);
        await stream.FlushAsync(limit.Token);
    }

    /// <summary>
    /// Liest und verwirft, bis der Drucker schließt. Schließt er nicht, gilt der Auftrag trotzdem als übertragen; setzt er die Verbindung
    /// zurück, ist offen, ob er alles gelesen hat.
    /// </summary>
    protected async Task DrainAsync(Stream stream, CancellationToken abort)
    {
        using var grace = CancellationTokenSource.CreateLinkedTokenSource(abort);
        grace.CancelAfter(Times.CloseGrace);
        var discard = new byte[1024];
        try
        {
            while (await stream.ReadAsync(discard, grace.Token) > 0)
            {
            }
        }
        catch (OperationCanceledException) when (!abort.IsCancellationRequested)
        {
            // Der Drucker hält die Verbindung offen; übertragen ist trotzdem alles.
        }
    }

    protected ErrorInfo Describe(Exception exception, string host, int port)
    {
        var seconds = (int)Math.Ceiling(Times.Connect.TotalSeconds);
        var socket = Find<SocketException>(exception)?.SocketErrorCode;
        return socket switch
        {
            SocketError.ConnectionRefused => PrintingErrors.Refused.Info(("address", Endpoint(host, port))),
            SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => PrintingErrors.HostNotFound.Info(("host", host)),
            SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.HostDown or SocketError.NetworkDown or SocketError.AddressNotAvailable =>
                PrintingErrors.NoAnswer.Info(("address", Endpoint(host, port)), ("seconds", seconds)),
            null when exception is OperationCanceledException => PrintingErrors.NoAnswer.Info(("address", Endpoint(host, port)), ("seconds", seconds)),
            _ => PrintingErrors.ConnectionFailed.Info(("address", Endpoint(host, port)), ("reason", socket?.ToString() ?? exception.GetType().Name)),
        };
    }

    protected static bool IsNetworkFailure(Exception ex) => ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException or AuthenticationException;

    protected static string Endpoint(string host, int port) => string.Create(CultureInfo.InvariantCulture, $"{(host.Contains(':') ? $"[{host}]" : host)}:{port}");

    protected static T? Find<T>(Exception? exception) where T : Exception
    {
        for (; exception is not null; exception = exception.InnerException) if (exception is T found) return found;
        return null;
    }
}

/// <summary>Rohdaten über TCP, meist Port 9100.</summary>
internal sealed class NetworkPrintTransport(QueueTimes times) : SocketTransport(times), IPrintTransport
{
    public PrinterConnection Connection => PrinterConnection.Network;

    public async Task<IPrintLink> OpenAsync(PrinterTarget printer, TransportJob job, CancellationToken ct)
    {
        if (NetworkTransport.ParseAddress(printer.Address) is not { } target) throw new TransportException(PrintingErrors.AddressInvalid.Info(("address", printer.Address)), started: false);
        return new Link(this, await ConnectAsync(target.Host, target.Port, ct));
    }

    public bool CanDiscard(PrinterTarget printer, PrinterLanguage language) => language == PrinterLanguage.Zpl;

    public Task<Plakette.Core.Printing.Jobs.PrinterStatus?> AskAsync(PrinterTarget printer, CancellationToken ct) => PrintedQuery.AskAsync(printer.Address, Times, ct);

    /// <summary>
    /// Ein halb übertragenes Format bliebe im Drucker stehen und verschmölze mit dem nächsten Auftrag. <c>~JA</c> über eine eigene Verbindung
    /// verwirft es.
    /// </summary>
    public async Task DiscardAsync(PrinterTarget printer, CancellationToken ct)
    {
        if (NetworkTransport.ParseAddress(printer.Address) is not { } target) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(target.Host, target.Port, limit.Token);
            var stream = client.GetStream();
            await stream.WriteAsync("~JA"u8.ToArray(), limit.Token);
            client.Client.Shutdown(SocketShutdown.Send);
            await DrainAsync(stream, limit.Token); // erst danach darf der nächste Auftrag kommen
        }
        catch (Exception ex) when (IsNetworkFailure(ex))
        {
            // Drucker weg; die Aufträge sind ohnehin unklar.
        }
    }

    private sealed class Link(NetworkPrintTransport owner, TcpClient client) : IPrintLink
    {
        public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken abort)
        {
            var sent = 0L;
            var stream = client.GetStream();
            try
            {
                await owner.WriteAsync(stream, data, count => sent = count, abort);
            }
            catch (Exception ex) when (IsNetworkFailure(ex))
            {
                // Hart schließen: Sonst schöbe das Betriebssystem den Rest seines Sendepuffers noch nach, auch hinter ein ~JA.
                // TcpClient.Dispose allein genügt nicht, es beendet die Verbindung immer ordentlich.
                client.Client.Close(0);
                client.Dispose();
                throw new TransportException(PrintingErrors.Interrupted.Info(("sent", sent), ("total", data.Length)), started: true, ex);
            }
            try
            {
                client.Client.Shutdown(SocketShutdown.Send);
                await owner.DrainAsync(stream, abort);
            }
            catch (Exception ex) when (IsNetworkFailure(ex))
            {
                throw new TransportException(PrintingErrors.ResetAfterSend.Info(), started: true, ex);
            }
        }

        public ValueTask DisposeAsync()
        {
            client.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>TCP mit TLS. Vertraut wird allein dem hinterlegten Fingerabdruck; Drucker haben selbst ausgestellte Zertifikate.</summary>
internal sealed class TlsPrintTransport(QueueTimes times) : SocketTransport(times), IPrintTransport
{
    public PrinterConnection Connection => PrinterConnection.Tls;

    public async Task<IPrintLink> OpenAsync(PrinterTarget printer, TransportJob job, CancellationToken ct)
    {
        if (TlsTransport.ParseAddress(printer.Address) is not { } target) throw new TransportException(PrintingErrors.AddressInvalid.Info(("address", printer.Address)), started: false);
        if (TlsTransport.NormalizeFingerprint(printer.CertificateSha256) is not { } expected) throw new TransportException(PrintingErrors.CertificateMismatch.Info(("found", "")), started: false);
        var client = await ConnectAsync(target.Host, target.Port, ct);
        var found = "";
        var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (_, certificate, _, _) =>
        {
            found = certificate is null ? "" : TlsTransport.Fingerprint(certificate);
            return string.Equals(found, expected, StringComparison.OrdinalIgnoreCase);
        });
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Times.Connect);
        try
        {
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = target.Host }, limit.Token);
            return new Link(this, client, stream);
        }
        catch (Exception ex) when (IsNetworkFailure(ex))
        {
            await stream.DisposeAsync();
            client.Dispose();
            ct.ThrowIfCancellationRequested();
            var mismatch = found.Length > 0 && !string.Equals(found, expected, StringComparison.OrdinalIgnoreCase);
            throw new TransportException(mismatch ? PrintingErrors.CertificateMismatch.Info(("found", found)) : Describe(ex, target.Host, target.Port), started: false, ex);
        }
    }

    private sealed class Link(TlsPrintTransport owner, TcpClient client, SslStream stream) : IPrintLink
    {
        public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken abort)
        {
            var sent = 0L;
            try
            {
                await owner.WriteAsync(stream, data, count => sent = count, abort);
            }
            catch (Exception ex) when (IsNetworkFailure(ex))
            {
                throw new TransportException(PrintingErrors.Interrupted.Info(("sent", sent), ("total", data.Length)), started: true, ex);
            }
            try
            {
                await stream.ShutdownAsync();
                await owner.DrainAsync(stream, abort);
            }
            catch (Exception ex) when (IsNetworkFailure(ex))
            {
                throw new TransportException(PrintingErrors.ResetAfterSend.Info(), started: true, ex);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stream.DisposeAsync();
            client.Dispose();
        }
    }
}

/// <summary>
/// LPR nach RFC 1179: Auftrag anmelden, Steuerdatei, Druckdatei; jede Stufe bestätigt der Empfänger mit einem Nullbyte. Die Steuerdatei
/// geht zuerst, damit eine Absage kommt, bevor Druckdaten unterwegs sind. Den Quellport 721–731, den die RFC nennt, verlangt kaum ein
/// Drucker; ohne Administratorrechte wäre er nicht zu haben.
/// </summary>
internal sealed class LprPrintTransport(QueueTimes times) : SocketTransport(times), IPrintTransport
{
    public const int DefaultPort = 515;

    public PrinterConnection Connection => PrinterConnection.Lpr;

    /// <summary><c>host[:port]/warteschlange</c>; ohne Warteschlange gilt <c>lp</c>.</summary>
    public static (string Host, int Port, string Queue)? ParseAddress(string address)
    {
        var slash = address.IndexOf('/', StringComparison.Ordinal);
        var queue = slash < 0 ? "lp" : address[(slash + 1)..].Trim();
        var host = slash < 0 ? address : address[..slash];
        // Der Befehl endet am Zeilenende und trennt mit Leerzeichen: Beides darf im Namen nicht vorkommen.
        if (queue.Length is 0 or > 100 || queue.Any(c => c is <= ' ' or > '~')) return null;
        if (NetworkTransport.ParseAddress(host) is not { } target) return null;
        var given = host.Trim();
        var hasPort = given.StartsWith('[') ? given.Contains("]:", StringComparison.Ordinal) : given.Count(c => c == ':') == 1;
        return (target.Host, hasPort ? target.Port : DefaultPort, queue);
    }

    public async Task<IPrintLink> OpenAsync(PrinterTarget printer, TransportJob job, CancellationToken ct)
    {
        if (ParseAddress(printer.Address) is not { } target) throw new TransportException(PrintingErrors.AddressInvalid.Info(("address", printer.Address)), started: false);
        var client = await ConnectAsync(target.Host, target.Port, ct);
        var link = new Link(this, client, job, target);
        try
        {
            await link.CommandAsync($"\x02{target.Queue}\n", ct);
            return link;
        }
        catch
        {
            await link.DisposeAsync();
            throw;
        }
    }

    private sealed class Link(LprPrintTransport owner, TcpClient client, TransportJob job, (string Host, int Port, string Queue) target) : IPrintLink
    {
        private readonly NetworkStream _stream = client.GetStream();

        public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken abort)
        {
            var host = Clean(Environment.MachineName, 31);
            var number = (int)(Convert.ToUInt32(job.Id[^6..], 16) % 1000);
            var file = string.Create(CultureInfo.InvariantCulture, $"fA{number:000}{host}");
            var title = Clean(job.Name, 99);
            // l = unverändert drucken, auch Steuerzeichen; genau das brauchen Etikettendrucker.
            var control = Encoding.ASCII.GetBytes($"H{host}\nP{Clean(job.User, 31)}\nJ{title}\nld{file}\nUd{file}\nN{title}\n");
            await CommandAsync(string.Create(CultureInfo.InvariantCulture, $"\x02{control.Length} c{file}\n"), abort);
            await ExchangeAsync([.. control, 0], started: false, abort);
            await CommandAsync(string.Create(CultureInfo.InvariantCulture, $"\x03{data.Length} d{file}\n"), abort);

            var sent = 0L;
            try
            {
                await owner.WriteAsync(_stream, data, count => sent = count, abort);
            }
            catch (Exception ex) when (IsNetworkFailure(ex))
            {
                throw new TransportException(PrintingErrors.Interrupted.Info(("sent", sent), ("total", data.Length)), started: true, ex);
            }
            await ExchangeAsync([0], started: true, abort);
        }

        public ValueTask DisposeAsync()
        {
            client.Dispose();
            return ValueTask.CompletedTask;
        }

        public Task CommandAsync(string command, CancellationToken ct) => ExchangeAsync(Encoding.ASCII.GetBytes(command), started: false, ct);

        /// <summary>Schickt eine Stufe und wartet auf ihre Bestätigung.</summary>
        private async Task ExchangeAsync(byte[] bytes, bool started, CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(started ? owner.Times.Progress : owner.Times.Connect);
            var answer = new byte[1];
            try
            {
                await _stream.WriteAsync(bytes, limit.Token);
                if (await _stream.ReadAsync(answer, limit.Token) == 0) throw new IOException("Verbindung vor der Bestätigung geschlossen.");
            }
            catch (Exception ex) when (IsNetworkFailure(ex))
            {
                throw new TransportException(started ? PrintingErrors.ResetAfterSend.Info() : owner.Describe(ex, target.Host, target.Port), started, ex);
            }
            if (answer[0] != 0) throw new TransportException(PrintingErrors.QueueRefused.Info(("queue", target.Queue), ("code", (int)answer[0])), started);
        }

        private static string Clean(string text, int max)
        {
            var result = new string([.. text.Select(c => c is > ' ' and <= '~' ? c : '_')]);
            return result.Length == 0 ? "setzerei" : result[..Math.Min(max, result.Length)];
        }
    }
}

/// <summary>Warteschlange des Betriebssystems über Plakette (CUPS unter Linux, Spooler unter Windows).</summary>
/// <param name="provider">Warteschlangen; ohne Angabe die dieses Rechners.</param>
/// <param name="whole">
/// Das System nimmt einen Auftrag ganz an oder gar nicht (<c>lp</c>). Der Spooler von Windows kann dagegen schon drucken, während er noch
/// annimmt: Dort steht vorher fest, ob es die Warteschlange gibt.
/// </param>
internal sealed class SystemPrintTransport(Func<IPrinterProvider>? provider = null, bool whole = true) : IPrintTransport
{
    private readonly Func<IPrinterProvider> _provider = provider ?? (() => PlakettePlatform.Current.Printers);

    public PrinterConnection Connection => PrinterConnection.System;

    public async Task<IPrintLink> OpenAsync(PrinterTarget printer, TransportJob job, CancellationToken ct)
    {
        var queues = _provider();
        if (!queues.IsSupported) throw new TransportException(PrintingErrors.ConnectionUnsupported.Info(("connection", "system")), started: false);
        if (!whole && !(await Task.Run(queues.List, ct)).Any(q => string.Equals(q.Name, printer.Address, StringComparison.OrdinalIgnoreCase)))
            throw new TransportException(PrintingErrors.SystemQueue.Info(("queue", printer.Address), ("message", queues.UnsupportedReason ?? "")), started: false);
        return new Link(queues, printer.Address, job);
    }

    private sealed class Link(IPrinterProvider queues, string queue, TransportJob job) : IPrintLink
    {
        /// <summary>Antwortet das System so lange nicht, kann es den Auftrag angenommen haben, ohne es noch zu melden.</summary>
        private static readonly TimeSpan Doubtful = TimeSpan.FromSeconds(30);

        public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken abort)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await queues.SendRawAsync(queue, data.ToArray(), job.Name, abort);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Plakette sagt, ob das System schon Daten hatte; ohne eindeutige Angabe gilt der Auftrag als begonnen.
                var started = ex is OperationCanceledException || SendStates.Of(ex) != SendState.NotSent || watch.Elapsed >= Doubtful;
                throw new TransportException(PrintingErrors.SystemQueue.Info(("queue", queue), ("message", ex.Message)), started, ex);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Fragt einen ZPL-Drucker, ob er alles gedruckt hat.</summary>
internal static class PrintedQuery
{
    /// <summary>Antwort eines Druckers auf <c>~HS</c>; <c>null</c>, wenn er nicht antwortet.</summary>
    public static async Task<Plakette.Core.Printing.Jobs.PrinterStatus?> AskAsync(string address, QueueTimes times, CancellationToken ct)
    {
        if (NetworkTransport.ParseAddress(address) is not { } target) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(times.StatusAnswer);
        try
        {
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(target.Host, target.Port, limit.Token);
            var stream = client.GetStream();
            await stream.WriteAsync("~HS\r\n"u8.ToArray(), limit.Token);
            var answer = new StringBuilder();
            var buffer = new byte[1024];
            // Drei Zeilen, jede endet mit ETX; mehr als 4 KiB gehört zu keiner Antwort.
            while (answer.Length < 4096 && answer.ToString().Count(c => c == '\x03') < 3)
            {
                var read = await stream.ReadAsync(buffer, limit.Token);
                if (read == 0) break;
                answer.Append(Encoding.Latin1.GetString(buffer, 0, read));
            }
            return Plakette.Core.Printing.Jobs.PrinterStatus.ParseHostStatus(answer.ToString());
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException or IOException or SocketException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Puffer leer, nichts mehr zu drucken, keine Störung.</summary>
    public static bool IsDone(Plakette.Core.Printing.Jobs.PrinterStatus status) =>
        status is { Answered: true, FormatsInBuffer: 0, LabelsRemaining: 0, PartialFormat: false, PaperOut: false, Paused: false, HeadOpen: false, RibbonOut: false };
}
