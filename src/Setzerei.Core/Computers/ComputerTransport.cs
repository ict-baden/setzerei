// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Plakette.Core.Model;
using Setzerei.Core.Data;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;

namespace Setzerei.Core.Computers;

/// <summary>Fragen an einen Computer, die nichts drucken: Zustand, Zertifikat, Suche.</summary>
internal interface IComputerAccess
{
    /// <summary>Zustand eines Druckers am Computer <see cref="PrinterTarget.ComputerId"/>. Antwortet der Computer nicht, gilt der Drucker als nicht erreichbar.</summary>
    Task<ProbeResult> ProbeAsync(PrinterTarget target, TimeSpan timeout, CancellationToken ct);

    /// <summary>Fingerabdruck eines TLS-Geräts, ohne ihn zu prüfen.</summary>
    Task<ProbeResult> CertificateAsync(PrinterTarget target, TimeSpan timeout, CancellationToken ct);

    /// <summary>Sucht Drucker in einem Netz, das am Computer erlaubt ist.</summary>
    Task<IReadOnlyList<AgentFound>> DiscoverAsync(string computerId, AgentSearch search, CancellationToken ct);
}

/// <summary>
/// Weg über den Agenten eines Computers. Alles läuft über die Tabelle <c>computer_orders</c>, damit weder ein Neustart des Servers noch ein
/// anderer Knoten etwas vergisst: Der Sender schreibt und wartet, der Agent holt ab und meldet (<see cref="AgentService"/>).
/// </summary>
internal sealed class ComputerTransport(Db db, ComputerSignals signals, ComputerTimes times, Clock clock, IHostApplicationLifetime lifetime, ILogger<ComputerTransport> log) : IRemotePrintTransport, IComputerAccess
{
    /// <summary>So viele Versuche, die Druckdaten hinzubringen, dürfen nacheinander ohne jeden Fortschritt bleiben.</summary>
    private const int FutileAttempts = 3;

    /// <summary>Längste Suche in einem Netz.</summary>
    private static readonly TimeSpan LongestSearch = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan AskTime = TimeSpan.FromSeconds(5);

    public PrinterConnection Connection => PrinterConnection.Network;

    // ---- Druckaufträge ----

    public async Task<IPrintLink> OpenAsync(PrinterTarget printer, TransportJob job, CancellationToken ct)
    {
        var id = Ids.New();
        using var ticket = signals.Answer(id);
        var request = new AgentOrder
        {
            Kind = AgentKinds.Print, Target = AgentTarget.Of(printer),
            Job = new AgentJob { Id = job.Id, Name = job.Name, User = job.User, Language = EnumText.Of(job.Language), Sha256 = job.DataSha256 ?? throw new InvalidOperationException("Über einen Computer geht ein Auftrag nur mit Prüfsumme.") },
        };
        await db.WriteAsync(async tx =>
        {
            await RequireOnlineAsync(tx, printer.ComputerId!);
            // Was ein ausgefallener Sender vorbereitet, aber nie freigegeben hat, blockiert den Drucker am Computer sonst bis zum Ablauf.
            await tx.ExecuteAsync("UPDATE computer_orders SET state = 'cancelled', finished_at = @now WHERE printer_id = @Id AND kind = 'print' AND state IN ('offered', 'ready')", new { printer.Id, now = clock.UnixMs });
            await InsertAsync(tx, id, printer.ComputerId!, request, printer.Id, job.Id, job.DataSha256);
        }, ct);
        var link = new Link(this, id, printer.ComputerId!);
        try
        {
            var begun = clock.UnixMs;
            while (true)
            {
                await ticket.WaitAsync(times.Poll, ct);
                var (order, computer) = await LoadAsync(id, ct);
                var name = computer?.Name ?? "";
                switch (order?.State)
                {
                    case OrderStates.Ready:
                        return link;
                    case OrderStates.Failed when order.ErrorInfo is { } failure && failure.Code != PrintingErrors.DataStalled.Code:
                        throw new TransportException(failure, started: false);
                    case OrderStates.Failed:
                        throw NotOpened(order, name);
                    case OrderStates.Offered when computer?.StateAt(clock.UnixMs) != ComputerState.Connected:
                        throw new TransportException(PrintingErrors.ComputerOffline.Info(("computer", name)), started: false);
                    // Große Druckdaten dürfen auf einer langsamen Leitung beliebig lange brauchen, solange sie vorankommen.
                    case OrderStates.Offered when clock.UnixMs < Math.Min(Math.Max(begun, order.LoadedAt ?? 0) + (long)times.Stalled.TotalMilliseconds, order.SeenAt + (long)times.PickUp.TotalMilliseconds):
                        break;
                    default:
                        throw NotOpened(order, name);
                }
            }
        }
        catch (TransportException ex) when (ex.Error.Code == PrintingErrors.DataStalled.Code || ex.Error.Code == PrintingErrors.DataTransfer.Code)
        {
            await WithdrawAsync(id, printer.ComputerId!, ex.Error);
            throw new TransportException(ex.Error, started: false, ex) { GiveUp = await IsFutileAsync(job.Id) };
        }
        catch
        {
            await link.DisposeAsync();
            throw;
        }

        // Hat der Agent begonnen, die Druckdaten zu holen, liegt es an der Leitung, sonst am Computer oder am Drucker dort.
        TransportException NotOpened(OrderRow? order, string name) => new(
            order?.Loaded is { } loaded && loaded < job.DataSize ? PrintingErrors.DataStalled.Info(("computer", name), ("percent", (int)(loaded * 100 / job.DataSize))) : PrintingErrors.ComputerNoAnswer.Info(("computer", name)), started: false);
    }

    /// <summary>
    /// Sind die letzten Versuche dieses Auftrags alle an den Druckdaten gescheitert, ohne dass mehr davon ankam als zuvor? Danach beginnt die
    /// Zählung neu: Gibt jemand den Auftrag wieder frei, hat er dieselbe Zahl von Versuchen.
    /// </summary>
    private Task<bool> IsFutileAsync(string jobId) => db.WriteAsync(async tx =>
    {
        long best = -1;
        var futile = 1;
        foreach (var order in await tx.QueryAsync<OrderRow>("SELECT * FROM computer_orders WHERE job_id = @jobId AND kind = 'print' ORDER BY created_at, id", new { jobId }))
        {
            if (order.ErrorInfo?.Code is not { } code || (code != PrintingErrors.DataStalled.Code && code != PrintingErrors.DataTransfer.Code)) continue;
            futile = (order.Loaded ?? 0) > best ? 1 : futile + 1;
            best = Math.Max(best, order.Loaded ?? 0);
        }
        if (futile < FutileAttempts) return false;
        await tx.ExecuteAsync("UPDATE computer_orders SET job_id = NULL WHERE job_id = @jobId AND finished_at IS NOT NULL", new { jobId });
        return true;
    }, CancellationToken.None);

    public async Task<bool> BeginAsync(DbTx tx, string jobId, IPrintLink link)
    {
        var order = link as Link;
        await tx.ExecuteAsync("UPDATE computer_orders SET job_id = NULL WHERE job_id = @jobId AND id <> @order", new { jobId, order = order?.OrderId ?? "" });
        if (order is null) return true;
        if (await tx.ExecuteAsync("UPDATE computer_orders SET state = 'released', released_at = @now, seen_at = @now WHERE id = @OrderId AND state = 'ready'", new { order.OrderId, now = clock.UnixMs }) != 1) return false;
        signals.WorkAfter(tx, order.ComputerId);
        return true;
    }

    public async Task ResumeAsync(string jobId, CancellationToken abort)
    {
        var order = await db.ReadAsync(r => r.FirstAsync<OrderRow>("SELECT * FROM computer_orders WHERE job_id = @jobId AND kind = 'print' ORDER BY created_at DESC, id DESC LIMIT 1", new { jobId }), abort);
        if (order is null or { State: OrderStates.Offered or OrderStates.Ready }) throw new TransportException(PrintingErrors.SenderLost.Info(), started: true);
        await ResultAsync(order.Id, abort);
    }

    /// <summary>Wartet, bis feststeht, was aus einem freigegebenen Auftrag wurde.</summary>
    private async Task ResultAsync(string id, CancellationToken abort)
    {
        using var ticket = signals.Answer(id);
        using var end = CancellationTokenSource.CreateLinkedTokenSource(abort, lifetime.ApplicationStopping);
        while (true)
        {
            try
            {
                var (order, computer) = await LoadAsync(id, end.Token);
                var args = ("computer", (object?)(computer?.Name ?? ""));
                switch (order?.State)
                {
                    case OrderStates.Done:
                        return;
                    case OrderStates.Failed:
                        throw new TransportException(order.ErrorInfo ?? PrintingErrors.SendFailed.Info(), order.Started);
                    case OrderStates.Cancelled:
                        throw new TransportException(PrintingErrors.ComputerNoAnswer.Info(args), started: false);
                    case null or OrderStates.Abandoned:
                        throw new TransportException(PrintingErrors.ComputerLost.Info(args), started: true);
                    case OrderStates.Released when clock.UnixMs > order.ReleasedAt + (long)times.PickUp.TotalMilliseconds || computer?.StateAt(clock.UnixMs) != ComputerState.Connected:
                        // Zurückziehen und übergeben schließen sich in der Datenbank aus: Entweder hat der Agent den Auftrag oder keiner.
                        await SetAsync(id, OrderStates.Released, OrderStates.Cancelled, end.Token);
                        continue;
                    case OrderStates.Handed when computer is null || clock.UnixMs > Math.Max(computer.SeenUntil, order.SeenAt) + (long)times.Grace.TotalMilliseconds:
                        await SetAsync(id, OrderStates.Handed, OrderStates.Abandoned, end.Token);
                        continue;
                }
                await ticket.WaitAsync(times.Poll, end.Token);
            }
            catch (OperationCanceledException) when (end.IsCancellationRequested)
            {
                throw new TransportPendingException();
            }
            catch (Exception ex) when (ex is not TransportException && db.IsUnavailable(ex))
            {
                log.LogWarning("Ergebnis einer Übertragung über einen Computer ist noch nicht zu lesen: {Message}", ex.Message);
                await Task.Delay(500, CancellationToken.None);
            }
        }
    }

    /// <summary>Wechselt den Stand, wenn er noch <paramref name="from"/> ist.</summary>
    private Task SetAsync(string id, string from, string to, CancellationToken ct) => db.WriteAsync(tx => tx.ExecuteAsync(
        "UPDATE computer_orders SET state = @to, started = @started, finished_at = @now WHERE id = @id AND state = @from", new { id, from, to, started = to == OrderStates.Abandoned, now = clock.UnixMs }), ct);

    // ---- Puffer ----

    public bool CanDiscard(PrinterTarget printer, PrinterLanguage language) => printer.Connection == PrinterConnection.Network && language == PrinterLanguage.Zpl;

    public async Task<Plakette.Core.Printing.Jobs.PrinterStatus?> AskAsync(PrinterTarget printer, CancellationToken ct)
    {
        var (answer, _) = await CallAsync(printer.ComputerId!, new AgentOrder { Kind = AgentKinds.Ask, Target = AgentTarget.Of(printer) }, AskTime, printer.Id, ct);
        if (answer?.Buffer is not { Answered: true } buffer) return null;
        return new Plakette.Core.Printing.Jobs.PrinterStatus { Answered = true, FormatsInBuffer = buffer.Done ? 0 : 1, PartialFormat = buffer.Partial };
    }

    public Task DiscardAsync(PrinterTarget printer, CancellationToken ct) => CallAsync(printer.ComputerId!, new AgentOrder { Kind = AgentKinds.Discard, Target = AgentTarget.Of(printer) }, AskTime, printer.Id, ct);

    // ---- Abfragen ----

    public async Task<ProbeResult> ProbeAsync(PrinterTarget target, TimeSpan timeout, CancellationToken ct) =>
        Probe(await CallAsync(target.ComputerId!, new AgentOrder { Kind = AgentKinds.Probe, Target = AgentTarget.Of(target) }, timeout, target.Id, ct));

    public async Task<ProbeResult> CertificateAsync(PrinterTarget target, TimeSpan timeout, CancellationToken ct) =>
        Probe(await CallAsync(target.ComputerId!, new AgentOrder { Kind = AgentKinds.Certificate, Target = AgentTarget.Of(target) }, timeout, target.Id, ct));

    public async Task<IReadOnlyList<AgentFound>> DiscoverAsync(string computerId, AgentSearch search, CancellationToken ct)
    {
        var (answer, error) = await CallAsync(computerId, new AgentOrder { Kind = AgentKinds.Discover, Search = search }, LongestSearch, null, ct);
        if (answer is not null) return answer.Found ?? [];
        if (error!.Code == PrintingErrors.TargetNotAllowed.Code) throw PrinterErrors.NetworkNotAllowed.ForField("network", null, ("network", search.Network));
        var name = error.Args?.GetValueOrDefault("computer");
        throw (error.Code == PrintingErrors.ComputerOffline.Code ? ComputerErrors.Offline : ComputerErrors.NoAnswer).With(("computer", name));
    }

    private static ProbeResult Probe((AgentResult? Answer, ErrorInfo? Error) call)
    {
        if (call.Answer?.Probe is { } probe) return probe.ToResult();
        var code = call.Error?.Code;
        return code == PrintingErrors.TargetNotAllowed.Code ? new ProbeResult(PrinterHealth.Error, [PrinterReasons.TargetNotAllowed]) : new ProbeResult(PrinterHealth.Offline, [PrinterReasons.ComputerOffline]);
    }

    /// <summary>Stellt eine Frage und wartet auf die Antwort. Entweder Antwort oder Fehler ist gesetzt.</summary>
    private async Task<(AgentResult? Answer, ErrorInfo? Error)> CallAsync(string computerId, AgentOrder request, TimeSpan timeout, string? printerId, CancellationToken ct)
    {
        var id = Ids.New();
        using var ticket = signals.Answer(id);
        var name = "";
        try
        {
            name = await db.WriteAsync(async tx =>
            {
                var computer = await RequireOnlineAsync(tx, computerId);
                await InsertAsync(tx, id, computerId, request with { TimeoutMs = (int)timeout.TotalMilliseconds }, printerId, null, null);
                return computer.Name;
            }, ct);
        }
        catch (TransportException ex)
        {
            return (null, ex.Error);
        }
        var final = false;
        try
        {
            var deadline = clock.UnixMs + (long)(timeout + times.Answer).TotalMilliseconds;
            while (clock.UnixMs < deadline)
            {
                await ticket.WaitAsync(times.Poll, ct);
                var (order, computer) = await LoadAsync(id, ct);
                final = order is null || OrderStates.IsFinal(order.State);
                if (order?.State == OrderStates.Done) return SetzereiJson.Read<AgentResult>(order.Answer) is { } answer ? (answer, null) : (null, PrintingErrors.ComputerNoAnswer.Info(("computer", name)));
                if (order?.State == OrderStates.Failed) return (null, order.ErrorInfo ?? PrintingErrors.ComputerNoAnswer.Info(("computer", name)));
                if (final || computer?.StateAt(clock.UnixMs) != ComputerState.Connected) return (null, PrintingErrors.ComputerOffline.Info(("computer", name)));
            }
            return (null, PrintingErrors.ComputerNoAnswer.Info(("computer", name)));
        }
        finally
        {
            if (!final) await WithdrawAsync(id, computerId);
        }
    }

    // ---- Innen ----

    private async Task<ComputerRow> RequireOnlineAsync(DbTx tx, string computerId)
    {
        var computer = await ComputerStore.FindAsync(tx, computerId);
        return computer?.StateAt(clock.UnixMs) == ComputerState.Connected ? computer : throw new TransportException(PrintingErrors.ComputerOffline.Info(("computer", computer?.Name ?? "")), started: false);
    }

    private async Task InsertAsync(DbTx tx, string id, string computerId, AgentOrder request, string? printerId, string? jobId, string? sha256)
    {
        await tx.ExecuteAsync(
            """
            INSERT INTO computer_orders (id, computer_id, kind, state, printer_id, job_id, request, data_sha256, created_at, seen_at, started)
            VALUES (@id, @computerId, @Kind, 'offered', @printerId, @jobId, @request, @sha256, @now, @now, 0)
            """, new { id, computerId, request.Kind, printerId, jobId, request = SetzereiJson.Write(request), sha256, now = clock.UnixMs });
        signals.WorkAfter(tx, computerId);
    }

    private Task<(OrderRow? Order, ComputerRow? Computer)> LoadAsync(string id, CancellationToken ct) => db.ReadAsync(async r =>
    {
        var order = await r.FirstAsync<OrderRow>("SELECT * FROM computer_orders WHERE id = @id", new { id });
        return (order, order is null ? null : await ComputerStore.FindAsync(r, order.ComputerId));
    }, ct);

    /// <summary>Zieht zurück, was noch nicht zum Senden freigegeben ist. Gelingt das nicht, gibt der Agent die Verbindung von selbst auf.</summary>
    private async Task WithdrawAsync(string id, string computerId, ErrorInfo? error = null)
    {
        try
        {
            await db.WriteAsync(async tx =>
            {
                if (await tx.ExecuteAsync("UPDATE computer_orders SET state = 'cancelled', error = @error, finished_at = @now WHERE id = @id AND state IN ('offered', 'ready')",
                        new { id, error = error is null ? null : SetzereiJson.Write(error), now = clock.UnixMs }) == 1) signals.WorkAfter(tx, computerId);
            }, CancellationToken.None);
        }
        catch (Exception ex) when (db.IsUnavailable(ex))
        {
            log.LogWarning("Ein Auftrag an einen Computer ließ sich nicht zurückziehen: {Message}", ex.Message);
        }
    }

    private sealed class Link(ComputerTransport owner, string orderId, string computerId) : IPrintLink
    {
        private bool _sent;

        public string OrderId { get; } = orderId;
        public string ComputerId { get; } = computerId;

        /// <summary>Die Daten hat der Agent schon; hier wird nur auf den Ausgang gewartet.</summary>
        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken abort)
        {
            _sent = true;
            return owner.ResultAsync(OrderId, abort);
        }

        public ValueTask DisposeAsync() => _sent ? ValueTask.CompletedTask : new ValueTask(owner.WithdrawAsync(OrderId, ComputerId));
    }
}
