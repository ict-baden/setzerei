// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printing;

/// <summary>Was einen wartenden Auftrag aufhält.</summary>
internal enum WaitReason
{
    /// <summary>Der Drucker ist stillgelegt.</summary>
    Disabled,

    /// <summary>Die Warteschlange ist angehalten.</summary>
    Held,

    /// <summary>Der vorderste Auftrag kommt nicht hinaus und wird wiederholt; so lange wartet alles dahinter.</summary>
    Blocked,

    /// <summary>Andere sind vorher dran.</summary>
    Queue,
}

/// <summary>Warum ein Auftrag wartet, obwohl an ihm selbst nichts fehlt.</summary>
internal sealed record PrintJobWait(WaitReason Reason)
{
    /// <summary>Beim Anhalten angegebener Grund.</summary>
    public string? Comment { get; init; }

    /// <summary>Wer angehalten hat.</summary>
    public PrincipalRef? By { get; init; }
    public DateTimeOffset? At { get; init; }

    /// <summary>Aufträge davor; nur bei einem einzelnen Auftrag.</summary>
    public int Before { get; init; }

    /// <summary>Woran der vorderste Auftrag scheitert.</summary>
    public ErrorInfo? Error { get; init; }
}

/// <summary>Zeile der Auftragsliste.</summary>
internal sealed record PrintJobItem
{
    public required PrintJobInfo Job { get; init; }
    public required int Priority { get; init; }
    public DateTimeOffset? HoldUntil { get; init; }
    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>Was den Auftrag aufhält; Listen nennen nur Eingriffe am Drucker.</summary>
    public PrintJobWait? Wait { get; init; }

    /// <summary>Vom Handelnden selbst gegeben.</summary>
    public required bool Own { get; init; }

    /// <summary>Was der Handelnde jetzt tun kann (<see cref="PrintJobAction"/>, dazu <c>move</c>, <c>order</c>, <c>reprint</c>).</summary>
    public required IReadOnlyList<string> Actions { get; init; }
}

/// <summary>Eintrag im Verlauf eines Auftrags.</summary>
internal sealed record PrintJobEventItem(DateTimeOffset At, string Action, PrintJobState State, PrincipalRef? Actor, ErrorInfo? Error, string? Comment, IReadOnlyDictionary<string, object?>? Details);

/// <summary>Werte eines Auftrags, wie die Oberfläche sie zeigt.</summary>
/// <param name="Values">Eingegebene Werte.</param>
/// <param name="Records">Weitere Datensätze, höchstens die ersten hundert.</param>
/// <param name="RecordCount">Zahl aller Datensätze.</param>
/// <param name="First">Alle Werte des ersten Etiketts, auch berechnete.</param>
internal sealed record PrintJobValues(
    IReadOnlyDictionary<string, string> Values, IReadOnlyList<IReadOnlyDictionary<string, string>> Records, int RecordCount, IReadOnlyDictionary<string, string>? First);

/// <summary>Auftrag mit allen Einzelheiten.</summary>
internal sealed record PrintJobDetail
{
    public required PrintJobItem Item { get; init; }
    public required int Quantity { get; init; }
    public required string Language { get; init; }
    public required int Dpi { get; init; }
    public required long DataSize { get; init; }

    /// <summary>Fertige Druckdaten sind noch da: byteidentischer Nachdruck möglich.</summary>
    public required bool HasData { get; init; }

    /// <summary>Eingaben sind noch da: neu erzeugter Nachdruck möglich.</summary>
    public required bool HasValues { get; init; }

    public required bool Published { get; init; }
    public required NamedRef RequestedPrinter { get; init; }
    public required int Attempts { get; init; }
    public DateTimeOffset? SentAt { get; init; }
    public string? Reason { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary><c>null</c>, wenn der Handelnde Werte fremder Aufträge nicht sehen darf oder sie abgelaufen sind.</summary>
    public PrintJobValues? Values { get; init; }

    /// <summary>Werte sind da, aber für den Handelnden gesperrt.</summary>
    public required bool ValuesHidden { get; init; }

    /// <summary>Eine Datenverbindung hat die Etiketten bestimmt; einzelne lassen sich nicht neu erzeugen.</summary>
    public required bool DrivenByData { get; init; }

    /// <summary>Ein Nachdruck braucht einen Grund.</summary>
    public required bool ReasonRequired { get; init; }

    public required IReadOnlyList<PrintJobInfo> Reprints { get; init; }
    public required IReadOnlyList<PrintJobEventItem> Events { get; init; }
}

/// <summary>Warteschlange eines Druckers in der Übersicht.</summary>
internal sealed record PrintQueueInfo
{
    public required NamedRef Printer { get; init; }
    public string? GroupId { get; init; }

    /// <summary>Der Drucker hängt an einem anderen Computer.</summary>
    public bool ViaComputer { get; init; }

    /// <summary>Dieser Computer und sein Standort, wenn der Handelnde ihn sehen darf.</summary>
    public NamedRef? Computer { get; init; }
    public NamedRef? Site { get; init; }
    public required PrinterConnection Connection { get; init; }
    public required string Language { get; init; }
    public required int Dpi { get; init; }
    public required bool Held { get; init; }

    /// <summary>Warum, von wem und seit wann angehalten oder umgeleitet.</summary>
    public string? ControlReason { get; init; }
    public PrincipalRef? ControlledBy { get; init; }
    public DateTimeOffset? ControlledAt { get; init; }

    public required bool Redirected { get; init; }

    /// <summary>Ziel der Umleitung, wenn der Handelnde es sehen darf.</summary>
    public NamedRef? RedirectTo { get; init; }
    public PrinterStatusInfo? Status { get; init; }

    /// <summary>Aufträge, die auf das Senden warten (eingereiht oder nach einem Fehler).</summary>
    public required int Waiting { get; init; }

    /// <summary>Davon nach einem vergeblichen Versuch.</summary>
    public required int Failing { get; init; }

    public required int HeldJobs { get; init; }
    public required bool Sending { get; init; }
    public required int Unclear { get; init; }

    /// <summary>Wartet seit.</summary>
    public DateTimeOffset? OldestAt { get; init; }

    /// <summary>Der Handelnde darf fremde Aufträge steuern.</summary>
    public required bool CanJobs { get; init; }

    /// <summary>Der Handelnde darf die Warteschlange anhalten.</summary>
    public required bool CanControl { get; init; }
}

/// <summary>Neuer Platz in der Warteschlange.</summary>
internal enum QueueMove
{
    /// <summary>Einen Platz nach vorn.</summary>
    Up,

    /// <summary>Einen Platz nach hinten.</summary>
    Down,

    /// <summary>Als nächster Auftrag.</summary>
    First,

    /// <summary>Als letzter.</summary>
    Last,
}

/// <summary>Listen, Einzelheiten und Ordnung der Warteschlangen.</summary>
internal sealed class PrintQueueService(
    Db db, PrintJobStore store, PrinterChooser printers, ISettings settings, HistoryRules rules, IAuditLog audit, IPrinterDirectory? directory = null, IPrinterStatusSource? status = null, IPrinterControl? control = null)
{
    private static ListDefinition Jobs(JobPersons persons) => new ListDefinition("j.*", "print_jobs j", "j.id")
        .Token("state", "j.state").Flag("open", "j.is_open").Token("printerId", "j.printer_id").Text("printer", "j.printer_name").Token("fileId", "j.file_id")
        .Text("name", "COALESCE(j.name, j.file_name)").Text("template", "j.file_name").Token("source", "j.source").Token("createdById", persons.Column("j.created_by_id")).Token("reprintOf", "j.reprint_of")
        .Time("createdAt", "j.created_at").Time("changedAt", "j.changed_at").Number("labels", "j.labels").Number("priority", "j.priority").Number("order", "j.queue_order")
        .Search("COALESCE(j.name, '')", "COALESCE(j.file_name, '')", "j.printer_name", $"COALESCE({persons.Column("j.created_by")}, '')", $"COALESCE({persons.Column("j.on_behalf_of", onBehalfOf: true)}, '')", "COALESCE(j.computer, '')", "COALESCE(j.origin_name, '')")
        .DefaultSort("-createdAt").CountUpTo(10_000);

    /// <summary>Aufträge, die der Handelnde sehen darf.</summary>
    public async Task<Page<PrintJobItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        var persons = await JobPersons.ForAsync(access, rules, settings, ct);
        var (condition, args) = Visible(access);
        foreach (var (name, value) in persons.Args) args[name] = value;
        var (page, known) = await db.ReadAsync(async r =>
        {
            var rows = await Jobs(persons).PageAsync<JobRow>(r, query, condition, args);
            return (rows, await StoppedAsync(r, rows.Items));
        }, ct);
        return page.Select(j => ItemOf(access, persons, j) with { Wait = WaitOf(access, j, known) });
    }

    /// <summary>Auftrag mit Verlauf, Nachdrucken und, wenn erlaubt, Werten.</summary>
    public async Task<PrintJobDetail> GetAsync(IAccess access, string jobId, CancellationToken ct = default)
    {
        var reasonRequired = (await settings.GetAsync<ReprintSettings>(ct)).ReasonRequired;
        var persons = await JobPersons.ForAsync(access, rules, settings, ct);
        return await db.ReadAsync(r => DetailAsync(r, access, persons, jobId, reasonRequired), ct);
    }

    private async Task<PrintJobDetail> DetailAsync(DbRead r, IAccess access, JobPersons persons, string jobId, bool reasonRequired)
    {
        var job = await PrintJobService.VisibleAsync(r, access, jobId);
        var input = SetzereiJson.Read<PrintInput>(await r.ScalarAsync<string>("SELECT input FROM print_job_inputs WHERE job_id = @jobId", new { jobId }));
        var entries = await r.QueryAsync<EventRow>("SELECT * FROM print_job_events WHERE job_id = @jobId ORDER BY id LIMIT 500", new { jobId });
        var reprints = await r.QueryAsync<JobRow>("SELECT * FROM print_jobs WHERE reprint_of = @jobId ORDER BY id LIMIT 100", new { jobId });
        var mayValues = PrintJobService.CanSeeValues(access, job);
        var info = job.ToInfo();
        return new PrintJobDetail
        {
            Item = ItemOf(access, persons, job) with { Wait = WaitOf(access, job, await StoppedAsync(r, [job])) ?? await WaitInLineAsync(r, job) },
            Quantity = job.Quantity,
            Language = job.Language,
            Dpi = job.Dpi,
            DataSize = job.DataSize,
            HasData = job.DataSha256 is not null,
            HasValues = input is not null,
            Published = job.Published,
            RequestedPrinter = new NamedRef(job.RequestedPrinterId, job.RequestedPrinterName),
            Attempts = job.Attempts,
            SentAt = job.SentAt is { } sent ? DateTimeOffset.FromUnixTimeMilliseconds(sent) : null,
            Reason = job.Reason,
            Warnings = SetzereiJson.ReadList(job.Warnings),
            Values = input is null || !mayValues ? null : new PrintJobValues(input.Values.Concat(input.CounterStarts.Where(c => !input.Values.ContainsKey(c.Key))
                .Select(c => KeyValuePair.Create(c.Key, c.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)))).ToDictionary(), [.. (input.Records ?? []).Take(100)], input.Records?.Count ?? 0, input.First),
            ValuesHidden = input is not null && !mayValues,
            DrivenByData = input?.DrivenByData ?? false,
            ReasonRequired = reasonRequired,
            Reprints = [.. reprints.Where(j => PrintJobService.CanSee(access, j)).Select(j => persons.Show(j.ToInfo()))],
            Events = [.. entries.Select(e => new PrintJobEventItem(e.At, e.Action, EnumText.Parse<PrintJobState>(e.State), persons.Show(PrincipalRef.FromColumn(e.Actor), info), SetzereiJson.Read<ErrorInfo>(e.Error), e.Comment,
                SetzereiJson.Read<Dictionary<string, object?>>(e.Details)))],
        };
    }

    /// <summary>Drucker wartender Aufträge, die gerade nichts senden.</summary>
    private async Task<IReadOnlyDictionary<string, PrinterInfo>> StoppedAsync(DbSession session, IReadOnlyList<JobRow> jobs)
    {
        var ids = jobs.Where(j => j.JobState is PrintJobState.Queued or PrintJobState.Waiting).Select(j => j.PrinterId).Distinct().ToList();
        if (directory is null || ids.Count == 0) return new Dictionary<string, PrinterInfo>();
        return (await directory.GetAsync(session, ids)).Where(p => p.Value.Held || !p.Value.Enabled).ToDictionary();
    }

    private static PrintJobWait? WaitOf(IAccess access, JobRow job, IReadOnlyDictionary<string, PrinterInfo> stopped)
    {
        if (job.JobState is not (PrintJobState.Queued or PrintJobState.Waiting) || !stopped.TryGetValue(job.PrinterId, out var printer)) return null;
        if (!printer.Enabled) return new PrintJobWait(WaitReason.Disabled);
        // Eigene Aufträge können auf einem Drucker liegen, den man sonst nicht sieht: dann nur, dass er steht.
        return !access.HasPrinterGroup(printer.GroupId, PrinterRight.See) ? new PrintJobWait(WaitReason.Held)
            : new PrintJobWait(WaitReason.Held) { Comment = printer.ControlReason, By = printer.ControlledBy, At = printer.ControlledAt };
    }

    /// <summary>Platz in der Warteschlange und woran der vorderste Auftrag hängt.</summary>
    private static async Task<PrintJobWait?> WaitInLineAsync(DbRead r, JobRow job)
    {
        if (job.JobState != PrintJobState.Queued) return null; // nach einem Versuch sagt der eigene Fehler mehr
        const string before = "FROM print_jobs WHERE is_open = 1 AND printer_id = @PrinterId AND (state = 'sending' OR (state IN ('queued', 'waiting') AND (queue_order < @QueueOrder OR (queue_order = @QueueOrder AND id < @Id))))";
        var count = await r.ScalarAsync<int>($"SELECT COUNT(*) {before}", new { job.PrinterId, job.QueueOrder, job.Id });
        if (count == 0) return null;
        var first = await r.FirstAsync<JobRow>($"SELECT * {before} ORDER BY CASE WHEN state = 'sending' THEN 0 ELSE 1 END, queue_order, id LIMIT 1", new { job.PrinterId, job.QueueOrder, job.Id });
        return first is { JobState: PrintJobState.Waiting, Error: { } error } ? new PrintJobWait(WaitReason.Blocked) { Before = count, Error = SetzereiJson.Read<ErrorInfo>(error) } : new PrintJobWait(WaitReason.Queue) { Before = count };
    }

    /// <summary>Vorlage und Werte für ein Vorschaubild; 404, wenn Werte fehlen oder nicht gezeigt werden dürfen.</summary>
    public async Task<(string FileId, string Revision, PrintInput Input, string PrinterId)> PreviewSourceAsync(IAccess access, string jobId, CancellationToken ct = default) => await db.ReadAsync(async r =>
    {
        var job = await PrintJobService.VisibleAsync(r, access, jobId);
        var input = SetzereiJson.Read<PrintInput>(await r.ScalarAsync<string>("SELECT input FROM print_job_inputs WHERE job_id = @jobId", new { jobId }));
        if (job.FileId is null || job.Revision is null || input is null || !PrintJobService.CanSeeValues(access, job)) throw CommonErrors.NotFound.Error();
        return (job.FileId, job.Revision, input, job.PrinterId);
    }, ct);

    /// <summary>Warteschlangen aller sichtbaren Drucker.</summary>
    public async Task<IReadOnlyList<PrintQueueInfo>> QueuesAsync(IAccess access, CancellationToken ct = default)
    {
        if (directory is null) return [];
        var visible = await directory.ListAsync(access, PrinterRight.See, ct);
        var devices = visible.Where(p => p.Connection != PrinterConnection.Group).ToList();
        if (devices.Count == 0) return [];
        var ids = devices.Select(p => p.Id).ToList();
        var states = status is null ? new Dictionary<string, PrinterStatusInfo>() : await status.GetAsync(ids, ct);
        var (counts, targets, computers) = await db.ReadAsync(async r =>
        {
            var rows = await r.QueryAsync<CountRow>(
                "SELECT printer_id, state, COUNT(*) AS jobs, MIN(created_at) AS oldest_at FROM print_jobs WHERE is_open = 1 AND printer_id {IN ids} GROUP BY printer_id, state", new { ids = JsonList.Of(ids) });
            var unclear = await r.QueryAsync<CountRow>("SELECT printer_id, state, COUNT(*) AS jobs, MIN(created_at) AS oldest_at FROM print_jobs WHERE state = 'unclear' AND printer_id {IN ids} GROUP BY printer_id, state",
                new { ids = JsonList.Of(ids) });
            return (rows.Concat(unclear).ToLookup(c => c.PrinterId), await directory.GetAsync(r, [.. devices.Select(d => d.RedirectToId).OfType<string>().Distinct()]),
                await Computers.ComputerService.PlacesAsync(r, access, devices.Select(d => d.ComputerId).OfType<string>()));
        }, ct);
        return
        [
            .. devices.Select(p =>
            {
                var mine = counts[p.Id].ToDictionary(c => EnumText.Parse<PrintJobState>(c.State));
                int Count(PrintJobState state) => mine.TryGetValue(state, out var row) ? row.Jobs : 0;
                return new PrintQueueInfo
                {
                    Printer = new NamedRef(p.Id, p.Name),
                    GroupId = p.GroupId,
                    ViaComputer = p.ComputerId is not null,
                    Computer = p.ComputerId is null ? null : computers.GetValueOrDefault(p.ComputerId).Computer,
                    Site = p.ComputerId is null ? null : computers.GetValueOrDefault(p.ComputerId).Site,
                    Connection = p.Connection,
                    Language = EnumText.Of(p.Language),
                    Dpi = p.Dpi,
                    Held = p.Held,
                    ControlReason = p.ControlReason,
                    ControlledBy = p.ControlledBy,
                    ControlledAt = p.ControlledAt,
                    Redirected = p.RedirectToId is not null,
                    RedirectTo = RedirectOf(access, p, targets),
                    Status = states.GetValueOrDefault(p.Id),
                    Waiting = Count(PrintJobState.Queued) + Count(PrintJobState.Waiting),
                    Failing = Count(PrintJobState.Waiting),
                    HeldJobs = Count(PrintJobState.Held),
                    Sending = Count(PrintJobState.Sending) > 0,
                    Unclear = Count(PrintJobState.Unclear),
                    OldestAt = new[] { PrintJobState.Queued, PrintJobState.Waiting }.Where(mine.ContainsKey).Select(s => (DateTimeOffset?)mine[s].OldestAt).Min(),
                    CanJobs = access.HasPrinterGroup(p.GroupId, PrinterRight.Jobs),
                    CanControl = control is not null && access.HasPrinterGroup(p.GroupId, PrinterRight.Control),
                };
            }),
        ];
    }

    /// <summary>Ziel der Umleitung für die Anzeige; Name und Kennung nur, wenn der Handelnde diesen Drucker sehen darf.</summary>
    internal static NamedRef? RedirectOf(IAccess access, PrinterInfo printer, IReadOnlyDictionary<string, PrinterInfo> known) =>
        printer.RedirectToId is { } other && known.TryGetValue(other, out var target) && access.HasPrinterGroup(target.GroupId, PrinterRight.See) ? new NamedRef(target.Id, target.Name) : null;

    /// <summary>Hält die Warteschlange eines Druckers an oder setzt sie fort.</summary>
    public async Task SetHeldAsync(IAccess access, string printerId, bool held, string? reason = null, CancellationToken ct = default)
    {
        if (control is null) throw PrintingErrors.ControlUnavailable.Error();
        await control.SetHeldAsync(access, printerId, held, reason, ct);
    }

    /// <summary>
    /// Bricht alle Aufträge einer Warteschlange ab, die noch nicht übertragen werden. Nur Aufträge, die es beim Aufruf gab: Was danach
    /// ankommt, bleibt.
    /// </summary>
    public async Task<int> ClearAsync(IAccess access, string printerId, CancellationToken ct = default)
    {
        if (directory is null) throw CommonErrors.NotFound.Error();
        var printer = await directory.FindAsync(access, printerId, PrinterRight.Jobs, ct);
        var ids = await db.ReadAsync(r => r.QueryAsync<string>("SELECT id FROM print_jobs WHERE is_open = 1 AND printer_id = @Id AND state <> 'sending' ORDER BY queue_order", new { printer.Id }), ct);
        var canceled = 0;
        foreach (var part in ids.Chunk(100)) // kurze Transaktionen: Sender und Annahme sollen nicht warten
        {
            canceled += await db.WriteAsync(async tx =>
            {
                var count = 0;
                foreach (var id in part)
                {
                    await tx.ExecuteAsync("UPDATE print_jobs SET version = version WHERE id = @id", new { id });
                    if (await PrintJobStore.FindAsync(tx, id) is not { } job || job.PrinterId != printer.Id || !PrintJobStates.IsMovable(job.JobState)) continue;
                    job.HoldUntil = null;
                    job.Error = null;
                    await store.ChangeAsync(tx, job, PrintJobState.Canceled, new JobEvent("cancel") { Actor = access.Actor.ToRef() });
                    count++;
                }
                return count;
            }, ct);
        }
        await audit.WriteAsync(access.Actor, new AuditEntry("printing", "queue.cleared") { Target = new AuditTarget("printer", printer.Id, printer.Name), Details = new { jobs = canceled } }, ct);
        return canceled;
    }

    /// <summary>Ändert die Reihenfolge. Nur mit <see cref="PrinterRight.Jobs"/>: Vorziehen trifft immer auch andere.</summary>
    public async Task<PrintJobInfo> OrderAsync(IAccess access, string jobId, QueueMove move, CancellationToken ct = default)
    {
        var persons = await JobPersons.ForAsync(access, rules, settings, ct);
        return persons.Show(await db.WriteAsync(tx => OrderAsync(tx, access, jobId, move), ct));
    }

    private async Task<PrintJobInfo> OrderAsync(DbTx tx, IAccess access, string jobId, QueueMove move)
    {
        var job = await PrintJobService.LockAsync(tx, access, jobId);
        access.RequirePrinterGroup(job.PrinterGroupId, PrinterRight.Jobs);
        if (!PrintJobStates.IsMovable(job.JobState)) throw PrintingErrors.WrongState.With(("state", job.State));
        const string others = "SELECT * FROM print_jobs WHERE is_open = 1 AND state <> 'sending' AND printer_id = @PrinterId AND id <> @Id";
        var neighbour = await tx.FirstAsync<JobRow>(move switch
        {
            QueueMove.Up => $"{others} AND queue_order < @QueueOrder ORDER BY queue_order DESC, id DESC LIMIT 1",
            QueueMove.Down => $"{others} AND queue_order > @QueueOrder ORDER BY queue_order, id LIMIT 1",
            QueueMove.First => $"{others} ORDER BY queue_order, id LIMIT 1",
            _ => $"{others} ORDER BY queue_order DESC, id DESC LIMIT 1",
        }, new { job.PrinterId, job.Id, job.QueueOrder });
        if (neighbour is null || (move == QueueMove.First && neighbour.QueueOrder > job.QueueOrder) || (move == QueueMove.Last && neighbour.QueueOrder < job.QueueOrder)) return job.ToInfo(); // schon dort
        if (move is QueueMove.Up or QueueMove.Down)
        {
            (job.QueueOrder, neighbour.QueueOrder) = (neighbour.QueueOrder, job.QueueOrder);
            await store.UpdateAsync(tx, neighbour);
        }
        else
        {
            job.QueueOrder = neighbour.QueueOrder + (move == QueueMove.First ? -1 : 1);
        }
        await store.UpdateAsync(tx, job, new JobEvent("ordered") { Actor = access.Actor.ToRef(), Details = new Dictionary<string, object?> { ["move"] = EnumText.Of(move) } });
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("printing", "job.ordered") { Target = PrintJobService.TargetOf(job), Details = new { printer = job.PrinterName, move = EnumText.Of(move) } });
        return job.ToInfo();
    }

    /// <summary>
    /// Legt einen wartenden Auftrag in die Warteschlange eines anderen Druckers. Die Druckdaten bleiben, deshalb nur bei gleicher Sprache
    /// und Auflösung.
    /// </summary>
    public async Task<PrintJobInfo> MoveAsync(IAccess access, string jobId, string printer, CancellationToken ct = default)
    {
        var job = await db.ReadAsync(r => PrintJobService.VisibleAsync(r, access, jobId), ct);
        if (!PrintJobService.CanControl(access, job)) throw CommonErrors.Forbidden.With(("permission", "printer.jobs"));
        if (!PrintJobStates.IsMovable(job.JobState)) throw PrintingErrors.WrongState.With(("state", job.State));
        var choice = await printers.ChooseAsync(access, printer, EnumText.Parse<PrintSource>(job.Source), DataShape.Of(job), ct);
        var persons = await JobPersons.ForAsync(access, rules, settings, ct);
        return persons.Show(await db.WriteAsync(async tx =>
        {
            var current = await PrintJobService.LockAsync(tx, access, jobId);
            if (!PrintJobStates.IsMovable(current.JobState)) throw PrintingErrors.WrongState.With(("state", current.State));
            if (current.PrinterId == choice.Device.Id && current.RequestedPrinterId == choice.Requested.Id) return current.ToInfo();
            var from = current.PrinterName;
            choice.ApplyTo(current);
            var entry = new JobEvent("moved") { Actor = access.Actor.ToRef(), Details = new Dictionary<string, object?> { ["from"] = from, ["to"] = current.PrinterName } };
            if (current.JobState == PrintJobState.Waiting)
            {
                (current.Error, current.NextAttemptAt, current.Attempts) = (null, 0, 0);
                await store.ChangeAsync(tx, current, PrintJobState.Queued, entry);
            }
            else
            {
                if (current.JobState == PrintJobState.Held) current.Error = null;
                await store.UpdateAsync(tx, current, entry, moved: true);
            }
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("printing", "job.moved")
            {
                Target = PrintJobService.TargetOf(current),
                Changes = new AuditChanges().Add("printer", from, current.PrinterName).Items,
            });
            return current.ToInfo();
        }, ct));
    }

    /// <summary>Bedingung für sichtbare Aufträge, dieselbe Regel wie <see cref="PrintJobService.CanSee"/>.</summary>
    internal static (string Condition, Dictionary<string, object?> Args) Visible(IAccess access)
    {
        if (access.IsAdministrator) return ("1 = 1", []);
        var (jobs, jobGroups) = access.PrinterGroups(PrinterRight.Jobs).Sql("j.printer_group_id", "jobGroups");
        var (see, seeGroups) = access.PrinterGroups(PrinterRight.See).Sql("j.printer_group_id", "seeGroups");
        var all = access.Has(Permissions.HistoryViewAll) ? $" OR {see}" : "";
        return ($"j.created_by_id = @me OR {jobs}{all}", new Dictionary<string, object?> { ["me"] = access.Actor.Id ?? "", ["jobGroups"] = jobGroups, ["seeGroups"] = seeGroups });
    }

    private static PrintJobItem ItemOf(IAccess access, JobPersons persons, JobRow job)
    {
        var actions = new List<string>();
        var state = job.JobState;
        if (PrintJobService.CanControl(access, job))
        {
            actions.AddRange(Enum.GetValues<PrintJobAction>().Where(a => PrintJobService.Target(state, a) is not null).Select(EnumText.Of));
            if (PrintJobStates.IsMovable(state))
            {
                actions.Add("move");
                if (access.HasPrinterGroup(job.PrinterGroupId, PrinterRight.Jobs)) actions.Add("order");
            }
        }
        if (PrintJobStates.IsSettled(state) && access.Has(Permissions.HistoryReprint) && (job.FileId is not null || access.Has(Permissions.PrintRaw))) actions.Add("reprint");
        return new PrintJobItem
        {
            Job = persons.Show(job.ToInfo()),
            Priority = job.Priority,
            HoldUntil = job.HoldUntil is { } until ? DateTimeOffset.FromUnixTimeMilliseconds(until) : null,
            NextAttemptAt = state == PrintJobState.Waiting && job.NextAttemptAt > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(job.NextAttemptAt) : null,
            Own = PrintJobService.IsOwn(access, job),
            Actions = actions,
        };
    }

    private sealed class EventRow
    {
        public DateTimeOffset At { get; set; }
        public string Action { get; set; } = "";
        public string State { get; set; } = "";
        public string? Actor { get; set; }
        public string? Error { get; set; }
        public string? Comment { get; set; }
        public string? Details { get; set; }
    }

    private sealed class CountRow
    {
        public string PrinterId { get; set; } = "";
        public string State { get; set; } = "";
        public int Jobs { get; set; }
        public DateTimeOffset OldestAt { get; set; }
    }
}
