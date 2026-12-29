// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Model;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printing;

/// <summary>Zeile von <c>print_jobs</c>.</summary>
internal sealed class JobRow
{
    public string Id { get; set; } = "";
    public string State { get; set; } = "";
    public string? Name { get; set; }
    public string PrinterId { get; set; } = "";
    public string PrinterName { get; set; } = "";
    public string? PrinterGroupId { get; set; }
    public string RequestedPrinterId { get; set; } = "";
    public string RequestedPrinterName { get; set; } = "";
    public string? MemberIds { get; set; }
    public string? TriedIds { get; set; }
    public bool Redirected { get; set; }
    public string? FileId { get; set; }
    public string? FileName { get; set; }
    public string? RevisionId { get; set; }
    public string? Revision { get; set; }
    public bool Published { get; set; }
    public string? TemplateHash { get; set; }
    public string Language { get; set; } = "";
    public string? LabelLanguage { get; set; }
    public int Dpi { get; set; }
    public int Quantity { get; set; }
    public int Copies { get; set; }
    public int Labels { get; set; }
    public string? DataSha256 { get; set; }
    public long DataSize { get; set; }
    public string? Warnings { get; set; }
    public string Source { get; set; } = "";
    public string? OriginKind { get; set; }
    public string? OriginId { get; set; }
    public string? OriginName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public string? CreatedById { get; set; }
    public string? OnBehalfOf { get; set; }
    public string? Computer { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
    public int Priority { get; set; }
    public long QueueOrder { get; set; }
    public long? HoldUntil { get; set; }
    public long NextAttemptAt { get; set; }
    public int Attempts { get; set; }
    public string? Error { get; set; }
    public string? ConfirmedBy { get; set; }
    public long? ConfirmAt { get; set; }
    public long? Fence { get; set; }
    public string? Node { get; set; }
    public long? SentAt { get; set; }

    /// <summary>Weg und Adresse des letzten Versuchs, siehe <see cref="PrintSender.TargetOf"/>.</summary>
    public string? SentTo { get; set; }
    public string? ReprintOf { get; set; }
    public string? Reason { get; set; }
    public int Version { get; set; }

    public PrintJobState JobState => EnumText.Parse<PrintJobState>(State);
    public PrinterLanguage DataLanguage => EnumText.Parse<PrinterLanguage>(Language);
    public PrinterLanguage? BoundLanguage => LabelLanguage is null ? null : EnumText.Parse<PrinterLanguage>(LabelLanguage);
    public ErrorInfo? ErrorInfo => SetzereiJson.Read<ErrorInfo>(Error);
    public IReadOnlyList<string> Members => SetzereiJson.ReadList(MemberIds);
    public IReadOnlyList<string> Tried => SetzereiJson.ReadList(TriedIds);

    /// <summary>Dieselbe Zeile zum Verändern, ohne die gelesene anzufassen.</summary>
    public JobRow Copy() => (JobRow)MemberwiseClone();

    public PrintJobInfo ToInfo(bool repeated = false) => new()
    {
        Id = Id,
        State = JobState,
        Name = Name,
        Printer = new NamedRef(PrinterId, PrinterName),
        PrinterGroupId = PrinterGroupId,
        Template = FileId is null ? null : new NamedRef(FileId, FileName ?? ""),
        Revision = Revision,
        Labels = Labels,
        Copies = Copies,
        CreatedBy = PrincipalRef.FromColumn(CreatedBy) ?? new PrincipalRef(null, "", ActorKind.System),
        OnBehalfOf = OnBehalfOf,
        Computer = Computer,
        CreatedAt = CreatedAt,
        ChangedAt = ChangedAt,
        Error = ErrorInfo,
        ConfirmedBy = PrincipalRef.FromColumn(ConfirmedBy),
        Source = EnumText.Parse<PrintSource>(Source),
        Origin = OriginKind is null ? null : new PrintOriginRef(OriginKind, OriginId ?? "", OriginName ?? ""),
        ReprintOf = ReprintOf,
        Repeated = repeated,
    };
}

/// <summary>Zustandsautomat der Aufträge: welche Wechsel es gibt und in welchen Gruppen Zustände zusammengehören.</summary>
internal static class PrintJobStates
{
    private static readonly Dictionary<PrintJobState, PrintJobState[]> Next = new()
    {
        [PrintJobState.Queued] = [PrintJobState.Held, PrintJobState.Waiting, PrintJobState.Sending, PrintJobState.Failed, PrintJobState.Canceled],
        [PrintJobState.Held] = [PrintJobState.Queued, PrintJobState.Canceled],
        [PrintJobState.Waiting] = [PrintJobState.Queued, PrintJobState.Held, PrintJobState.Sending, PrintJobState.Failed, PrintJobState.Canceled],
        [PrintJobState.Sending] = [PrintJobState.Waiting, PrintJobState.Sent, PrintJobState.Unclear, PrintJobState.Failed],
        [PrintJobState.Sent] = [PrintJobState.Printed, PrintJobState.Unclear],
        [PrintJobState.Printed] = [],
        [PrintJobState.Unclear] = [PrintJobState.Printed, PrintJobState.Failed],
        [PrintJobState.Failed] = [],
        [PrintJobState.Canceled] = [],
    };

    /// <summary>Der Wechsel ist erlaubt.</summary>
    public static bool Allows(PrintJobState from, PrintJobState to) => Next[from].Contains(to);

    /// <summary>Liegt noch in der Warteschlange.</summary>
    public static bool IsOpen(PrintJobState state) => state is PrintJobState.Queued or PrintJobState.Held or PrintJobState.Waiting or PrintJobState.Sending;

    /// <summary>Liegt in der Warteschlange, und es ist noch nichts übertragen: Anhalten, Abbrechen, Verschieben gehen noch.</summary>
    public static bool IsMovable(PrintJobState state) => state is PrintJobState.Queued or PrintJobState.Held or PrintJobState.Waiting;

    /// <summary>Endgültig oder nur noch von einem Menschen zu ändern; darauf wartet <see cref="IPrintService.WaitAsync"/>.</summary>
    public static bool IsSettled(PrintJobState state) => !IsOpen(state);
}

/// <summary>Eintrag im Verlauf eines Auftrags.</summary>
/// <param name="Action">Vorgang; Text <c>printing.event.&lt;Vorgang&gt;</c>.</param>
internal sealed record JobEvent(string Action)
{
    public PrincipalRef? Actor { get; init; }
    public ErrorInfo? Error { get; init; }
    public string? Comment { get; init; }

    /// <summary>Werte für den Text, z. B. der andere Drucker.</summary>
    public IReadOnlyDictionary<string, object?>? Details { get; init; }
}

/// <summary>
/// Schreibt Aufträge und ihre Zustandswechsel. Jeder Wechsel läuft hier durch: Er prüft Automat und Fassung, schreibt den Verlauf, ruft die
/// Beobachter in derselben Transaktion und meldet nach dem Commit das Thema <c>jobs</c>.
/// </summary>
internal sealed class PrintJobStore(Clock clock, IEventHub events, IServiceProvider services, IEventLog? log = null)
{
    /// <summary>Abstand zweier Vorrangstufen in <c>queue_order</c>; größer als jede Zeit in Millisekunden × 1024 bis zum Jahr 5000.</summary>
    private const long PriorityStep = 100_000_000_000_000_000;

    private readonly Lazy<IPrintJobObserver[]> _observers = new(() => [.. services.GetServices<IPrintJobObserver>()]);
    private int _sequence;

    /// <summary>
    /// Platz in der Warteschlange: höherer Vorrang zuerst, dann Reihenfolge der Annahme. Die untersten Stellen zählen durch, damit Aufträge
    /// derselben Millisekunde in ihrer Reihenfolge bleiben.
    /// </summary>
    public long NewOrder(int priority) => (9 - priority) * PriorityStep + clock.UnixMs * 1024 + (Interlocked.Increment(ref _sequence) & 1023);

    /// <summary>Auftrag oder <c>null</c>.</summary>
    public static Task<JobRow?> FindAsync(DbSession session, string id) => session.FirstAsync<JobRow>("SELECT * FROM print_jobs WHERE id = @id", new { id });

    /// <summary>Ein Computer ist wieder verbunden: Wartende Aufträge seiner Drucker sofort versuchen, statt den nächsten Versuch abzuwarten.</summary>
    public static Task HurryAsync(DbTx tx, string computerId) => tx.ExecuteAsync(
        "UPDATE print_jobs SET next_attempt_at = 0 WHERE is_open = 1 AND state = 'waiting' AND printer_id IN (SELECT id FROM printers WHERE computer_id = @computerId)", new { computerId });

    /// <summary>Legt einen Auftrag mit Eingaben und Wiederholschlüssel an.</summary>
    public async Task InsertAsync(DbTx tx, JobRow row, PrintInput? input, JobKey? key, JobEvent entry)
    {
        await tx.ExecuteAsync(
            """
            INSERT INTO print_jobs (id, state, is_open, name, printer_id, printer_name, printer_group_id, requested_printer_id, requested_printer_name, member_ids, tried_ids,
                redirected, file_id, file_name, revision_id, revision, published, template_hash, language, label_language, dpi, quantity, copies, labels, data_sha256, data_size,
                warnings, source, origin_kind, origin_id, origin_name, created_at, created_by, created_by_id, on_behalf_of, computer, changed_at, priority, queue_order, hold_until,
                next_attempt_at, attempts, reprint_of, reason, version)
            VALUES (@Id, @State, 1, @Name, @PrinterId, @PrinterName, @PrinterGroupId, @RequestedPrinterId, @RequestedPrinterName, @MemberIds, NULL,
                @Redirected, @FileId, @FileName, @RevisionId, @Revision, @Published, @TemplateHash, @Language, @LabelLanguage, @Dpi, @Quantity, @Copies, @Labels, @DataSha256, @DataSize,
                @Warnings, @Source, @OriginKind, @OriginId, @OriginName, @CreatedAt, @CreatedBy, @CreatedById, @OnBehalfOf, @Computer, @ChangedAt, @Priority, @QueueOrder, @HoldUntil,
                0, 0, @ReprintOf, @Reason, 1)
            """, row);
        if (input is not null)
        {
            await tx.ExecuteAsync("INSERT INTO print_job_inputs (job_id, input, created_at) VALUES (@Id, @input, @CreatedAt)", new { row.Id, input = SetzereiJson.Write(input), row.CreatedAt });
        }
        if (key is not null)
        {
            // Abgelaufene Schlüssel darf man wieder benutzen, auch wenn die Aufräumaufgabe noch nicht da war.
            await tx.ExecuteOneAsync(
                """
                INSERT INTO print_job_keys (actor_key, idem_key, job_id, request_hash, created_at) VALUES (@Actor, @Key, @Id, @Hash, @CreatedAt)
                ON CONFLICT (actor_key, idem_key) DO UPDATE SET job_id = excluded.job_id, request_hash = excluded.request_hash, created_at = excluded.created_at
                WHERE print_job_keys.created_at < @expired
                """,
                new { key.Actor, key.Key, row.Id, key.Hash, row.CreatedAt, expired = clock.UnixMs - (long)PrintingCleanupTask.KeyAge.TotalMilliseconds });
        }
        row.Version = 1;
        await RecordAsync(tx, row, entry);
        await NotifyAsync(tx, row, null, entry.Actor);
    }

    /// <summary>
    /// Wechselt den Zustand und schreibt alle veränderlichen Felder von <paramref name="row"/>. 409, wenn die Zeile inzwischen geändert wurde
    /// oder der Automat den Wechsel nicht kennt.
    /// </summary>
    public async Task ChangeAsync(DbTx tx, JobRow row, PrintJobState to, JobEvent entry)
    {
        var from = row.JobState;
        if (!PrintJobStates.Allows(from, to)) throw PrintingErrors.WrongState.With(("state", EnumText.Of(from)));
        row.State = EnumText.Of(to);
        row.ChangedAt = clock.Now;
        await SaveAsync(tx, row);
        await RecordAsync(tx, row, entry);
        await NotifyAsync(tx, row, from, entry.Actor);
        if (log is not null && Operational(row, to, entry) is { } operational) await log.AppendAsync(tx, operational);
    }

    /// <summary>
    /// Schreibt Änderungen ohne Wechsel des Zustands (Reihenfolge, nächster Versuch), auf Wunsch mit Verlaufseintrag. Hat der Auftrag dabei den
    /// Drucker gewechselt, <paramref name="moved"/> setzen: Dann erfahren es auch die Beobachter.
    /// </summary>
    public async Task UpdateAsync(DbTx tx, JobRow row, JobEvent? entry = null, bool moved = false)
    {
        await SaveAsync(tx, row);
        if (entry is not null) await RecordAsync(tx, row, entry);
        if (moved) await NotifyAsync(tx, row, row.JobState, entry?.Actor);
        else Publish(tx, row, null);
    }

    /// <summary>Hängt einen Eintrag an den Verlauf eines Auftrags.</summary>
    public Task RecordAsync(DbTx tx, JobRow row, JobEvent entry) => tx.ExecuteAsync(
        "INSERT INTO print_job_events (id, job_id, at, action, state, actor, error, comment, details) VALUES (@id, @jobId, @at, @Action, @State, @actor, @error, @Comment, @details)",
        new
        {
            id = Ids.New(),
            jobId = row.Id,
            at = clock.UnixMs,
            entry.Action,
            row.State,
            actor = entry.Actor?.ToColumn(),
            error = entry.Error is null ? null : SetzereiJson.Write(entry.Error),
            entry.Comment,
            details = entry.Details is null ? null : SetzereiJson.Write(entry.Details),
        });

    private static async Task SaveAsync(DbTx tx, JobRow row)
    {
        var open = PrintJobStates.IsOpen(row.JobState);
        await tx.ExecuteOneAsync(
            """
            UPDATE print_jobs SET state = @State, is_open = @open, printer_id = @PrinterId, printer_name = @PrinterName, printer_group_id = @PrinterGroupId,
                requested_printer_id = @RequestedPrinterId, requested_printer_name = @RequestedPrinterName, member_ids = @MemberIds, tried_ids = @TriedIds, redirected = @Redirected,
                changed_at = @ChangedAt, priority = @Priority, queue_order = @QueueOrder, hold_until = @HoldUntil, next_attempt_at = @NextAttemptAt, attempts = @Attempts,
                error = @Error, confirmed_by = @ConfirmedBy, confirm_at = @ConfirmAt, fence = @Fence, node = @Node, sent_at = @SentAt, sent_to = @SentTo, version = version + 1
            WHERE id = @Id AND version = @Version
            """,
            new
            {
                row.State, open, row.PrinterId, row.PrinterName, row.PrinterGroupId, row.RequestedPrinterId, row.RequestedPrinterName, row.MemberIds, row.TriedIds, row.Redirected,
                row.ChangedAt, row.Priority, row.QueueOrder, row.HoldUntil, row.NextAttemptAt, row.Attempts, row.Error, row.ConfirmedBy, row.ConfirmAt, row.Fence, row.Node, row.SentAt, row.SentTo,
                row.Id, row.Version,
            });
        row.Version++;
    }

    private async Task NotifyAsync(DbTx tx, JobRow row, PrintJobState? from, PrincipalRef? actor)
    {
        Publish(tx, row, from);
        if (_observers.Value.Length == 0) return;
        var change = new PrintJobChange(row.ToInfo(), from, actor);
        foreach (var observer in _observers.Value) await observer.ChangedAsync(tx, change);
    }

    private void Publish(DbTx tx, JobRow row, PrintJobState? from) =>
        events.PublishAfter(tx, "jobs", new { id = row.Id, state = row.State, from = from is null ? null : EnumText.Of(from.Value), printerId = row.PrinterId },
            new EventScope { PrinterGroupId = row.PrinterGroupId ?? "" });

    private static OperationalEvent? Operational(JobRow row, PrintJobState to, JobEvent entry)
    {
        var (type, severity) = to switch
        {
            PrintJobState.Unclear => ("job.unclear", EventSeverity.Error),
            PrintJobState.Failed when entry.Actor is null => ("job.failed", EventSeverity.Error),
            PrintJobState.Held when entry.Actor is null && entry.Error is not null => ("job.held", EventSeverity.Warning),
            _ => (null, EventSeverity.Info),
        };
        // Die Meldung gehört zu dem Bereich, der gedruckt hat: Dort sucht man sie, und Alarmregeln wählen danach aus.
        var source = row.OriginKind switch { "webapp" => "webapps", "trigger" => "automation", _ => "printing" };
        return type is null ? null : new OperationalEvent(source, type, severity)
        {
            Error = entry.Error,
            Args = new Dictionary<string, object?> { ["job"] = row.Name ?? row.FileName ?? row.Id, ["printer"] = row.PrinterName },
            Actor = PrincipalRef.FromColumn(row.CreatedBy),
            Printer = new NamedRef(row.PrinterId, row.PrinterName),
            PrinterGroupId = row.PrinterGroupId,
            File = row.FileId is null ? null : new NamedRef(row.FileId, row.FileName ?? ""),
            JobId = row.Id,
            Origin = row.OriginId is null ? null : new NamedRef(row.OriginId, row.OriginName ?? ""),
            Computer = row.Computer,
        };
    }
}

/// <summary>Wiederholschlüssel eines Handelnden mit der Prüfsumme der Anfrage.</summary>
internal sealed record JobKey(string Actor, string Key, string Hash);

/// <summary>Setzt den Drucker eines Auftrags.</summary>
internal static class JobRowPrinter
{
    /// <summary>Legt den Auftrag in die Warteschlange von <paramref name="printer"/>.</summary>
    public static void PlaceOn(this JobRow row, PrinterInfo printer)
    {
        row.PrinterId = printer.Id;
        row.PrinterName = printer.Name;
        row.PrinterGroupId = printer.GroupId;
    }
}
