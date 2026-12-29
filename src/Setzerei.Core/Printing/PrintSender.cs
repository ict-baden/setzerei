// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Plakette.Core.Model;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;

namespace Setzerei.Core.Printing;

/// <summary>Ergebnis eines Schritts an einer Warteschlange.</summary>
/// <param name="Worked">Etwas ist geschehen; gleich weitermachen.</param>
/// <param name="WakeOther">In die Warteschlange dieses Druckers kam ein Auftrag dazu.</param>
internal readonly record struct SendStep(bool Worked, string? WakeOther = null)
{
    public static SendStep Idle => new(false);
}

/// <summary>
/// Arbeitet die Warteschlange eines Druckers ab. Alles hier läuft unter dem Alleinrecht an diesem Drucker, immer ein Auftrag nach dem
/// anderen. Die Reihenfolge ist fest: verbinden, dann in einer Transaktion Alleinrecht und Freigabe prüfen und auf <c>sending</c> setzen,
/// dann das erste Byte. Vor dem ersten Byte darf wiederholt werden, danach nie.
/// </summary>
internal sealed class PrintSender(
    Db db, WriteBatcher batcher, PrintJobStore store, IContentStore content, IEnumerable<IPrintTransport> transports, ISettings settings, NodeInfo node, Clock clock, QueueTimes times, ILogger<PrintSender> log,
    IPrinterDirectory? directory = null, IPrinterStatusSource? status = null, ILibrary? library = null, IApprovalGate? gate = null, IRemotePrintTransport? remote = null)
{
    private readonly Dictionary<PrinterConnection, IPrintTransport> _transports = transports.ToDictionary(t => t.Connection);
    private readonly ConcurrentDictionary<string, long> _silent = new(StringComparer.Ordinal);

    /// <summary>
    /// Aufträge, die noch auf <c>sending</c> stehen, obwohl der Halter des Alleinrechts gerade nichts überträgt, hat ein ausgefallener Sender
    /// zurückgelassen. Sie sind unklar: Niemand weiß, wie weit er kam. Nur was über einen Computer lief, lässt sich noch erfahren: Dort führt
    /// der Agent Buch. Nur zwischen zwei Schritten aufrufen.
    /// </summary>
    public async Task RecoverAsync(ILease lease, string printerId, CancellationToken ct)
    {
        var (jobs, printer) = await db.ReadAsync(async r =>
        {
            var left = await r.QueryAsync<JobRow>("SELECT * FROM print_jobs WHERE is_open = 1 AND printer_id = @printerId AND state = 'sending'", new { printerId });
            return (left, left.Count == 0 || directory is null ? null : (await directory.GetAsync(r, [printerId])).GetValueOrDefault(printerId));
        }, ct);
        foreach (var job in jobs)
        {
            if (remote is not null && await ResumeAsync(lease, job, printer, ct)) continue;
            using var connection = printer is null || status is null ? null : await status.TryConnectAsync(lease, printerId, times.Connect, ct);
            var reachable = printer is not null && (status is null || connection is not null);
            await UnclearAsync(lease, job, reachable ? printer : null, PrintingErrors.SenderLost.Info(), incomplete: false);
            log.LogWarning("Auftrag {Job} an Drucker {Printer} wurde beim Übertragen unterbrochen und ist unklar.", job.Id, printerId);
        }
    }

    /// <summary>Nimmt eine Übertragung über einen Computer wieder auf.</summary>
    /// <returns><c>false</c>, wenn der Auftrag nicht über einen Computer lief.</returns>
    private async Task<bool> ResumeAsync(ILease lease, JobRow job, PrinterInfo? printer, CancellationToken stop)
    {
        try
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, lease.Lost);
            await remote!.ResumeAsync(job.Id, either.Token);
        }
        catch (TransportException ex) when (ex.Error.Code == PrintingErrors.SenderLost.Code)
        {
            return false;
        }
        catch (TransportPendingException)
        {
            throw new OperationCanceledException(stop);
        }
        catch (TransportException ex) when (!ex.Started && printer is not null)
        {
            await SaveAsync(lease, () => PostponeAsync(job.Id, printer, ex.Error, CancellationToken.None, job.Fence));
            return true;
        }
        catch (TransportException ex)
        {
            using var connection = printer is null || status is null ? null : await status.TryConnectAsync(lease, job.PrinterId, times.Connect, stop);
            await UnclearAsync(lease, job, status is null || connection is not null ? printer : null, ex.Error, ex.Incomplete);
            return true;
        }
        var options = await settings.GetAsync<SendingSettings>(CancellationToken.None);
        await SaveAsync(lease, () => FinishAsync(lease, job.Id, job.Fence, printer is null ? null : ConfirmTime(printer, options, job.DataLanguage)));
        return true;
    }

    private IPrintTransport? Transport(PrinterInfo printer) => printer.ComputerId is null ? _transports.GetValueOrDefault(printer.Connection) : remote;

    /// <summary>
    /// Eine begonnene Übertragung ist gescheitert: Der Auftrag wird unklar. Steht der Drucker mitten in einem Format, muss sein Puffer geleert
    /// werden, sonst verschmilzt es mit dem nächsten Auftrag. Dabei gehen auch frühere Aufträge verloren, die er noch nicht gedruckt hat; sie
    /// werden in derselben Transaktion unklar, und erst danach geht der Befehl hinaus. So behauptet auch nach einem Ausfall niemand, sie seien
    /// gedruckt.
    /// </summary>
    private async Task UnclearAsync(ILease lease, JobRow sending, PrinterInfo? printer, ErrorInfo error, bool incomplete)
    {
        IPrintTransport? discard = null;
        if (printer is not null && Transport(printer) is { } transport && transport.CanDiscard(printer.Target, sending.DataLanguage) && (sending.SentTo is null || sending.SentTo == TargetOf(printer)))
        {
            // Ist offen, ob alles ankam, entscheidet der Drucker: Ein vollständiger Auftrag soll weiterdrucken.
            if (incomplete || (await transport.AskAsync(printer.Target, lease.Lost))?.PartialFormat == true) discard = transport;
        }
        var saved = false;
        await SaveAsync(lease, async () => saved = await batcher.WriteAsync(async tx =>
        {
            await lease.AssertHeldAsync(tx);
            if (await LockAsync(tx, sending.Id) is not { JobState: PrintJobState.Sending } job || job.PrinterId != sending.PrinterId || job.Fence != sending.Fence) return false;
            job.Error = SetzereiJson.Write(error);
            job.SentAt = clock.UnixMs;
            await store.ChangeAsync(tx, job, PrintJobState.Unclear, new JobEvent("unclear") { Error = error });
            if (discard is null) return true;
            foreach (var id in await tx.QueryAsync<string>("SELECT id FROM print_jobs WHERE confirm_at IS NOT NULL AND printer_id = @PrinterId ORDER BY sent_at", new { job.PrinterId }))
            {
                if (await LockAsync(tx, id) is not { JobState: PrintJobState.Sent } earlier || (earlier.SentTo is not null && earlier.SentTo != TargetOf(printer!))) continue; // liegt in einem anderen Gerät
                var lost = PrintingErrors.BufferCleared.Info();
                (earlier.Error, earlier.ConfirmAt) = (SetzereiJson.Write(lost), null);
                await store.ChangeAsync(tx, earlier, PrintJobState.Unclear, new JobEvent("unclear") { Error = lost });
            }
            return true;
        }));
        if (saved && discard is not null) await discard.DiscardAsync(printer!.Target, lease.Lost);
    }

    /// <summary>Bearbeitet den vordersten Auftrag.</summary>
    public async Task<SendStep> StepAsync(ILease lease, string printerId, CancellationToken stop)
    {
        var (job, printer, now) = await db.ReadAsync(async r =>
        {
            var time = clock.UnixMs;
            var head = await r.FirstAsync<JobRow>(
                """
                SELECT * FROM print_jobs WHERE is_open = 1 AND printer_id = @printerId AND (state IN ('queued', 'waiting') OR (state = 'held' AND hold_until <= @time))
                ORDER BY queue_order, id LIMIT 1
                """, new { printerId, time });
            return (head, head is null || directory is null ? null : (await directory.GetAsync(r, [printerId])).GetValueOrDefault(printerId), time);
        }, stop);
        if (job is null || directory is null) return SendStep.Idle;
        if (job.JobState == PrintJobState.Held) return await ReleaseAsync(job.Id, stop);
        if (printer is null) return await WithholdAsync(job.Id, printerId, PrintingErrors.PrinterGone.Info(("printer", job.PrinterName)), stop);
        if (!printer.Enabled || printer.Held) return await HandOverAsync(printer, stop);
        if (printer.RedirectToId is { } other && !job.Redirected) return await RedirectAsync(job.Id, printer, other, stop);

        var state = await StatusAsync(printerId, stop);
        if (job.NextAttemptAt > now) return SendStep.Idle;
        if (state is { Health: PrinterHealth.Error } && state.CheckedAt is { } at && clock.Now - at < times.StatusAge)
        {
            var reasons = state.Reasons.DefaultIfEmpty(PrinterReasons.DeviceError).Select(r => new LocalizedText(r)).ToList();
            return await PostponeAsync(job.Id, printer, PrintingErrors.NotReady.Info(("reasons", reasons)), stop);
        }
        return await SendAsync(lease, job, printer, state, stop);
    }

    /// <summary>
    /// Fragt nach, ob übertragene Aufträge gedruckt sind. Ein leerer Puffer ohne Störung heißt: alles, was dieser Sender bis zur Frage
    /// übertragen hat, ist gedruckt – sofern es dasselbe Gerät ist und es zwischendurch nie weg war: Nach dem Einschalten ist der Puffer auch
    /// leer. Antwortet ein Drucker nicht oder ist das nicht sicher, bleibt es bei „gesendet“.
    /// </summary>
    /// <returns>Es wurde gefragt.</returns>
    public async Task<bool> ConfirmAsync(ILease lease, string printerId, CancellationToken stop)
    {
        var asked = clock.UnixMs;
        var (jobs, printer) = await db.ReadAsync(async r =>
        {
            var due = await r.ScalarAsync<long>("SELECT COUNT(*) FROM print_jobs WHERE confirm_at <= @asked AND printer_id = @printerId", new { asked, printerId });
            if (due == 0) return ([], null);
            var open = await r.QueryAsync<JobRow>("SELECT * FROM print_jobs WHERE confirm_at IS NOT NULL AND printer_id = @printerId ORDER BY sent_at LIMIT 200", new { printerId });
            return (open, directory is null ? null : (await directory.GetAsync(r, [printerId])).GetValueOrDefault(printerId));
        }, stop);
        if (jobs.Count == 0) return false;
        var options = await settings.GetAsync<SendingSettings>(stop);
        Plakette.Core.Printing.Jobs.PrinterStatus? answer = null;
        if (printer is not null && CanConfirm(printer, options))
        {
            using var connection = status is null ? null : await status.TryConnectAsync(lease, printerId, times.Connect, stop);
            if (status is not null && connection is null) return false;
            answer = await Transport(printer)!.AskAsync(printer.Target, stop);
            if (answer is null) _silent[printerId] = Stopwatch.GetTimestamp();
        }
        var done = answer is not null && PrintedQuery.IsDone(answer);
        var offline = done && status is not null ? await status.LastOfflineAsync(printerId, stop) : null;
        var target = printer is null ? null : TargetOf(printer);
        var giveUp = asked - (long)TimeSpan.FromMinutes(options.ConfirmMinutes).TotalMilliseconds;
        await batcher.WriteAsync(async tx =>
        {
            foreach (var id in jobs.Select(j => j.Id))
            {
                if (await LockAsync(tx, id) is not { JobState: PrintJobState.Sent } job || job.ConfirmAt is null) continue;
                var sent = job.SentAt ?? 0;
                if ((job.SentTo is not null && target is not null && job.SentTo != target) || (done && offline?.ToUnixTimeMilliseconds() >= sent))
                {
                    job.ConfirmAt = null;
                    await store.UpdateAsync(tx, job, new JobEvent("unconfirmed"));
                }
                else if (done && sent <= asked)
                {
                    job.ConfirmAt = null;
                    await store.ChangeAsync(tx, job, PrintJobState.Printed, new JobEvent("printed"));
                }
                else
                {
                    // Nachfragen in wachsendem Abstand; ohne Antwort oder nach Ablauf der Frist gar nicht mehr.
                    long? next = answer is null || sent < giveUp ? null : asked + Math.Clamp(asked - sent, (long)times.FirstConfirm.TotalMilliseconds, (long)times.MaxRetry.TotalMilliseconds);
                    await tx.ExecuteAsync("UPDATE print_jobs SET confirm_at = @next WHERE id = @id AND state = 'sent'", new { next, id });
                }
            }
        }, stop);
        return true;
    }

    /// <summary>Wartende Aufträge sofort wieder versuchen, wenn ihr Drucker inzwischen bereit ist.</summary>
    public async Task ExpediteAsync(CancellationToken ct)
    {
        if (status is null) return;
        var waiting = await db.ReadAsync(r => r.QueryAsync<string>("SELECT DISTINCT printer_id FROM print_jobs WHERE is_open = 1 AND state = 'waiting' AND next_attempt_at > @now", new { now = clock.UnixMs }), ct);
        if (waiting.Count == 0) return;
        var states = await status.GetAsync(waiting, ct);
        var ready = waiting.Where(id => states.GetValueOrDefault(id)?.Health is PrinterHealth.Ready or PrinterHealth.Warning).ToList();
        if (ready.Count == 0) return;
        await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE print_jobs SET next_attempt_at = 0 WHERE is_open = 1 AND state = 'waiting' AND printer_id {IN ready}", new { ready = JsonList.Of(ready) }), ct);
    }

    /// <summary>
    /// Lässt Drucker weg, die gerade nichts senden sollen; ihre Aufträge warten, ohne dass jemand das Alleinrecht holt. Kann ein anderes Gerät
    /// des Verbunds einen davon übernehmen, bleibt der Drucker dabei.
    /// </summary>
    public async Task<IReadOnlyList<string>> SendableAsync(IReadOnlyList<string> printerIds, CancellationToken ct)
    {
        if (directory is null || printerIds.Count == 0) return [];
        var known = await db.ReadAsync(r => directory.GetAsync(r, [.. printerIds]), ct);
        var result = new List<string>();
        foreach (var id in printerIds)
        {
            if (!known.TryGetValue(id, out var printer) || printer is { Enabled: true, Held: false } || await HandOverTargetAsync(printer, ct) is not null) result.Add(id);
        }
        return result;
    }

    /// <summary>
    /// Ein stillgelegtes oder angehaltenes Gerät sendet nichts. Aufträge für einen Verbund gibt es an das nächste bereite Mitglied ab, alle
    /// anderen warten, bis es wieder darf.
    /// </summary>
    private async Task<SendStep> HandOverAsync(PrinterInfo printer, CancellationToken stop)
    {
        if (await HandOverTargetAsync(printer, stop) is not { } found) return SendStep.Idle;
        var error = (printer.Enabled ? PrintingErrors.QueueHeld : PrintingErrors.PrinterDisabled).Info(("printer", printer.Name));
        var moved = await batcher.WriteAsync(async tx =>
        {
            if (await LockAsync(tx, found.JobId) is not { JobState: PrintJobState.Queued or PrintJobState.Waiting } job || job.PrinterId != printer.Id) return false;
            await SwitchAsync(tx, job, printer, found.Next, error);
            return true;
        }, stop);
        return new SendStep(true, moved ? found.Next.Id : null);
    }

    /// <summary>Der vorderste wartende Auftrag, den ein anderes Mitglied seines Verbunds übernehmen kann.</summary>
    private async Task<(string JobId, PrinterInfo Next)?> HandOverTargetAsync(PrinterInfo printer, CancellationToken ct)
    {
        var (jobs, members) = await db.ReadAsync(async r =>
        {
            // Nur Aufträge für einen Verbund, davon genug, um an einem vorbeizukommen, den keiner übernehmen kann.
            var rows = await r.QueryAsync<JobRow>(
                "SELECT * FROM print_jobs WHERE is_open = 1 AND printer_id = @Id AND state IN ('queued', 'waiting') AND member_ids IS NOT NULL ORDER BY queue_order, id LIMIT 100", new { printer.Id });
            return (rows, rows.Count == 0 ? new Dictionary<string, PrinterInfo>() : await directory!.GetAsync(r, [.. rows.SelectMany(j => j.Members).Distinct()]));
        }, ct);
        if (jobs.Count == 0) return null;
        var states = await StatesAsync([.. members.Keys], ct);
        foreach (var job in jobs)
        {
            // Was schon versucht wurde, zählt hier nicht: Dieses Gerät fällt aus, jedes bereite ist besser.
            if (NextReady(job.Members.Where(m => m != printer.Id), printer, members, states) is { } next) return (job.Id, next);
        }
        return null;
    }

    private async Task<SendStep> SendAsync(ILease lease, JobRow job, PrinterInfo printer, PrinterStatusInfo? state, CancellationToken stop)
    {
        if (Transport(printer) is not { } transport)
        {
            return await PostponeAsync(job.Id, printer, PrintingErrors.ConnectionUnsupported.Info(("connection", EnumText.Of(printer.Connection))), stop);
        }
        var data = job.DataSha256 is null ? null : await content.GetAsync(job.DataSha256, stop);
        if (data is null) return await FailAsync(job.Id, PrintingErrors.DataMissing.Info(), stop);

        using var connection = status is null ? null : await status.TryConnectAsync(lease, printer.Id, times.Connect, stop);
        if (status is not null && connection is null) return SendStep.Idle; // die Zustandsabfrage hängt noch am Gerät; der nächste Takt versucht es wieder
        var user = PrincipalRef.FromColumn(job.CreatedBy)?.Name ?? "";
        IPrintLink? link;
        try
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, lease.Lost);
            link = await OpenAsync(transport, job.Id, printer, new TransportJob(job.Id, job.Name ?? job.FileName ?? job.Id, job.OnBehalfOf ?? user, job.DataLanguage, job.DataSha256, data.Length), either.Token);
        }
        catch (TransportException ex)
        {
            // Kommen nur die Druckdaten nicht hin, sagt das nichts über den Drucker.
            if (ex.Error.Code != PrintingErrors.DataStalled.Code && ex.Error.Code != PrintingErrors.DataTransfer.Code) await ReportAsync(printer.Id, PrinterHealth.Offline, ReasonOf(ex.Error));
            return await PostponeAsync(job.Id, printer, ex.Error, stop, giveUp: ex.GiveUp);
        }
        if (link is null) return new SendStep(true);
        await using (link)
        {
            if (!await BeginAsync(lease, job.Id, printer, link, stop)) return new SendStep(true);
            // Ab hier gibt es kein Zurück mehr: Beenden des Servers wartet, nur der Verlust des Alleinrechts bricht ab.
            try
            {
                await link.SendAsync(data, lease.Lost);
            }
            catch (TransportException ex) when (!ex.Started)
            {
                await SaveAsync(lease, () => PostponeAsync(job.Id, printer, ex.Error, CancellationToken.None, lease.Fence));
                return new SendStep(true);
            }
            catch (TransportPendingException)
            {
                return SendStep.Idle; // der Server hört auf; der Auftrag wird nach dem Neustart wieder aufgenommen
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var failure = ex as TransportException;
                if (failure is null) log.LogError(ex, "Senden von Auftrag {Job} an {Printer} ist unerwartet gescheitert.", job.Id, printer.Name);
                await link.DisposeAsync(); // viele Drucker nehmen nur eine Verbindung an
                (job.Fence, job.SentTo) = (lease.Fence, TargetOf(printer));
                await UnclearAsync(lease, job, printer, failure?.Error ?? PrintingErrors.SendFailed.Info(), failure?.Incomplete ?? false);
                return new SendStep(true);
            }
        }
        var options = await settings.GetAsync<SendingSettings>(CancellationToken.None);
        await SaveAsync(lease, () => FinishAsync(lease, job.Id, lease.Fence, ConfirmTime(printer, options, job.DataLanguage)));
        if (state?.Health == PrinterHealth.Offline) await ReportAsync(printer.Id, PrinterHealth.Ready, null);
        return new SendStep(true);
    }

    /// <summary>
    /// Verbindet. Über einen anderen Computer kann das auf einer langsamen Leitung Minuten dauern, weil er zuerst die Druckdaten holt; wird der
    /// Auftrag inzwischen abgebrochen, angehalten oder verlegt, soll er die folgenden nicht länger aufhalten.
    /// </summary>
    /// <returns><c>null</c>, wenn der Auftrag nicht mehr hierher gehört.</returns>
    private async Task<IPrintLink?> OpenAsync(IPrintTransport transport, string id, PrinterInfo printer, TransportJob request, CancellationToken ct)
    {
        if (printer.ComputerId is null) return await transport.OpenAsync(printer.Target, request, ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var open = transport.OpenAsync(printer.Target, request, limit.Token);
        while (await Task.WhenAny(open, Task.Delay(times.Poll, CancellationToken.None)) != open)
        {
            try
            {
                if (await db.ReadAsync(async r => await PrintJobStore.FindAsync(r, id) is { } job && await IsDueAsync(r, job, printer), CancellationToken.None)) continue;
            }
            catch (Exception ex) when (db.IsUnavailable(ex))
            {
                continue; // der Weg selbst merkt es auch
            }
            await limit.CancelAsync();
            break;
        }
        try
        {
            return await open;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Darf der Auftrag noch an diesen Drucker, so wie er gelesen wurde?</summary>
    private async Task<bool> IsDueAsync(DbSession session, JobRow job, PrinterInfo printer)
    {
        if (job.JobState is not (PrintJobState.Queued or PrintJobState.Waiting) || job.PrinterId != printer.Id) return false;
        return (await directory!.GetAsync(session, [printer.Id])).GetValueOrDefault(printer.Id) is { Enabled: true, Held: false } now
            && TargetOf(now) == TargetOf(printer) && now.CertificateSha256 == printer.CertificateSha256 && (now.RedirectToId is null || job.Redirected);
    }

    /// <summary>
    /// Setzt den Auftrag auf <c>sending</c>. In derselben Transaktion steht fest, dass das Alleinrecht noch gilt, niemand den Auftrag
    /// oder seine Warteschlange inzwischen angehalten hat, der Drucker noch derselbe und die Vorlage freigegeben ist.
    /// </summary>
    private Task<bool> BeginAsync(ILease lease, string id, PrinterInfo printer, IPrintLink link, CancellationToken ct) => batcher.WriteAsync(async tx =>
    {
        await lease.AssertHeldAsync(tx);
        // Zwischen dem Lesen des Druckers und jetzt lagen Verbinden und Anstehen; so lange kann viel passieren.
        if (await LockAsync(tx, id) is not { } job || !await IsDueAsync(tx, job, printer)) return false;
        if (job.RevisionId is not null && library is not null)
        {
            var revision = await library.RevisionAsync(tx, job.RevisionId);
            var reason = revision is null ? PrintingErrors.TemplateGone.Info() : gate is null ? null : await gate.WithdrawnAsync(tx, revision, job.Published);
            if (reason is not null)
            {
                await HoldAsync(tx, job, reason);
                return false;
            }
        }
        if (remote is not null && !await remote.BeginAsync(tx, id, link)) return false;
        (job.Fence, job.Node, job.Error, job.NextAttemptAt) = (lease.Fence, node.Id, null, 0);
        job.Attempts++;
        job.SentTo = TargetOf(printer);
        await store.ChangeAsync(tx, job, PrintJobState.Sending, new JobEvent("sending") { Details = Printer(printer.Name) });
        return true;
    }, ct);

    /// <summary>Weg und Adresse eines Druckers: Was dorthin ging, kann nur bestätigen, wer noch dort ist.</summary>
    internal static string TargetOf(PrinterInfo printer) => printer.Target.Key;

    private Task FinishAsync(ILease lease, string id, long? fence, long? confirmAt) => batcher.WriteAsync(async tx =>
    {
        await lease.AssertHeldAsync(tx);
        if (await LockAsync(tx, id) is not { JobState: PrintJobState.Sending } job || job.Fence != fence) return;
        (job.Error, job.SentAt, job.ConfirmAt) = (null, clock.UnixMs, confirmAt);
        await store.ChangeAsync(tx, job, PrintJobState.Sent, new JobEvent("sent"));
    });

    /// <summary>
    /// Hält das Ergebnis einer Übertragung fest, auch wenn die Datenbank gerade fehlt. Gelingt es bis zum Verlust des Alleinrechts nicht,
    /// bleibt der Auftrag auf <c>sending</c>, und der nächste Halter erklärt ihn für unklar.
    /// </summary>
    private async Task SaveAsync(ILease lease, Func<Task> save)
    {
        while (true)
        {
            try
            {
                await save();
                return;
            }
            catch (Exception ex) when (db.IsUnavailable(ex) && !lease.Lost.IsCancellationRequested)
            {
                log.LogWarning("Ergebnis einer Übertragung ist noch nicht gespeichert: {Message}", ex.Message);
                await Task.Delay(500, CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Vor dem ersten Byte gescheitert: im Verbund zum nächsten Gerät, sonst warten. Der Abstand der Versuche wächst. <paramref name="fence"/>
    /// ist das Alleinrecht, unter dem gesendet wurde: Hat inzwischen ein anderer Sender neu begonnen, geht ihn diese Absage nichts an. Mit
    /// <paramref name="giveUp"/> wird der Auftrag angehalten statt wiederholt, damit die übrigen drankommen.
    /// </summary>
    private async Task<SendStep> PostponeAsync(string id, PrinterInfo printer, ErrorInfo error, CancellationToken ct, long? fence = null, bool giveUp = false)
    {
        var next = await NextMemberAsync(id, printer, ct);
        var other = await batcher.WriteAsync(async tx =>
        {
            if (await LockAsync(tx, id) is not { } job || job.PrinterId != printer.Id || job.JobState is not (PrintJobState.Queued or PrintJobState.Waiting or PrintJobState.Sending)
                || (job.JobState == PrintJobState.Sending && job.Fence != fence)) return null;
            var known = job.ErrorInfo;
            job.Error = SetzereiJson.Write(error);
            if (next is not null)
            {
                await SwitchAsync(tx, job, printer, next, error);
                return next.Id;
            }
            if (job.JobState != PrintJobState.Sending) job.Attempts++; // beim Senden schon gezählt
            if (giveUp)
            {
                await HoldAsync(tx, job, error);
                return null;
            }
            job.TriedIds = null; // beim nächsten Mal kommen alle Geräte des Verbunds wieder in Frage
            job.NextAttemptAt = clock.UnixMs + Backoff(job.Attempts);
            if (job.JobState != PrintJobState.Waiting) await store.ChangeAsync(tx, job, PrintJobState.Waiting, new JobEvent("postponed") { Error = error });
            else await store.UpdateAsync(tx, job, known?.Key == error.Key ? null : new JobEvent("postponed") { Error = error });
            return null;
        }, ct);
        return new SendStep(true, other);
    }

    /// <summary>Legt den Auftrag in die Warteschlange eines anderen Geräts seines Verbunds.</summary>
    private Task SwitchAsync(DbTx tx, JobRow job, PrinterInfo from, PrinterInfo to, ErrorInfo error)
    {
        job.Error = SetzereiJson.Write(error);
        job.TriedIds = SetzereiJson.Write(job.Tried.Append(from.Id).Distinct());
        job.PlaceOn(to);
        job.NextAttemptAt = 0;
        var entry = new JobEvent("switched") { Error = error, Details = new Dictionary<string, object?> { ["from"] = from.Name, ["to"] = to.Name } };
        return job.JobState == PrintJobState.Waiting ? store.UpdateAsync(tx, job, entry, moved: true) : store.ChangeAsync(tx, job, PrintJobState.Waiting, entry);
    }

    /// <summary>Nächstes Gerät des Verbunds, das noch nicht versucht wurde und annehmen kann.</summary>
    private async Task<PrinterInfo?> NextMemberAsync(string id, PrinterInfo current, CancellationToken ct)
    {
        if (directory is null) return null;
        var (ids, members) = await db.ReadAsync(async r =>
        {
            var job = await PrintJobStore.FindAsync(r, id);
            var left = job is null ? [] : job.Members.Except(job.Tried).Where(m => m != current.Id).ToList();
            return (left, left.Count == 0 ? new Dictionary<string, PrinterInfo>() : await directory.GetAsync(r, left));
        }, ct);
        if (ids.Count == 0) return null;
        return NextReady(ids, current, members, await StatesAsync(ids, ct));
    }

    private static PrinterInfo? NextReady(IEnumerable<string> ids, PrinterInfo current, IReadOnlyDictionary<string, PrinterInfo> members, IReadOnlyDictionary<string, PrinterStatusInfo> states) =>
        ids.Select(m => members.GetValueOrDefault(m)).OfType<PrinterInfo>()
            .FirstOrDefault(m => m is { Enabled: true, Held: false } && m.Language == current.Language && m.Dpi == current.Dpi && states.GetValueOrDefault(m.Id)?.CanReceive != false);

    private async Task<IReadOnlyDictionary<string, PrinterStatusInfo>> StatesAsync(IReadOnlyCollection<string> ids, CancellationToken ct) =>
        status is null ? new Dictionary<string, PrinterStatusInfo>() : await status.GetAsync(ids, ct);

    private async Task<SendStep> RedirectAsync(string id, PrinterInfo printer, string otherId, CancellationToken ct)
    {
        var target = (await db.ReadAsync(r => directory!.GetAsync(r, [otherId]), ct)).GetValueOrDefault(otherId);
        var other = await batcher.WriteAsync(async tx =>
        {
            if (await LockAsync(tx, id) is not { JobState: PrintJobState.Queued or PrintJobState.Waiting } job || job.PrinterId != printer.Id) return null;
            if (target is not { Enabled: true } || target.Connection == PrinterConnection.Group || !DataShape.Of(job).Fits(target))
            {
                await HoldAsync(tx, job, PrintingErrors.RedirectIncompatible.Info(("printer", printer.Name), ("target", target?.Name ?? "")));
                return null;
            }
            job.PlaceOn(target);
            (job.Redirected, job.NextAttemptAt, job.MemberIds, job.TriedIds) = (true, 0, null, null);
            await store.UpdateAsync(tx, job, new JobEvent("redirected") { Details = new Dictionary<string, object?> { ["from"] = printer.Name, ["to"] = target.Name } }, moved: true);
            return target.Id;
        }, ct);
        return new SendStep(true, other);
    }

    private async Task<SendStep> ReleaseAsync(string id, CancellationToken ct)
    {
        await batcher.WriteAsync(async tx =>
        {
            if (await LockAsync(tx, id) is not { JobState: PrintJobState.Held } job || job.HoldUntil is null || job.HoldUntil > clock.UnixMs) return;
            (job.HoldUntil, job.Error, job.NextAttemptAt) = (null, null, 0);
            await store.ChangeAsync(tx, job, PrintJobState.Queued, new JobEvent("due"));
        }, ct);
        return new SendStep(true);
    }

    private async Task<SendStep> WithholdAsync(string id, string printerId, ErrorInfo error, CancellationToken ct)
    {
        await batcher.WriteAsync(async tx =>
        {
            if (await LockAsync(tx, id) is { JobState: PrintJobState.Queued or PrintJobState.Waiting } job && job.PrinterId == printerId) await HoldAsync(tx, job, error);
        }, ct);
        return new SendStep(true);
    }

    private async Task<SendStep> FailAsync(string id, ErrorInfo error, CancellationToken ct)
    {
        await batcher.WriteAsync(async tx =>
        {
            if (await LockAsync(tx, id) is not { JobState: PrintJobState.Queued or PrintJobState.Waiting } job) return;
            job.Error = SetzereiJson.Write(error);
            await store.ChangeAsync(tx, job, PrintJobState.Failed, new JobEvent("failed") { Error = error });
        }, ct);
        return new SendStep(true);
    }

    private Task HoldAsync(DbTx tx, JobRow job, ErrorInfo error)
    {
        job.Error = SetzereiJson.Write(error);
        job.HoldUntil = null;
        return store.ChangeAsync(tx, job, PrintJobState.Held, new JobEvent("withheld") { Error = error });
    }

    private static async Task<JobRow?> LockAsync(DbTx tx, string id)
    {
        await tx.ExecuteAsync("UPDATE print_jobs SET version = version WHERE id = @id", new { id });
        return await PrintJobStore.FindAsync(tx, id);
    }

    private async Task<PrinterStatusInfo?> StatusAsync(string printerId, CancellationToken ct) => status is null ? null : (await status.GetAsync([printerId], ct)).GetValueOrDefault(printerId);

    private async Task ReportAsync(string printerId, PrinterHealth health, string? reason)
    {
        if (status is null) return;
        try
        {
            await status.ReportAsync(printerId, health, reason, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning("Zustand von Drucker {Printer} ließ sich nicht melden: {Message}", printerId, ex.Message);
        }
    }

    /// <summary>Grund für den Zustand des Druckers, wenn keine Verbindung zustande kommt; derselbe, den auch die Abfrage nennt.</summary>
    private static string ReasonOf(ErrorInfo error) =>
        error.Code == PrintingErrors.Refused.Code ? PrinterReasons.Refused
        : error.Code == PrintingErrors.HostNotFound.Code ? PrinterReasons.HostUnknown
        : error.Code == PrintingErrors.ComputerOffline.Code || error.Code == PrintingErrors.ComputerNoAnswer.Code ? PrinterReasons.ComputerOffline
        : error.Code == PrintingErrors.TargetNotAllowed.Code ? PrinterReasons.TargetNotAllowed
        : PrinterReasons.NoAnswer;

    /// <summary>Wann nachgefragt wird, ob alles gedruckt ist; <c>null</c>, wenn der Drucker das nicht beantworten kann.</summary>
    private long? ConfirmTime(PrinterInfo printer, SendingSettings options, PrinterLanguage language) =>
        CanConfirm(printer, options) && language == PrinterLanguage.Zpl ? clock.UnixMs + (long)times.FirstConfirm.TotalMilliseconds : null;

    private bool CanConfirm(PrinterInfo printer, SendingSettings options)
    {
        if (!options.Confirm || Transport(printer) is null || printer.Connection != PrinterConnection.Network || printer.Language != PrinterLanguage.Zpl) return false;
        if (!_silent.TryGetValue(printer.Id, out var since)) return true;
        if (Stopwatch.GetElapsedTime(since) < times.Silence) return false;
        _silent.TryRemove(printer.Id, out _);
        return true;
    }

    private long Backoff(int attempts) =>
        (long)Math.Min(times.MaxRetry.TotalMilliseconds, times.FirstRetry.TotalMilliseconds * Math.Pow(2, Math.Clamp(attempts - 1, 0, 20)));

    private static Dictionary<string, object?> Printer(string name) => new() { ["printer"] = name };
}
