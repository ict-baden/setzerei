// SPDX-License-Identifier: MIT
using Dapper;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Approval;

/// <summary>Aufgaben, Stand einer Datei und Entscheidungen.</summary>
internal sealed class ApprovalService(
    Db db, WorkflowStore store, ApprovalEngine engine, ApprovedFiles files, ApprovalNotifier notifier, IReauthentication reauthentication, ISettings settings, IAuditLog audit, Clock clock)
{
    /// <summary>So viele Dateien lassen sich auf einmal entscheiden.</summary>
    public const int MaxItems = 200;

    private const int MaxComment = 2000;
    private const int MaxHistory = 500;

    /// <summary>Weiter voraus vormerken hat keinen Sinn und deutet auf einen Tippfehler im Jahr.</summary>
    private static readonly TimeSpan MaxAhead = TimeSpan.FromDays(3660);

    private static readonly ListDefinition Tasks = new ListDefinition(
            """
            s.revision_id, s.file_id, s.workflow_id, s.step_id, s.author_id, s.since, s.changed_by, s.changed_by_id, s.comment, f.name, f.folder_id, f.kind, f.published_id,
            r.major, r.minor, r.content_sha256, r.comment AS revision_comment, r.created_by, p.major AS released_major, p.minor AS released_minor
            """,
            "approval_states s JOIN library_files f ON f.id = s.file_id JOIN library_revisions r ON r.id = s.revision_id LEFT JOIN library_revisions p ON p.id = f.published_id", "s.revision_id")
        .Text("name", "f.name", "f.name_key").Token("kind", "f.kind").Token("workflow", "s.workflow_id", sortable: false).Token("step", "s.step_id", sortable: false).Token("author", "s.author_id", sortable: false)
        .Time("since", "s.since").Search("f.name", "s.comment", "r.comment").DefaultSort("since");

    /// <summary>Eine Seite Aufgaben.</summary>
    public Task<Page<ApprovalTask>> TasksAsync(IAccess access, ApprovalView view, ListQuery query, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var plan = await store.PlanAsync(r);
        var (where, args) = Where(access, plan, view);
        var page = await Tasks.PageAsync<TaskRow>(r, query, where, args);
        if (page.Items.Count == 0) return new Page<ApprovalTask>([], page.Next, page.Total);
        var tree = await store.TreeAsync(r);
        var ids = new { ids = JsonList.Of(page.Items.Select(i => i.RevisionId)) };
        var people = (await r.QueryAsync<ParticipantRow>("SELECT revision_id, principal_id, name FROM approval_participants WHERE revision_id {IN ids}", ids)).ToLookup(p => p.RevisionId, p => new NamedRef(p.PrincipalId, p.Name));
        var schedules = (await r.QueryAsync<ScheduleRow>("SELECT * FROM approval_schedules WHERE revision_id {IN ids} ORDER BY due_at", ids)).ToLookup(s => s.RevisionId);
        return page.Select(row =>
        {
            var workflow = plan.Find(row.WorkflowId)!;
            var step = workflow.Step(row.StepId)!;
            var options = Options(access, workflow, step, row.FolderId, row, [.. people[row.RevisionId]]);
            return new ApprovalTask
            {
                RevisionId = row.RevisionId, FileId = row.FileId, Name = row.Name, Path = tree.PathOf(row.FolderId, row.Name), Kind = EnumText.Parse<LibraryFileKind>(row.Kind), Revision = RevisionRow.Format(row.Major, row.Minor),
                ContentSha256 = row.ContentSha256, ReleasedRevision = row.PublishedId == row.RevisionId || row.ReleasedMajor is null ? null : RevisionRow.Format(row.ReleasedMajor.Value, row.ReleasedMinor ?? 0),
                Workflow = workflow.ToName(), Step = NameOf(step), Since = row.Since, ChangedBy = PrincipalRef.FromColumn(row.ChangedBy), Comment = row.Comment, RevisionComment = row.RevisionComment, Author = PrincipalRef.FromColumn(row.CreatedBy),
                Schedule = Schedules(access, workflow, row.FolderId, schedules[row.RevisionId]).FirstOrDefault(),
                Transitions = [.. options.Where(o => o.Refusal is null)], Refused = [.. options.Where(o => o.Refusal is not null)],
            };
        });
    }, ct);

    /// <summary>Zahlen für Übersicht und Menü.</summary>
    public Task<ApprovalSummary> SummaryAsync(IAccess access, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var plan = await store.PlanAsync(r);
        var mine = await CountAsync(ApprovalView.Mine);
        return new ApprovalSummary(mine.Count, (await CountAsync(ApprovalView.Drafts)).Count, (await CountAsync(ApprovalView.Scheduled)).Count, (await CountAsync(ApprovalView.Open)).Count, mine.Oldest);

        async Task<CountRow> CountAsync(ApprovalView view)
        {
            var (where, args) = Where(access, plan, view);
            return (await r.FirstAsync<CountRow>($"SELECT COUNT(*) AS count, MIN(s.since) AS oldest FROM approval_states s JOIN library_files f ON f.id = s.file_id WHERE {where}", args))!;
        }
    }, ct);

    /// <summary>Freigabe einer Datei: Stand, mögliche Wechsel und Verlauf. Ohne Recht an Entwürfen nur, was die freigegebene Fassung betrifft.</summary>
    public async Task<FileApproval> FileAsync(IAccess access, string fileId, CancellationToken ct = default)
    {
        var next = new List<(Workflow Workflow, WorkflowStep Step, string? FolderId, StateRow State, IReadOnlyList<NamedRef> People)>();
        var result = await db.ReadAsync(async r =>
        {
            var file = await FileReader.LoadAsync(r, access, fileId);
            var drafts = access.HasFolder(file.FolderId, FolderRight.ReadDrafts);
            var plan = await store.PlanAsync(r);
            var tree = await store.TreeAsync(r);
            var events = await r.QueryAsync<EventRow>($"SELECT * FROM approval_events WHERE file_id = @fileId{(drafts ? "" : " AND revision_id = @published AND to_status = 'published' AND kind = 'changed'")} ORDER BY at DESC, id DESC LIMIT {MaxHistory}",
                new { fileId, published = file.PublishedId });
            return new FileApproval
            {
                FileId = file.Id, Name = file.Name, Path = tree.PathOf(file.FolderId, file.Name), Kind = file.FileKind, Required = await store.EffectiveAsync(r, file.FolderId) is not null,
                Draft = drafts && file.LatestId != file.PublishedId ? await ApprovalAsync(file.LatestId) : null, Released = file.PublishedId is { } published ? await ApprovalAsync(published) : null, History = [.. events.Select(Item)],
            };

            async Task<RevisionApproval?> ApprovalAsync(string revisionId)
            {
                if (await ApprovalEngine.StateAsync(r, revisionId) is not { } state || plan.Find(state.WorkflowId) is not { } workflow || workflow.Step(state.StepId) is not { } step) return null;
                var revision = await ApprovalEngine.RevisionAsync(r, revisionId);
                var people = await ApprovalEngine.ParticipantsAsync(r, revisionId);
                if (workflow.Waits(step)) next.Add((workflow, step, file.FolderId, state, people));
                return new RevisionApproval
                {
                    RevisionId = revisionId, Revision = revision.Number, Workflow = workflow.ToName(), Steps = [.. workflow.Steps.Select(NameOf)], Step = NameOf(step), Since = state.Since, ChangedBy = drafts ? PrincipalRef.FromColumn(state.ChangedBy) : null,
                    Comment = drafts ? state.Comment : null, Author = drafts ? PrincipalRef.FromColumn(revision.CreatedBy) : null, Transitions = drafts ? Options(access, workflow, step, file.FolderId, state, people) : [],
                    Schedules = Schedules(access, workflow, file.FolderId, await ApprovalEngine.SchedulesAsync(r, revisionId)),
                };
            }
        }, ct);
        if (result.Draft is null || next.Count == 0) return result;
        var waiting = next[0];
        var names = await notifier.NextAsync(waiting.Workflow, waiting.Step, waiting.FolderId, waiting.State, waiting.People, 20, ct);
        return result with { Draft = result.Draft with { Next = [.. names.Select(n => new NamedRef(n.Id, n.Name))] } };
    }

    /// <summary>
    /// Bringt Fassungen in einen anderen Schritt oder merkt es vor. Alle müssen im selben Schritt stehen. Hat sich an einer seit dem Öffnen
    /// etwas geändert, wird sie ausgelassen; die übrigen gehen weiter. Braucht der Schritt eine Unterschrift, gilt eine erneute Anmeldung für
    /// alle zusammen, unterschrieben wird jede Fassung einzeln.
    /// </summary>
    public async Task<BulkResult> ChangeAsync(IAccess access, StepChangeInput input, string? confirmation = null, CancellationToken ct = default)
    {
        var (items, comment, recipients) = Check(input);
        var stepId = items[0].StepId;
        var plan = await db.ReadAsync(store.PlanAsync, ct);
        var workflow = plan.Workflows.Values.FirstOrDefault(w => w.Step(stepId) is not null) ?? throw ApprovalErrors.StateChanged.With(("name", null));
        var path = Path(workflow, stepId, input, comment);
        if (recipients is not null && !workflow.Step(path[0].To)!.RecipientsOpen)
        {
            var validation = new Validation();
            validation.Add("recipients", "approval.check.recipientsFixed");
            validation.ThrowIfInvalid();
        }
        var signs = path.Any(t => workflow.Step(t.To)!.Signature);
        if (signs) RequireRead(workflow, input); // vor der erneuten Anmeldung, die nur einmal gilt
        var method = signs ? await SignAsync(access, input.Password, confirmation, items.Count, ct) : null;

        var reached = new List<StepReached>();
        var result = await BulkResult.RunAsync(items.Select(i => i.RevisionId), async revisionId =>
        {
            var item = items.First(i => i.RevisionId == revisionId);
            // Gelesen wird vor der Transaktion: Dafür muss die Vorlage geöffnet werden.
            var captured = ReleasesAnew(workflow, path) ? await files.CaptureAsync(revisionId, ct) : null;
            var done = await db.WriteAsync(tx => ChangeOneAsync(tx, access, item, input, comment, recipients, method, captured), ct);
            if (done is not null) reached.Add(done);
        });
        await notifier.SendAsync(reached);
        return result;
    }

    /// <summary>Streicht einen vorgemerkten Wechsel und was darauf folgen sollte.</summary>
    public Task CancelScheduleAsync(IAccess access, string id, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        var plan = await store.PlanAsync(tx);
        var row = await tx.FirstAsync<ScheduleRow>("SELECT * FROM approval_schedules WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        var file = await FileService.LockAsync(tx, row.FileId);
        FileService.RequireVisible(access, file);
        if (!access.HasFolder(file.FolderId, FolderRight.ReadDrafts)) throw CommonErrors.NotFound.Error();
        row = await tx.FirstAsync<ScheduleRow>("SELECT * FROM approval_schedules WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error(); // inzwischen ausgeführt
        var state = (await ApprovalEngine.StateAsync(tx, row.RevisionId))!;
        var workflow = plan.Find(state.WorkflowId)!;
        if (!CanCancel(access, workflow, file.FolderId, row)) throw ApprovalErrors.RoleMissing.Error();
        var revision = await ApprovalEngine.RevisionAsync(tx, row.RevisionId);
        var dropped = (await ApprovalEngine.SchedulesAsync(tx, row.RevisionId)).Where(s => s.DueAt >= row.DueAt).ToList();
        await engine.CancelAsync(tx, access.Actor, workflow, revision, dropped);
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("approval", "approval.scheduleCanceled") { Target = new AuditTarget("file", file.Id, file.Name), Details = new { revision = revision.Number, dueAt = row.DueAt } });
        engine.Announce(tx, access.Actor, file);
    }, ct);

    /// <summary>Führt fällige Wechsel aus; liefert ihre Zahl. Dateien im Papierkorb warten, bis jemand sie zurückholt.</summary>
    public async Task<int> RunDueAsync(CancellationToken ct = default)
    {
        var done = 0;
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        Exception? failure = null;
        // Nacheinander: Auf eine Veröffentlichung kann ihre Rücknahme folgen, wenn der Server länger stand.
        while (true)
        {
            var due = await db.ReadAsync(r => r.QueryAsync<ScheduleRow>(
                "SELECT s.* FROM approval_schedules s JOIN library_files f ON f.id = s.file_id WHERE s.due_at <= @now AND f.trash_id IS NULL ORDER BY s.due_at, s.id LIMIT 500", new { now = clock.UnixMs }), ct);
            var open = due.Where(d => !failed.Contains(d.Id) && !skipped.Contains(d.Id)).ToList();
            if (open.Count == 0) break;
            var reached = new List<StepReached>();
            var dropped = new List<PlanDropped>();
            foreach (var row in open)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var (step, canceled) = await db.WriteAsync(tx => ExecuteAsync(tx, row.Id), ct);
                    dropped.AddRange(canceled);
                    if (step is null)
                    {
                        skipped.Add(row.Id); // gestrichen, oder der Wechsel davor ist gescheitert; dann kommen beide beim nächsten Lauf
                        continue;
                    }
                    done++;
                    reached.Add(step);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed.Add(row.Id); // die übrigen dürfen nicht daran hängen; beim nächsten Lauf kommt er wieder dran
                    failure = ex;
                }
            }
            await notifier.SendAsync(reached);
            await notifier.SendAsync(dropped);
        }
        if (failed.Count > 0) throw new InvalidOperationException($"{failed.Count} vorgemerkte Wechsel ließen sich nicht ausführen.", failure);
        return done;
    }

    /// <summary>Vorlagen, aus denen ein Arbeitsplatz ohne Verbindung drucken darf, mit dem Ende der Frist.</summary>
    public async Task<OfflineTemplates> OfflineAsync(IAccess access, int limit, string? cursor, CancellationToken ct = default)
    {
        access.Require(Permissions.ClientPrint);
        var offline = await settings.GetAsync<OfflineSettings>(ct);
        if (!offline.Enabled) return new OfflineTemplates(false, [], null);
        limit = Math.Clamp(limit, 1, ListQuery.MaxLimit);
        var now = clock.Now;
        return await db.ReadAsync(async r =>
        {
            var tree = await store.TreeAsync(r);
            var plan = await store.PlanAsync(r);
            var (print, ids) = access.Folders(FolderRight.Print).Sql("f.folder_id", "printable");
            var (read, readable) = access.Folders(FolderRight.Read).Sql("f.folder_id", "readable");
            var rows = await r.QueryAsync<OfflineRow>(
                $"""
                SELECT f.id, f.name, f.folder_id, r.id AS revision_id, r.major, r.minor, r.content_sha256 FROM library_files f JOIN library_revisions r ON r.id = f.published_id
                WHERE f.trash_id IS NULL AND f.retired = 0 AND f.kind = 'template' AND f.id > @after AND {print} AND {read} ORDER BY f.id LIMIT @take
                """, new { printable = ids, readable, after = cursor ?? "", take = limit + 1 });
            var page = rows.Take(limit).ToList();
            var schedules = (await r.QueryAsync<ScheduleRow>("SELECT * FROM approval_schedules WHERE revision_id {IN ids}", new { ids = JsonList.Of(page.Select(p => p.RevisionId)) })).ToLookup(s => s.RevisionId);
            var items = new List<OfflineTemplate>();
            foreach (var row in page)
            {
                // Eine geplante Rücknahme verkürzt die Frist; ohne Verbindung erführe der Arbeitsplatz sonst nichts davon.
                var until = now.AddDays(offline.Days);
                foreach (var schedule in schedules[row.RevisionId])
                {
                    var leaves = plan.Workflows.Values.Any(w => w.Transitions.Any(t => t.Id == schedule.TransitionId && w.Step(t.To)!.Status != ApprovalStatus.Published));
                    if (leaves && schedule.DueAt < until) until = schedule.DueAt;
                }
                if (until > now) items.Add(new OfflineTemplate(row.Id, tree.PathOf(row.FolderId, row.Name), row.RevisionId, RevisionRow.Format(row.Major, row.Minor), row.ContentSha256, until));
            }
            return new OfflineTemplates(true, items, rows.Count > limit ? page[^1].Id : null);
        }, ct);
    }

    // ---- Wechsel ----

    private static (IReadOnlyList<StepChangeItem> Items, string? Comment, IReadOnlyList<MailRecipient>? Recipients) Check(StepChangeInput input)
    {
        var validation = new Validation();
        var items = (input.Items ?? []).DistinctBy(i => i.RevisionId).ToList();
        if (items.Count == 0) validation.Add("items", "common.required");
        else if (items.Count > MaxItems) validation.Add("items", "common.tooMany", ("max", MaxItems));
        else if (items.Any(i => !Ids.IsValid(i.FileId) || !Ids.IsValid(i.RevisionId) || !Ids.IsValid(i.StepId))) validation.Add("items", "common.required");
        else if (items.Any(i => i.StepId != items[0].StepId)) validation.Add("items", "approval.check.sameStep");
        var comment = validation.Text("comment", input.Comment, MaxComment, multiline: true);
        var recipients = input.Recipients is { Count: > 0 } ? WorkflowService.Recipients(validation, "recipients", input.Recipients) : null;
        validation.ThrowIfInvalid();
        return (items, string.IsNullOrEmpty(comment) ? null : comment, recipients);
    }

    /// <summary>Der gewählte Übergang und die, die danach vorgemerkt werden sollen.</summary>
    private List<WorkflowTransition> Path(Workflow workflow, string stepId, StepChangeInput input, string? comment)
    {
        var validation = new Validation();
        var path = new List<WorkflowTransition>();
        var last = input.DueAt ?? clock.Now;
        var latest = clock.Now + MaxAhead;
        if (input.DueAt is { } due && (due <= clock.Now || due > latest)) validation.Add("dueAt", due > latest ? "approval.check.tooFar" : "approval.check.past");
        var wanted = (input.Follow ?? []).Take(5).ToList();
        foreach (var (to, index) in wanted.Select(f => f.To).Prepend(input.To).Select((t, i) => (t, i)))
        {
            var transition = workflow.From(stepId).FirstOrDefault(t => t.To == to) ?? throw ApprovalErrors.NoTransition.With(("step", ApprovalGate.StepText(workflow.Step(stepId)!)));
            var field = index == 0 ? "dueAt" : $"follow.{index - 1}.dueAt";
            if ((index > 0 || input.DueAt is not null) && !transition.Timed) validation.Add(field, "approval.check.notTimed");
            if (index > 0)
            {
                var at = wanted[index - 1].DueAt;
                if (at <= last || at > latest) validation.Add(field, at > latest ? "approval.check.tooFar" : "approval.check.order");
                last = at;
            }
            if (transition.CommentRequired && comment is null) validation.Add("comment", "approval.check.comment");
            path.Add(transition);
            stepId = transition.To;
        }
        validation.ThrowIfInvalid();
        return path;
    }

    /// <summary>Unterschreiben lässt sich nur, was zu lesen war: Der Handelnde muss den Ablauf vor sich gehabt haben, der jetzt gilt.</summary>
    private static void RequireRead(Workflow workflow, StepChangeInput input)
    {
        if (input.WorkflowVersion is not { } seen) throw CommonErrors.Invalid.ForField("workflowVersion", "common.required");
        if (seen != workflow.Version) throw ApprovalErrors.WorkflowChanged.With(("workflow", ApprovalGate.NameText(workflow.Name, workflow.NameKey)));
    }

    /// <summary>Auf dem Weg wird eine Fassung druckbar, die es vorher nicht war.</summary>
    private static bool ReleasesAnew(Workflow workflow, IReadOnlyList<WorkflowTransition> path) =>
        workflow.Step(path[0].From)!.Status != ApprovalStatus.Published && path.Any(t => workflow.Step(t.To)!.Status == ApprovalStatus.Published);

    private async Task<string> SignAsync(IAccess access, string? password, string? confirmation, int count, CancellationToken ct)
    {
        var method = await reauthentication.MethodAsync(access, ct);
        if (method == ReauthenticationMethod.None) throw ApprovalErrors.PersonRequired.Error();
        if (method == ReauthenticationMethod.Password ? string.IsNullOrEmpty(password) : string.IsNullOrEmpty(confirmation)) throw ApprovalErrors.SignatureRequired.With(("method", EnumText.Of(method)));
        try
        {
            await reauthentication.ConfirmAsync(access, method == ReauthenticationMethod.Password ? new ReauthenticationProof(password, null) : new ReauthenticationProof(null, confirmation), ct);
        }
        catch (ApiException ex) when (ex.Status is 401 or 403 or 409)
        {
            await audit.WriteAsync(access.Actor, new AuditEntry("approval", "approval.signatureFailed") { Success = false, Details = new { files = count, code = ex.Code } }, ct);
            // Kein 401: Die Sitzung gilt weiter, nur die Unterschrift nicht.
            throw ApprovalErrors.SignatureFailed.With(("method", EnumText.Of(method)));
        }
        return method == ReauthenticationMethod.Password ? "password" : "provider";
    }

    private async Task<StepReached?> ChangeOneAsync(DbTx tx, IAccess access, StepChangeItem item, StepChangeInput input, string? comment, IReadOnlyList<MailRecipient>? recipients, string? method, CapturedFiles? captured)
    {
        // Der Ablauf kann seit der Prüfung geändert sein; maßgeblich ist der Stand in dieser Transaktion.
        var plan = await store.PlanAsync(tx);
        var file = await FileService.LockAsync(tx, item.FileId);
        FileService.RequireVisible(access, file);
        if (!access.HasFolder(file.FolderId, FolderRight.ReadDrafts)) throw CommonErrors.Forbidden.With(("permission", "folder.readDrafts"));
        var state = await ApprovalEngine.StateAsync(tx, item.RevisionId);
        if (state is null || state.FileId != file.Id || state.StepId != item.StepId) throw ApprovalErrors.StateChanged.With(("name", file.Name));
        if (file.Retired) throw LibraryErrors.Retired.With(("name", file.Name));
        // An der freigegebenen Fassung lässt sich entscheiden, auch wenn schon jemand an der nächsten arbeitet.
        if (item.RevisionId == file.LatestId && item.RevisionId != file.PublishedId && await FileService.CheckoutAsync(tx, file.Id) is { } held) throw FileService.Held(file, held);

        var workflow = plan.Find(state.WorkflowId)!;
        var path = Path(workflow, state.StepId, input, comment);
        if (path.Any(t => workflow.Step(t.To)!.Signature))
        {
            if (method is null) throw ApprovalErrors.StateChanged.With(("name", file.Name));
            RequireRead(workflow, input);
        }
        var revision = await ApprovalEngine.RevisionAsync(tx, state.RevisionId);
        var people = (await ApprovalEngine.ParticipantsAsync(tx, state.RevisionId)).ToList();
        var assumed = state;
        foreach (var transition in path)
        {
            if (ApprovalRules.Refusal(access, transition, file.FolderId, assumed, people) is { } refusal) throw new ApiException(403, refusal.Code, refusal.Key, refusal.Args);
            // Für den nächsten geplanten Wechsel zählt, wer diesen vornimmt.
            if (access.Actor.Id is { } me && !workflow.Step(transition.To)!.Initial) people.Add(new NamedRef(me, access.Actor.DisplayName));
            assumed = new StateRow { StepId = transition.To, WorkflowId = state.WorkflowId, AuthorId = state.AuthorId, ChangedById = access.Actor.Id };
        }

        if (ReleasesAnew(workflow, path))
        {
            // Verweise gelten ab dem Ordner der Vorlage; wurde sie eben verschoben, meinen sie vielleicht andere Dateien.
            if (captured is null || captured.FolderId != file.FolderId) throw ApprovalErrors.StateChanged.With(("name", file.Name));
            if (item.FilesStamp is { } seen && seen != captured.Stamp) throw ApprovalErrors.FilesChanged.With(("name", file.Name));
            await files.StoreAsync(tx, state.RevisionId, captured);
        }
        var planned = new List<PlannedMove>();
        if (input.DueAt is { } due) planned.Add(new PlannedMove(path[0], due, comment, SignatureFor(path[0]), recipients));
        planned.AddRange(path.Skip(1).Select((t, i) => new PlannedMove(t, input.Follow[i].DueAt, comment, SignatureFor(t))));
        if (input.DueAt is not null)
        {
            await engine.ScheduleAsync(tx, access.Actor, workflow, file, revision, planned);
            return null;
        }
        await engine.MoveAsync(tx, access.Actor, plan, file, state, path[0], new MoveDetails { Comment = comment, Signature = SignatureFor(path[0]) });
        // Eine zurückgezogene Fassung, die schon einen Nachfolger hat, verlässt den Ablauf; für sie lässt sich nichts mehr vormerken.
        if (planned.Count > 0 && await ApprovalEngine.StateAsync(tx, revision.Id) is null) throw ApprovalErrors.NoTransition.With(("step", ApprovalGate.StepText(workflow.Step(path[0].To)!)));
        if (planned.Count > 0) await engine.ScheduleAsync(tx, access.Actor, workflow, file, await ApprovalEngine.RevisionAsync(tx, revision.Id), planned);
        return await ReachedAsync(tx, file.Id, state, workflow, path[0], access.Actor.ToRef(), comment, recipients);

        ApprovalSignature? SignatureFor(WorkflowTransition transition)
        {
            var step = workflow.Step(transition.To)!;
            return step.Signature ? new ApprovalSignature { By = access.Actor.ToRef(), At = clock.Now, Method = method!, Meaning = step.Meaning, ContentSha256 = revision.ContentSha256 } : null;
        }
    }

    /// <summary>
    /// Führt einen vorgemerkten Wechsel aus. Maßgeblich ist, was jetzt gilt, nicht was beim Vormerken galt: Dürfte ihn heute niemand mehr so
    /// vormerken, entfällt er.
    /// </summary>
    private async Task<(StepReached? Reached, IReadOnlyList<PlanDropped> Dropped)> ExecuteAsync(DbTx tx, string scheduleId)
    {
        if (await tx.FirstAsync<ScheduleRow>("SELECT * FROM approval_schedules WHERE id = @scheduleId", new { scheduleId }) is not { } found) return (null, []);
        var plan = await store.PlanAsync(tx);
        var file = await FileService.LockAsync(tx, found.FileId);
        if (await tx.FirstAsync<ScheduleRow>("SELECT * FROM approval_schedules WHERE id = @scheduleId", new { scheduleId }) is not { } row) return (null, []); // inzwischen gestrichen
        var state = (await ApprovalEngine.StateAsync(tx, row.RevisionId))!;
        var workflow = plan.Find(state.WorkflowId)!;
        var revision = await ApprovalEngine.RevisionAsync(tx, row.RevisionId);
        var canceled = await engine.ReviewSchedulesAsync(tx, Actor.System(), workflow, file, state, revision);
        IReadOnlyList<PlanDropped> dropped = [];
        if (canceled.Count > 0)
        {
            var path = (await store.TreeAsync(tx)).PathOf(file.FolderId, file.Name);
            dropped = [.. canceled.Select(p => new PlanDropped(file, path, revision.Number, state, workflow, p, Actor.System().ToRef()))];
        }
        if (canceled.Any(p => p.Row.Id == row.Id) || workflow.Transitions.First(t => t.Id == row.TransitionId) is not { } transition || transition.From != state.StepId) return (null, dropped);
        await tx.ExecuteOneAsync("DELETE FROM approval_schedules WHERE id = @Id", new { row.Id });
        await engine.MoveAsync(tx, Actor.System(), plan, file, state, transition, new MoveDetails
        {
            Comment = row.Comment, Signature = row.Signature is null ? null : SetzereiJson.Read<ApprovalSignature>(row.Signature), PlannedBy = row.CreatedBy, DueAt = row.DueAt, Late = clock.Now - row.DueAt > TimeSpan.FromMinutes(5),
        });
        return (await ReachedAsync(tx, file.Id, state, workflow, transition, PrincipalRef.FromColumn(row.CreatedBy) ?? Actor.System().ToRef(), row.Comment, row.Recipients is null ? null : SetzereiJson.Read<List<MailRecipient>>(row.Recipients)), dropped);
    }

    private async Task<StepReached> ReachedAsync(DbTx tx, string fileId, StateRow before, Workflow workflow, WorkflowTransition transition, PrincipalRef by, string? comment, IReadOnlyList<MailRecipient>? recipients)
    {
        var file = (await tx.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @fileId", new { fileId }))!;
        var state = await ApprovalEngine.StateAsync(tx, before.RevisionId) ?? before;
        var path = (await store.TreeAsync(tx)).PathOf(file.FolderId, file.Name);
        return new StepReached(file, path, (await ApprovalEngine.RevisionAsync(tx, before.RevisionId)).Number, state, workflow, workflow.Step(transition.To)!, by, comment, recipients);
    }

    // ---- Lesen ----

    private static StepName NameOf(WorkflowStep step) => new(step.Id, step.Name, step.NameKey, step.Status);

    private static List<TransitionOption> Options(IAccess access, Workflow workflow, WorkflowStep step, string? folderId, StateRow state, IReadOnlyList<NamedRef> people) =>
    [
        .. workflow.From(step.Id).Select(t =>
        {
            var to = workflow.Step(t.To)!;
            return new TransitionOption
            {
                To = to.Id, Name = t.Name, NameKey = t.NameKey, Step = NameOf(to), CommentRequired = t.CommentRequired, Signature = to.Signature, Meaning = to.Meaning, Timed = t.Timed, Notify = to.Notify, RecipientsOpen = to.RecipientsOpen,
                Refusal = ApprovalRules.Refusal(access, t, folderId, state, people),
                Follow = [.. workflow.From(to.Id).Where(n => n.Timed && ApprovalRules.HasRole(access, n) && n.OtherPerson == OtherPersonRule.None).Select(n => (Go: n, To: workflow.Step(n.To)!))
                    .Select(n => new FollowOption(n.To.Id, n.Go.Name, n.Go.NameKey, n.To.Signature, n.Go.CommentRequired) { Meaning = n.To.Meaning, Step = NameOf(n.To) })],
            };
        }),
    ];

    private static bool CanCancel(IAccess access, Workflow workflow, string? folderId, ScheduleRow row) =>
        access.IsAdministrator || access.HasFolder(folderId, FolderRight.Manage) || (access.Actor.Id is { } me && PrincipalRef.FromColumn(row.CreatedBy)?.Id == me)
        || (workflow.Transitions.FirstOrDefault(t => t.Id == row.TransitionId) is { } transition && ApprovalRules.HasRole(access, transition) && access.HasFolder(folderId, FolderRight.ReadDrafts));

    private static List<ApprovalSchedule> Schedules(IAccess access, Workflow workflow, string? folderId, IEnumerable<ScheduleRow> rows)
    {
        var list = new List<ApprovalSchedule>();
        var drafts = access.HasFolder(folderId, FolderRight.ReadDrafts);
        foreach (var row in rows)
        {
            if (workflow.Transitions.FirstOrDefault(t => t.Id == row.TransitionId) is not { } transition) continue;
            list.Add(new ApprovalSchedule
            {
                Id = row.Id, Name = transition.Name, NameKey = transition.NameKey, Step = NameOf(workflow.Step(transition.To)!), DueAt = row.DueAt, Comment = drafts ? row.Comment : null, CreatedBy = drafts ? PrincipalRef.FromColumn(row.CreatedBy) : null,
                CanCancel = CanCancel(access, workflow, folderId, row),
            });
        }
        return list;
    }

    private static (string Where, DynamicParameters Args) Where(IAccess access, WorkflowPlan plan, ApprovalView view)
    {
        var args = new DynamicParameters();
        var (visible, folders) = access.Folders(FolderRight.ReadDrafts).Sql("f.folder_id", "folders");
        args.Add("folders", folders);
        args.Add("me", access.Actor.Id ?? "");
        // Eine freigegebene Fassung zählt nur mit einem vorgemerkten Wechsel; stillgelegte Dateien warten auf niemanden.
        var where = $"f.trash_id IS NULL AND {visible}";
        const string none = "1 = 0";
        switch (view)
        {
            case ApprovalView.Drafts:
                args.Add("steps", Steps((_, s) => s.Status == ApprovalStatus.InWork));
                return ($"{where} AND f.retired = 0 AND s.step_id {{IN steps}} AND s.author_id = @me AND s.revision_id = f.latest_id", args);
            case ApprovalView.Scheduled:
                return ($"{where} AND EXISTS (SELECT 1 FROM approval_schedules x WHERE x.revision_id = s.revision_id)", args);
            case ApprovalView.Open:
                args.Add("steps", Steps((w, s) => w.Waits(s)));
                return ($"{where} AND f.retired = 0 AND s.step_id {{IN steps}}", args);
            default:
                var person = access.Actor.Kind == ActorKind.User;
                var mine = plan.Workflows.Values.SelectMany(w => w.Steps.Where(w.Waits).SelectMany(s => ApprovalRules.Forward(w, s))).Where(t => ApprovalRules.HasRole(access, t) && (person || t.OtherPerson == OtherPersonRule.None)).ToList();
                if (mine.Count == 0) return (none, args);
                args.Add("anyone", Of(OtherPersonRule.None));
                args.Add("last", Of(OtherPersonRule.LastChange));
                args.Add("whole", Of(OtherPersonRule.WholeRun));
                return ($"""
                    {where} AND f.retired = 0 AND (s.step_id {"{IN anyone}"}
                      OR (s.step_id {"{IN last}"} AND COALESCE(s.changed_by_id, '') <> @me AND COALESCE(s.author_id, '') <> @me)
                      OR (s.step_id {"{IN whole}"} AND NOT EXISTS (SELECT 1 FROM approval_participants p WHERE p.revision_id = s.revision_id AND p.principal_id = @me)))
                      AND NOT EXISTS (SELECT 1 FROM approval_schedules x WHERE x.revision_id = s.revision_id)
                    """, args);

                string Of(OtherPersonRule rule) => JsonList.Of(mine.Where(t => t.OtherPerson == rule).Select(t => t.From).Distinct());
        }

        string Steps(Func<Workflow, WorkflowStep, bool> wanted) => JsonList.Of(plan.Workflows.Values.SelectMany(w => w.Steps.Where(s => wanted(w, s))).Select(s => s.Id));
    }

    private static ApprovalHistoryItem Item(EventRow row) => new()
    {
        Id = row.Id, RevisionId = row.RevisionId, Revision = row.Revision, Kind = EnumText.Parse<ApprovalEventKind>(row.Kind), At = row.At, By = PrincipalRef.FromColumn(row.Actor), Workflow = HistoryOf(row.Workflow, row.WorkflowText),
        From = HistoryOf(row.FromName, row.FromText), To = HistoryOf(row.ToName, row.ToText), ToStatus = row.ToStatus is null ? null : EnumText.Parse<ApprovalStatus>(row.ToStatus), Action = HistoryOf(row.Action, row.ActionText), Comment = row.Comment,
        DueAt = row.DueAt, Late = row.Late, PlannedBy = PrincipalRef.FromColumn(row.PlannedBy), Signature = row.Signature is null ? null : SetzereiJson.Read<ApprovalSignature>(row.Signature), Reason = row.Reason,
    };

    private static HistoryName? HistoryOf(string? name, string? key) => name is null ? null : new HistoryName(name, key);

    private sealed class CountRow
    {
        public int Count { get; set; }
        public DateTimeOffset? Oldest { get; set; }
    }

    private sealed class ParticipantRow
    {
        public string RevisionId { get; set; } = "";
        public string PrincipalId { get; set; } = "";
        public string Name { get; set; } = "";
    }

    private sealed class OfflineRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? FolderId { get; set; }
        public string RevisionId { get; set; } = "";
        public int Major { get; set; }
        public int Minor { get; set; }
        public string ContentSha256 { get; set; } = "";
    }

    private sealed class TaskRow : StateRow
    {
        public string Name { get; set; } = "";
        public string? FolderId { get; set; }
        public string Kind { get; set; } = "";
        public string? PublishedId { get; set; }
        public int Major { get; set; }
        public int Minor { get; set; }
        public string ContentSha256 { get; set; } = "";
        public string? RevisionComment { get; set; }
        public string? CreatedBy { get; set; }
        public int? ReleasedMajor { get; set; }
        public int? ReleasedMinor { get; set; }
    }

    private sealed class EventRow
    {
        public string Id { get; set; } = "";
        public string RevisionId { get; set; } = "";
        public string Revision { get; set; } = "";
        public string Kind { get; set; } = "";
        public DateTimeOffset At { get; set; }
        public string? Actor { get; set; }
        public string? Workflow { get; set; }
        public string? WorkflowText { get; set; }
        public string? FromName { get; set; }
        public string? FromText { get; set; }
        public string? ToName { get; set; }
        public string? ToText { get; set; }
        public string? ToStatus { get; set; }
        public string? Action { get; set; }
        public string? ActionText { get; set; }
        public string? Comment { get; set; }
        public DateTimeOffset? DueAt { get; set; }
        public bool Late { get; set; }
        public string? PlannedBy { get; set; }
        public string? Signature { get; set; }
        public string? Reason { get; set; }
    }
}
