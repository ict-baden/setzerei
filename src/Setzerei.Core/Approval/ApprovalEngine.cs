// SPDX-License-Identifier: MIT
using System.Globalization;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Approval;

/// <summary>Was im Verlauf einer Fassung geschehen ist.</summary>
public enum ApprovalEventKind
{
    /// <summary>Neue Fassung im Anfangsschritt.</summary>
    Started,

    /// <summary>In einen anderen Schritt gewechselt.</summary>
    Changed,

    /// <summary>Wechsel für später vorgemerkt.</summary>
    Scheduled,

    /// <summary>Vorgemerkter Wechsel entfällt.</summary>
    ScheduleCanceled,

    /// <summary>War schon freigegeben, als der Ablauf für den Ordner eingeführt wurde, und gilt weiter.</summary>
    Adopted,

    /// <summary>Beginnt von vorn, weil jetzt ein anderer Ablauf gilt.</summary>
    Restarted,

    /// <summary>Der Ablauf endet, weil für den Ordner keiner mehr gilt.</summary>
    Ended,

    /// <summary>Von einer neueren Fassung abgelöst.</summary>
    Superseded,

    /// <summary>Der Ablauf wurde umgebaut; die Fassung steht jetzt in einem anderen Schritt.</summary>
    Moved,
}

/// <summary>Elektronische Unterschrift unter einen Wechsel.</summary>
public sealed record ApprovalSignature
{
    /// <summary>Wer unterschrieben hat.</summary>
    public required PrincipalRef By { get; init; }

    /// <summary>Wann.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Wie sich die Person dabei ausgewiesen hat: <c>password</c> oder <c>provider</c>.</summary>
    public required string Method { get; init; }

    /// <summary>Bedeutung; <c>null</c> steht für den Satz der Setzerei.</summary>
    public string? Meaning { get; init; }

    /// <summary>Prüfsumme des Inhalts, für den sie gilt.</summary>
    public required string ContentSha256 { get; init; }
}

/// <summary>Zeile aus <c>approval_states</c>.</summary>
internal class StateRow
{
    public string RevisionId { get; set; } = "";
    public string FileId { get; set; } = "";
    public string WorkflowId { get; set; } = "";
    public string StepId { get; set; } = "";
    public string? AuthorId { get; set; }
    public DateTimeOffset Since { get; set; }
    public string ChangedBy { get; set; } = "";
    public string? ChangedById { get; set; }
    public string? Comment { get; set; }

    /// <summary>Wann festgehalten wurde, welche Bilder und Daten zur Freigabe gehören.</summary>
    public DateTimeOffset? FilesAt { get; set; }
}

/// <summary>Zeile aus <c>approval_schedules</c>.</summary>
internal sealed class ScheduleRow
{
    public string Id { get; set; } = "";
    public string FileId { get; set; } = "";
    public string RevisionId { get; set; } = "";
    public string TransitionId { get; set; } = "";
    public DateTimeOffset DueAt { get; set; }
    public string? Comment { get; set; }
    public string? Signature { get; set; }
    public string? Recipients { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

/// <summary>Angaben zu einem Wechsel.</summary>
internal sealed record MoveDetails
{
    public string? Comment { get; init; }
    public ApprovalSignature? Signature { get; init; }

    /// <summary>Wer ihn vorgemerkt hat, wenn der Server ihn ausführt.</summary>
    public string? PlannedBy { get; init; }

    public DateTimeOffset? DueAt { get; init; }

    /// <summary>Der Server konnte ihn erst deutlich nach der Zeit ausführen.</summary>
    public bool Late { get; init; }

    /// <summary>Textschlüssel des Grundes, aus dem etwas Vorgemerktes entfiel, ohne dass es jemand gestrichen hat.</summary>
    public string? Reason { get; init; }
}

/// <summary>
/// Setzt Stände, veröffentlicht und zieht zurück – immer in der Transaktion des Aufrufers, der die Zeile der Datei gesperrt hat. Rechte
/// prüft der Aufrufer.
/// </summary>
internal sealed class ApprovalEngine(IRevisionPublishing publishing, IAccessFactory accounts, IAuditLog audit, IEventHub events, Clock clock)
{
    public const string Topic = "approval";

    public static Task<StateRow?> StateAsync(DbSession session, string revisionId) => session.FirstAsync<StateRow>("SELECT * FROM approval_states WHERE revision_id = @revisionId", new { revisionId });

    public static async Task<RevisionRow> RevisionAsync(DbSession session, string revisionId) =>
        await session.FirstAsync<RevisionRow>("SELECT * FROM library_revisions WHERE id = @revisionId", new { revisionId }) ?? throw LibraryErrors.RevisionNotFound.Error();

    /// <summary>Beginnt den Ablauf für eine Fassung.</summary>
    public async Task<ApprovalState> StartAsync(DbTx tx, Actor actor, FileRow file, RevisionRow revision, Workflow workflow, ApprovalEventKind kind)
    {
        await EnterAsync(tx, actor, revision, workflow, workflow.Initial);
        await RecordAsync(tx, actor, revision, kind, workflow, null, workflow.Initial);
        Announce(tx, actor, file);
        return new ApprovalState(workflow.Id, workflow.Initial.Id, workflow.Initial.Name, workflow.Initial.Status, clock.Now) { StepNameKey = workflow.Initial.NameKey };
    }

    /// <summary>Übernimmt eine schon freigegebene Fassung als freigegeben.</summary>
    public async Task AdoptAsync(DbTx tx, Actor actor, FileRow file, RevisionRow revision, Workflow workflow)
    {
        await EnterAsync(tx, actor, revision, workflow, workflow.Released);
        await RecordAsync(tx, actor, revision, ApprovalEventKind.Adopted, workflow, null, workflow.Released);
        Announce(tx, actor, file);
    }

    /// <summary>Beendet den Ablauf einer Fassung, ohne an ihrer Veröffentlichung etwas zu ändern.</summary>
    public async Task EndAsync(DbTx tx, Actor actor, WorkflowPlan plan, FileRow file, StateRow state, ApprovalEventKind kind)
    {
        var workflow = plan.Find(state.WorkflowId);
        await tx.ExecuteAsync("DELETE FROM approval_states WHERE revision_id = @RevisionId", new { state.RevisionId });
        await RecordAsync(tx, actor, await RevisionAsync(tx, state.RevisionId), kind, workflow, workflow?.Step(state.StepId), null);
        Announce(tx, actor, file);
    }

    /// <summary>Wechselt den Schritt mit allem, was dazugehört.</summary>
    public async Task MoveAsync(DbTx tx, Actor actor, WorkflowPlan plan, FileRow file, StateRow state, WorkflowTransition transition, MoveDetails details)
    {
        var workflow = plan.Find(state.WorkflowId)!;
        var (from, to) = (workflow.Step(transition.From)!, workflow.Step(transition.To)!);
        var (was, becomes) = (from.Status == ApprovalStatus.Published, to.Status == ApprovalStatus.Published);
        var by = PrincipalRef.FromColumn(details.PlannedBy) ?? actor.ToRef();
        if (was && !becomes) await publishing.WithdrawAsync(tx, actor, state.RevisionId);
        else if (becomes && !was) await publishing.PublishAsync(tx, actor, state.RevisionId);
        var revision = await RevisionAsync(tx, state.RevisionId); // nach dem Veröffentlichen mit neuer Nummer
        await tx.ExecuteOneAsync("UPDATE approval_states SET step_id = @step, since = @now, changed_by = @by, changed_by_id = @byId, comment = @Comment WHERE revision_id = @RevisionId",
            new { state.RevisionId, step = to.Id, now = clock.UnixMs, by = by.ToColumn(), byId = by.Id, details.Comment });
        if (to.Initial) await ResetParticipantsAsync(tx, revision);
        else await AddParticipantAsync(tx, revision.Id, by);
        await RecordAsync(tx, actor, revision, ApprovalEventKind.Changed, workflow, from, to, transition, details);
        await PruneSchedulesAsync(tx, actor, workflow, revision, to.Id);
        if (becomes)
        {
            foreach (var other in await tx.QueryAsync<StateRow>("SELECT * FROM approval_states WHERE file_id = @FileId AND revision_id <> @RevisionId", new { state.FileId, state.RevisionId }))
            {
                await EndAsync(tx, actor, plan, file, other, ApprovalEventKind.Superseded);
            }
        }
        // Eine zurückgezogene Fassung, an deren Nachfolger schon gearbeitet wird, hat ausgedient.
        else if (was && state.RevisionId != file.LatestId) await tx.ExecuteAsync("DELETE FROM approval_states WHERE revision_id = @RevisionId", new { state.RevisionId });
        await tx.ExecuteOneAsync("UPDATE library_files SET version = version + 1 WHERE id = @Id", new { file.Id });
        await audit.AppendAsync(tx, actor, new AuditEntry("approval", "approval.stepChanged")
        {
            Target = new AuditTarget("file", file.Id, file.Name),
            Details = new
            {
                revision = revision.Number, workflow = ApprovalGate.NameText(workflow.Name, workflow.NameKey), previousStep = ApprovalGate.StepText(from), step = ApprovalGate.StepText(to), comment = details.Comment, plannedBy = PrincipalRef.FromColumn(details.PlannedBy)?.Name, dueAt = details.DueAt,
                late = details.Late ? true : (bool?)null, signature = AuditOf(details.Signature),
            },
        });
        Announce(tx, actor, file);
    }

    /// <summary>Merkt Wechsel vor; was für diese Fassung bisher vorgemerkt war, entfällt.</summary>
    public async Task ScheduleAsync(DbTx tx, Actor actor, Workflow workflow, FileRow file, RevisionRow revision, IReadOnlyList<PlannedMove> moves)
    {
        await CancelAsync(tx, actor, workflow, revision, await SchedulesAsync(tx, revision.Id));
        foreach (var move in moves)
        {
            await tx.ExecuteAsync("INSERT INTO approval_schedules (id, file_id, revision_id, transition_id, due_at, comment, signature, recipients, created_at, created_by) VALUES (@id, @FileId, @revisionId, @transition, @due, @Comment, @signature, @recipients, @now, @by)",
                new { id = Ids.New(), revision.FileId, revisionId = revision.Id, transition = move.Transition.Id, due = move.DueAt, move.Comment, signature = SignatureText(move.Signature), recipients = move.Recipients is null ? null : SetzereiJson.Write(move.Recipients), now = clock.UnixMs, by = actor.ToRef().ToColumn() });
            var (from, to) = (workflow.Step(move.Transition.From)!, workflow.Step(move.Transition.To)!);
            await RecordAsync(tx, actor, revision, ApprovalEventKind.Scheduled, workflow, from, to, move.Transition, new MoveDetails { Comment = move.Comment, Signature = move.Signature, DueAt = move.DueAt });
            await audit.AppendAsync(tx, actor, new AuditEntry("approval", "approval.scheduled")
            {
                Target = new AuditTarget("file", file.Id, file.Name),
                Details = new { revision = revision.Number, workflow = ApprovalGate.NameText(workflow.Name, workflow.NameKey), previousStep = ApprovalGate.StepText(from), step = ApprovalGate.StepText(to), dueAt = move.DueAt, comment = move.Comment, signature = AuditOf(move.Signature) },
            });
        }
        Announce(tx, actor, file);
    }

    public static Task<IReadOnlyList<ScheduleRow>> SchedulesAsync(DbSession session, string revisionId) =>
        session.QueryAsync<ScheduleRow>("SELECT * FROM approval_schedules WHERE revision_id = @revisionId ORDER BY due_at, id", new { revisionId });

    /// <summary>Streicht vorgemerkte Wechsel und schreibt es in den Verlauf der Fassung.</summary>
    public async Task CancelAsync(DbTx tx, Actor actor, Workflow? workflow, RevisionRow revision, IReadOnlyList<ScheduleRow> rows, string? reason = null)
    {
        foreach (var row in rows)
        {
            await tx.ExecuteAsync("DELETE FROM approval_schedules WHERE id = @Id", new { row.Id });
            var transition = workflow?.Transitions.FirstOrDefault(t => t.Id == row.TransitionId);
            await RecordAsync(tx, actor, revision, ApprovalEventKind.ScheduleCanceled, workflow, transition is null ? null : workflow!.Step(transition.From), transition is null ? null : workflow!.Step(transition.To), transition, new MoveDetails { DueAt = row.DueAt, PlannedBy = row.CreatedBy, Reason = reason });
        }
    }

    /// <summary>
    /// Prüft, was für eine Fassung vorgemerkt ist, gegen Ablauf, Rechte und Unterschriften, wie sie jetzt gelten, und streicht, was so niemand
    /// mehr vormerken könnte: nach einem Umbau des Ablaufs und noch einmal unmittelbar vor der Ausführung. Liefert, was entfallen ist.
    /// </summary>
    public async Task<IReadOnlyList<CanceledPlan>> ReviewSchedulesAsync(DbTx tx, Actor actor, Workflow workflow, FileRow file, StateRow state, RevisionRow revision)
    {
        var rows = await SchedulesAsync(tx, revision.Id);
        if (rows.Count == 0) return [];
        var canceled = new List<CanceledPlan>();
        var people = (await ParticipantsAsync(tx, revision.Id)).ToList();
        var assumed = state;
        foreach (var row in rows)
        {
            var transition = workflow.Transitions.FirstOrDefault(t => t.Id == row.TransitionId);
            var reason = transition is not { Timed: true } || transition.From != assumed.StepId
                ? canceled.Count > 0 ? ScheduleRules.Before : ScheduleRules.Way
                : await ScheduleRules.ReasonAsync(accounts, tx, workflow, transition, file.FolderId, assumed, people, row);
            var planner = PrincipalRef.FromColumn(row.CreatedBy);
            if (reason is null)
            {
                if (planner?.Id is { } id && !workflow.Step(transition!.To)!.Initial) people.Add(new NamedRef(id, planner.Name));
                assumed = new StateRow { RevisionId = state.RevisionId, FileId = state.FileId, StepId = transition!.To, WorkflowId = state.WorkflowId, AuthorId = state.AuthorId, ChangedById = planner?.Id };
                continue;
            }
            await CancelAsync(tx, actor, workflow, revision, [row], reason);
            await audit.AppendAsync(tx, actor, new AuditEntry("approval", "approval.scheduleCanceled")
            {
                Target = new AuditTarget("file", file.Id, file.Name), Details = new { revision = revision.Number, dueAt = row.DueAt, plannedBy = planner?.Name, reason = new LocalizedText(reason) },
            });
            canceled.Add(new CanceledPlan(row, transition, reason));
        }
        if (canceled.Count > 0) Announce(tx, actor, file);
        return canceled;
    }

    /// <summary>Behält nur vorgemerkte Wechsel, die vom jetzigen Schritt aus der Reihe nach noch möglich sind.</summary>
    public async Task PruneSchedulesAsync(DbTx tx, Actor actor, Workflow workflow, RevisionRow revision, string stepId)
    {
        var dropped = new List<ScheduleRow>();
        foreach (var row in await SchedulesAsync(tx, revision.Id))
        {
            if (workflow.Transitions.FirstOrDefault(t => t.Id == row.TransitionId) is { Timed: true } next && next.From == stepId) stepId = next.To;
            else dropped.Add(row);
        }
        await CancelAsync(tx, actor, workflow, revision, dropped);
    }

    /// <summary>Schreibt einen Eintrag in den Verlauf der Fassung; die Namen gelten, wie sie jetzt sind.</summary>
    public async Task RecordAsync(DbTx tx, Actor actor, RevisionRow revision, ApprovalEventKind kind, Workflow? workflow, WorkflowStep? from, WorkflowStep? to, WorkflowTransition? transition = null, MoveDetails? details = null) =>
        await tx.ExecuteAsync(
            """
            INSERT INTO approval_events (id, file_id, revision_id, revision, kind, at, actor, workflow, workflow_text, from_name, from_text, to_name, to_text, to_status, action, action_text, comment, due_at, late, planned_by, signature, reason)
            VALUES (@id, @FileId, @revisionId, @Number, @kind, @now, @actor, @workflow, @workflowText, @fromName, @fromText, @toName, @toText, @toStatus, @action, @actionText, @comment, @due, @late, @plannedBy, @signature, @Reason)
            """,
            new
            {
                id = Ids.New(), revision.FileId, revisionId = revision.Id, revision.Number, kind = EnumText.Of(kind), now = clock.UnixMs, actor = actor.ToRef().ToColumn(), workflow = workflow?.Name, workflowText = workflow?.NameKey,
                fromName = from?.Name, fromText = from?.NameKey, toName = to?.Name, toText = to?.NameKey, toStatus = to is null ? null : EnumText.Of(to.Status), action = transition?.Name, actionText = transition?.NameKey,
                comment = details?.Comment, due = details?.DueAt, late = details?.Late == true ? 1 : 0, plannedBy = details?.PlannedBy, signature = SignatureText(details?.Signature), details?.Reason,
            });

    /// <summary>Meldet der Oberfläche, dass sich an einer Datei etwas geändert hat.</summary>
    public void Announce(DbTx tx, Actor actor, FileRow file)
    {
        if (file.TrashId is not null) return;
        LibraryEvents.File(events, clock, tx, file, "approval", actor);
        events.PublishAfter(tx, Topic, new { type = "file", id = file.Id, folderId = file.FolderId }, file.FolderId is null ? null : new EventScope { FolderId = file.FolderId });
    }

    /// <summary>Personen, die an einem Durchlauf schon beteiligt sind.</summary>
    public static Task<IReadOnlyList<NamedRef>> ParticipantsAsync(DbSession session, string revisionId) =>
        session.QueryAsync<NamedRef>("SELECT principal_id AS id, name FROM approval_participants WHERE revision_id = @revisionId ORDER BY name, principal_id", new { revisionId });

    public static string? SignatureText(ApprovalSignature? signature) => signature is null ? null : SetzereiJson.Write(signature);

    private async Task EnterAsync(DbTx tx, Actor actor, RevisionRow revision, Workflow workflow, WorkflowStep step)
    {
        await tx.ExecuteAsync("DELETE FROM approval_states WHERE revision_id = @Id", new { revision.Id });
        await tx.ExecuteAsync("INSERT INTO approval_states (revision_id, file_id, workflow_id, step_id, author_id, since, changed_by, changed_by_id) VALUES (@Id, @FileId, @workflow, @step, @author, @now, @by, @byId)",
            new { revision.Id, revision.FileId, workflow = workflow.Id, step = step.Id, author = PrincipalRef.FromColumn(revision.CreatedBy)?.Id, now = clock.UnixMs, by = actor.ToRef().ToColumn(), byId = actor.Id });
        await ResetParticipantsAsync(tx, revision);
    }

    /// <summary>Ein Durchlauf beginnt mit allen, die seit der letzten Freigabe Fassungen angelegt haben.</summary>
    private static async Task ResetParticipantsAsync(DbTx tx, RevisionRow revision)
    {
        await tx.ExecuteAsync("DELETE FROM approval_participants WHERE revision_id = @Id", new { revision.Id });
        var authors = await tx.QueryAsync<string>(
            """
            SELECT DISTINCT created_by FROM library_revisions WHERE file_id = @FileId AND position <= @Position
              AND position > COALESCE((SELECT MAX(position) FROM library_revisions WHERE file_id = @FileId AND position < @Position AND published_at IS NOT NULL), 0)
            """, new { revision.FileId, revision.Position });
        foreach (var author in authors) await AddParticipantAsync(tx, revision.Id, PrincipalRef.FromColumn(author));
    }

    private static async Task AddParticipantAsync(DbTx tx, string revisionId, PrincipalRef? who)
    {
        if (who?.Id is null) return;
        await tx.ExecuteAsync("INSERT INTO approval_participants (revision_id, principal_id, name) VALUES (@revisionId, @Id, @Name) ON CONFLICT DO NOTHING", new { revisionId, who.Id, who.Name });
    }

    private static object? AuditOf(ApprovalSignature? signature) => signature is null ? null : new
    {
        by = signature.By.Name, at = signature.At.ToString("O", CultureInfo.InvariantCulture), method = signature.Method, meaning = signature.Meaning, contentSha256 = signature.ContentSha256,
    };
}

/// <summary>Ein Wechsel, der später stattfinden soll.</summary>
internal sealed record PlannedMove(WorkflowTransition Transition, DateTimeOffset DueAt, string? Comment, ApprovalSignature? Signature, IReadOnlyList<Operations.MailRecipient>? Recipients = null);

/// <summary>Etwas Vorgemerktes, das der Server gestrichen hat.</summary>
/// <param name="Row">Was vorgemerkt war.</param>
/// <param name="Transition">Übergang, wenn es ihn noch gibt.</param>
/// <param name="Reason">Textschlüssel des Grundes.</param>
internal sealed record CanceledPlan(ScheduleRow Row, WorkflowTransition? Transition, string Reason);
