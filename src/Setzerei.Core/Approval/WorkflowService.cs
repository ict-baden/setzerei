// SPDX-License-Identifier: MIT
using System.Globalization;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Approval;

/// <summary>Freigabeabläufe anlegen, ändern und löschen.</summary>
internal sealed class WorkflowService(Db db, WorkflowStore store, ApprovalEngine engine, ApprovalNotifier notifier, IAuditLog audit, IEventHub events, ITexts texts, Clock clock)
{
    public const int MaxSteps = 30;
    public const int MaxTransitions = 100;
    private const int MaxName = 80;
    private const int MaxNamed = 10;

    private static readonly ListDefinition List = new ListDefinition("w.*", "approval_workflows w", "w.id")
        .Text("name", Shown("w.name", "name"), Shown("w.name_key", "key")).Token("builtIn", "w.built_in").Time("updatedAt", "w.updated_at").Search(Shown("w.name", "name"), "COALESCE(w.description, '')").DefaultSort("name");

    /// <summary>SQL-Ausdruck für den Namen, wie ihn die Oberfläche zeigt: bei unveränderten mitgelieferten Abläufen der übersetzte aus dem Parameter.</summary>
    private static string Shown(string column, string prefix) =>
        $"CASE WHEN w.text_key IS NULL THEN {column} {string.Join(' ', BuiltInWorkflows.All.Select(b => $"WHEN w.text_key = '{BuiltInWorkflows.TextPrefix}{b.Key}' THEN @{prefix}_{b.Key}"))} ELSE {column} END";

    /// <summary>Eine Seite Abläufe; Suche und Reihenfolge gelten für die Namen in <paramref name="language"/>, so wie die Oberfläche sie zeigt.</summary>
    public Task<Page<WorkflowItem>> ListAsync(IAccess access, ListQuery query, string? language = null, CancellationToken ct = default)
    {
        access.Require(Permissions.ApprovalView);
        var names = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var key in BuiltInWorkflows.All.Select(b => b.Key))
        {
            var name = texts.Get(language ?? "en", BuiltInWorkflows.TextPrefix + key);
            names["name_" + key] = name;
            names["key_" + key] = NameKey.Of(name);
        }
        return db.ReadAsync(async r =>
        {
            var page = await List.PageAsync<WorkflowRow>(r, query, args: names);
            return new Page<WorkflowItem>(await MapAsync(r, access, page.Items), page.Next, page.Total);
        }, ct);
    }

    /// <summary>Ein Ablauf.</summary>
    public Task<WorkflowItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.ApprovalView);
        return db.ReadAsync(r => ReadAsync(r, access, id), ct);
    }

    /// <summary>Rollen, die sich in Übergängen wählen lassen. Ihre Namen darf jeder sehen, der Abläufe sieht.</summary>
    public Task<IReadOnlyList<WorkflowRole>> RolesAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.ApprovalView);
        return db.ReadAsync(async r => (IReadOnlyList<WorkflowRole>)[.. (await r.QueryAsync<RoleRow>(
            "SELECT r.id, r.name, r.built_in, r.name_customized, r.status, (SELECT COUNT(*) FROM security_role_members m WHERE m.role_id = r.id) AS members FROM security_roles r ORDER BY r.name_key"))
            .Select(o => new WorkflowRole(o.Id, o.Name, RoleNames.KeyOf(o.BuiltIn, o.NameCustomized), o.Status == "active", o.Members))], ct);
    }

    /// <summary>Legt einen Ablauf an.</summary>
    public Task<WorkflowItem> CreateAsync(IAccess access, WorkflowInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.ApprovalManage);
        return db.WriteAsync(async tx =>
        {
            await store.BeginAsync(tx);
            var validation = new Validation();
            var name = validation.Required("name", input.Name.Value, MaxName);
            var description = validation.Text("description", input.Description.Value, 500, multiline: true);
            var (steps, transitions) = await CheckAsync(tx, validation, input.Steps.Value, input.Transitions.Value, null);
            validation.ThrowIfInvalid();
            return await InsertAsync(tx, access, name, description, steps, transitions, null);
        }, ct);
    }

    /// <summary>Kopiert einen Ablauf unter neuem Namen; ohne Namen mit einer laufenden Nummer.</summary>
    public Task<WorkflowItem> CopyAsync(IAccess access, string id, string? name, CancellationToken ct = default)
    {
        access.Require(Permissions.ApprovalManage);
        return db.WriteAsync(async tx =>
        {
            var plan = await store.BeginAsync(tx);
            var source = plan.Find(id) ?? throw CommonErrors.NotFound.Error();
            var validation = new Validation();
            var wanted = string.IsNullOrWhiteSpace(name) ? null : validation.Required("name", name, MaxName);
            validation.ThrowIfInvalid();
            for (var number = 2; wanted is null; number++)
            {
                var suffix = string.Create(CultureInfo.InvariantCulture, $" ({number})");
                var candidate = source.Name[..Math.Min(source.Name.Length, MaxName - suffix.Length)] + suffix;
                if (!await IsTakenAsync(tx, candidate, "")) wanted = candidate;
            }
            var ids = source.Steps.ToDictionary(s => s.Id, _ => Ids.New(), StringComparer.Ordinal);
            var description = await tx.ScalarAsync<string>("SELECT description FROM approval_workflows WHERE id = @id", new { id });
            return await InsertAsync(tx, access, wanted, description, [.. source.Steps.Select(s => s with { Id = ids[s.Id] })], [.. source.Transitions.Select(t => t with { Id = Ids.New(), From = ids[t.From], To = ids[t.To] })], source.Name);
        }, ct);
    }

    /// <summary>
    /// Ändert einen Ablauf. Laufende Freigaben gehen im neuen weiter. Entfällt ein Schritt, in dem noch Dateien stehen, braucht es in
    /// <see cref="WorkflowInput.Replacements"/> einen Ersatz. Was vorgemerkt ist und nach den neuen Regeln nicht mehr vorgemerkt werden könnte,
    /// wird gestrichen; wer es vorgemerkt hat, bekommt eine Mail.
    /// </summary>
    public async Task<WorkflowItem> UpdateAsync(IAccess access, string id, WorkflowInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.ApprovalManage);
        IReadOnlyList<PlanDropped> dropped = [];
        var updated = await db.WriteAsync(async tx =>
        {
            dropped = []; // die Transaktion kann wiederholt werden
            var plan = await store.BeginAsync(tx);
            var row = await RowAsync(tx, id);
            if (row.Version != version) throw CommonErrors.Changed.With(("version", row.Version));
            var old = plan.Find(id)!;
            var validation = new Validation();
            var name = input.Name.HasValue ? validation.Required("name", input.Name.Value, MaxName) : row.Name;
            var description = input.Description.HasValue ? validation.Text("description", input.Description.Value, 500, multiline: true) : row.Description;
            IReadOnlyList<WorkflowStep> steps = old.Steps;
            IReadOnlyList<WorkflowTransition> transitions = old.Transitions;
            var rebuilt = input.Steps.HasValue || input.Transitions.HasValue;
            var named = new Dictionary<string, string>(StringComparer.Ordinal);
            if (rebuilt)
            {
                (steps, transitions) = await CheckAsync(tx, validation, input.Steps.HasValue ? input.Steps.Value : old.Steps, input.Transitions.HasValue ? input.Transitions.Value : old.Transitions, old, named);
            }
            validation.ThrowIfInvalid();
            if (name != row.Name && await IsTakenAsync(tx, name, id)) throw CommonErrors.NameTaken.ForField("name");
            var changes = new AuditChanges().Add("name", row.Name, name).Add("description", row.Description, description).Add("steps", Describe(old.Steps), Describe(steps)).Add("transitions", await DescribeAsync(tx, old.Steps, old.Transitions), await DescribeAsync(tx, steps, transitions));
            var same = SetzereiJson.Write(old.Steps) == SetzereiJson.Write(steps) && SetzereiJson.Write(old.Transitions) == SetzereiJson.Write(transitions);
            if (!changes.Any && same) return await ReadAsync(tx, access, id);

            await tx.ExecuteOneAsync("UPDATE approval_workflows SET name = @name, name_key = @key, text_key = @text, description = @description, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @id",
                new { id, name, key = NameKey.Of(name), text = name == row.Name ? row.TextKey : null, description, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            var moved = 0;
            if (rebuilt && !same) (moved, dropped) = await RebuildAsync(tx, access, old, new Workflow(id, name, name == row.Name ? row.TextKey : null, row.Version + 1, steps, transitions), input.Replacements ?? new Dictionary<string, string>(), named);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("approval", "approval.workflowUpdated") { Target = new AuditTarget("workflow", id, name), Changes = changes.Items, Details = moved > 0 || dropped.Count > 0 ? new { files = moved, canceled = dropped.Count } : null });
            Announce(tx, id);
            return await ReadAsync(tx, access, id);
        }, ct);
        await notifier.SendAsync(dropped);
        return updated;
    }

    /// <summary>Löscht einen Ablauf, den nichts mehr benutzt.</summary>
    public Task DeleteAsync(IAccess access, string id, int? version, CancellationToken ct = default)
    {
        access.Require(Permissions.ApprovalManage);
        return db.WriteAsync(async tx =>
        {
            var plan = await store.BeginAsync(tx);
            var row = await RowAsync(tx, id);
            if (version is not null && row.Version != version) throw CommonErrors.Changed.With(("version", row.Version));
            if (row.BuiltIn is not null) throw ApprovalErrors.BuiltInWorkflow.With(("name", ApprovalGate.NameText(row.Name, row.TextKey)));
            var folders = plan.Places.Where(p => p.Value == id).Select(p => p.Key).ToList();
            var files = await tx.ScalarAsync<int>("SELECT COUNT(DISTINCT file_id) FROM approval_states WHERE workflow_id = @id", new { id });
            if (folders.Count > 0 || files > 0)
            {
                var tree = await store.TreeAsync(tx);
                var names = folders.Where(f => access.HasFolder(f.Length == 0 ? null : f, FolderRight.See)).Take(MaxNamed).Select(f => f.Length == 0 ? "/" : tree.PathOf(f));
                throw ApprovalErrors.WorkflowInUse.With(("name", row.Name), ("folders", folders.Count), ("names", string.Join(", ", names)), ("files", files));
            }
            await tx.ExecuteOneAsync("DELETE FROM approval_workflows WHERE id = @id", new { id });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("approval", "approval.workflowDeleted") { Target = new AuditTarget("workflow", id, row.Name) });
            Announce(tx, id);
        }, ct);
    }

    /// <summary>Schreibt Schritte und Übergänge eines Ablaufs neu; ihre Kennungen bleiben.</summary>
    internal static async Task WriteAsync(DbTx tx, string workflowId, IReadOnlyList<WorkflowStep> steps, IReadOnlyList<WorkflowTransition> transitions)
    {
        await tx.ExecuteAsync("DELETE FROM approval_transitions WHERE workflow_id = @workflowId", new { workflowId });
        await tx.ExecuteAsync("DELETE FROM approval_steps WHERE workflow_id = @workflowId", new { workflowId });
        foreach (var (step, position) in steps.Select((s, i) => (s, i)))
        {
            await tx.ExecuteAsync(
                """
                INSERT INTO approval_steps (id, workflow_id, position, name, text_key, status, initial, signature, meaning, notify, recipients, recipients_open)
                VALUES (@Id, @workflowId, @position, @Name, @NameKey, @status, @initial, @signature, @Meaning, @notify, @recipients, @open)
                """,
                new
                {
                    step.Id, workflowId, position, step.Name, step.NameKey, status = EnumText.Of(step.Status), initial = step.Initial ? 1 : 0, signature = step.Signature ? 1 : 0, step.Meaning, notify = EnumText.Of(step.Notify),
                    recipients = SetzereiJson.Write(step.Recipients), open = step.RecipientsOpen ? 1 : 0,
                });
        }
        foreach (var (transition, position) in transitions.Select((t, i) => (t, i)))
        {
            await tx.ExecuteAsync(
                """
                INSERT INTO approval_transitions (id, workflow_id, position, from_id, to_id, name, text_key, role_ids, timed, other_person, comment_required)
                VALUES (@Id, @workflowId, @position, @From, @To, @Name, @NameKey, @roles, @timed, @rule, @comment)
                """,
                new
                {
                    transition.Id, workflowId, position, transition.From, transition.To, transition.Name, transition.NameKey, roles = JsonList.Of(transition.RoleIds), timed = transition.Timed ? 1 : 0, rule = EnumText.Of(transition.OtherPerson),
                    comment = transition.CommentRequired ? 1 : 0,
                });
        }
    }

    private async Task<WorkflowItem> InsertAsync(DbTx tx, IAccess access, string name, string? description, IReadOnlyList<WorkflowStep> steps, IReadOnlyList<WorkflowTransition> transitions, string? source)
    {
        if (await IsTakenAsync(tx, name, "")) throw CommonErrors.NameTaken.ForField("name");
        var id = Ids.New();
        await tx.ExecuteAsync("INSERT INTO approval_workflows (id, name, name_key, description, created_at, created_by, updated_at, updated_by, version) VALUES (@id, @name, @key, @description, @now, @by, @now, @by, 1)",
            new { id, name, key = NameKey.Of(name), description, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
        await WriteAsync(tx, id, steps, transitions);
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("approval", "approval.workflowCreated")
        {
            Target = new AuditTarget("workflow", id, name), Details = new { source, steps = Describe(steps), transitions = await DescribeAsync(tx, steps, transitions) },
        });
        Announce(tx, id);
        return await ReadAsync(tx, access, id);
    }

    /// <summary>
    /// Stellt laufende Freigaben um. Der Aufrufer hat die Änderung mit <see cref="WorkflowStore.BeginAsync"/> begonnen: Bis zu ihrem Ende bringt
    /// niemand eine Fassung in einen anderen Schritt, und was vorher begonnen wurde, ist schon zu sehen. Die Zeilen der Dateien braucht es
    /// dafür nicht zu sperren.
    /// </summary>
    private async Task<(int Moved, IReadOnlyList<PlanDropped> Dropped)> RebuildAsync(DbTx tx, IAccess access, Workflow old, Workflow next, IReadOnlyDictionary<string, string> replacements, IReadOnlyDictionary<string, string> named)
    {
        var used = await tx.QueryAsync<UsedRow>(
            "SELECT s.step_id, s.revision_id, f.id AS file_id, f.name, f.folder_id FROM approval_states s JOIN library_files f ON f.id = s.file_id WHERE s.workflow_id = @Id ORDER BY f.name_key", new { old.Id });
        var moves = new Dictionary<string, WorkflowStep>(StringComparer.Ordinal);
        foreach (var group in used.GroupBy(u => u.StepId))
        {
            var before = old.Step(group.Key)!;
            var after = next.Step(group.Key);
            if (after is null && replacements.TryGetValue(group.Key, out var wanted)) after = next.Step(named.GetValueOrDefault(wanted, wanted));
            // Freigegebenes bleibt freigegeben, anderes darf ein Umbau nicht druckbar machen.
            if (after is null || (after.Status == ApprovalStatus.Published) != (before.Status == ApprovalStatus.Published))
            {
                var visible = group.Where(u => access.HasFolder(u.FolderId, FolderRight.ReadDrafts)).Take(MaxNamed).Select(u => u.Name).ToList();
                var count = group.Select(u => u.FileId).Distinct().Count();
                throw ApprovalErrors.StepInUse.With(("step", ApprovalGate.StepText(before)), ("stepId", before.Id), ("count", count), ("names", string.Join(", ", visible) + (count > visible.Count ? " …" : "")));
            }
            if (after.Id != group.Key) moves[group.Key] = after;
        }
        await WriteAsync(tx, old.Id, next.Steps, next.Transitions);
        var dropped = new List<PlanDropped>();
        var tree = await store.TreeAsync(tx);
        foreach (var row in used)
        {
            var step = moves.GetValueOrDefault(row.StepId);
            if (step is not null) await tx.ExecuteOneAsync("UPDATE approval_states SET step_id = @Id WHERE revision_id = @RevisionId", new { step.Id, row.RevisionId });
            if (step is null && (await ApprovalEngine.SchedulesAsync(tx, row.RevisionId)).Count == 0) continue;
            var revision = await ApprovalEngine.RevisionAsync(tx, row.RevisionId);
            if (step is not null) await engine.RecordAsync(tx, access.Actor, revision, ApprovalEventKind.Moved, next, old.Step(row.StepId), step);
            var file = (await tx.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @FileId", new { row.FileId }))!;
            var state = (await ApprovalEngine.StateAsync(tx, row.RevisionId))!;
            dropped.AddRange((await engine.ReviewSchedulesAsync(tx, access.Actor, next, file, state, revision)).Select(p => new PlanDropped(file, tree.PathOf(file.FolderId, file.Name), revision.Number, state, next, p, access.Actor.ToRef())));
        }
        return (used.Count(u => moves.ContainsKey(u.StepId)), dropped);
    }

    /// <summary>Prüft Schritte und Übergänge und vergibt endgültige Kennungen; <paramref name="named"/> merkt sich, welche neue zu welcher vorläufigen gehört.</summary>
    private static async Task<(IReadOnlyList<WorkflowStep> Steps, IReadOnlyList<WorkflowTransition> Transitions)> CheckAsync(
        DbTx tx, Validation validation, IReadOnlyList<WorkflowStep>? steps, IReadOnlyList<WorkflowTransition>? transitions, Workflow? old, Dictionary<string, string>? named = null)
    {
        (steps, transitions, named) = (steps ?? [], transitions ?? [], named ?? new Dictionary<string, string>(StringComparer.Ordinal));
        if (steps.Count > MaxSteps) validation.Add("steps", "common.tooMany", ("max", MaxSteps));
        if (transitions.Count > MaxTransitions) validation.Add("transitions", "common.tooMany", ("max", MaxTransitions));
        if (!validation.Ok && (steps.Count > MaxSteps || transitions.Count > MaxTransitions)) return ([], []);

        var checkedSteps = new List<WorkflowStep>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var field = $"steps.{i}";
            var id = old?.Step(step.Id) is null ? Ids.New() : step.Id;
            if (string.IsNullOrEmpty(step.Id) || !named.TryAdd(step.Id, id)) validation.Add(field, "approval.check.stepId");
            var (name, key) = Name(validation, $"{field}.name", step.Name, step.NameKey);
            if (name.Length > 0 && !names.Add(NameKey.Of(name))) validation.Add($"{field}.name", "approval.check.stepName");
            if (!Enum.IsDefined(step.Status) || !Enum.IsDefined(step.Notify)) throw CommonErrors.BadRequest.With(("name", field));
            if (step.Initial && step.Status != ApprovalStatus.InWork) validation.Add($"{field}.status", "approval.check.initialStatus");
            if (step.Initial && step.Signature) validation.Add($"{field}.signature", "approval.check.initialSignature");
            var recipients = Recipients(validation, $"{field}.recipients", step.Recipients);
            if (step.Notify == StepNotification.List && recipients.Count == 0 && !step.RecipientsOpen) validation.Add($"{field}.recipients", "approval.check.recipients");
            checkedSteps.Add(step with { Id = id, Name = name, NameKey = key, Meaning = validation.Text($"{field}.meaning", step.Meaning, 500, multiline: true), Recipients = step.Notify == StepNotification.List ? recipients : [] });
        }
        if (checkedSteps.Count(s => s.Initial) != 1) validation.Add("steps", "approval.check.initial");
        if (checkedSteps.All(s => s.Status != ApprovalStatus.Published)) validation.Add("steps", "approval.check.published");

        var roles = (await tx.QueryAsync<string>("SELECT id FROM security_roles")).ToHashSet(StringComparer.Ordinal);
        var known = old?.Transitions.SelectMany(t => t.RoleIds).ToHashSet(StringComparer.Ordinal) ?? [];
        var checkedTransitions = new List<WorkflowTransition>();
        var ends = new HashSet<(string, string)>();
        for (var i = 0; i < transitions.Count; i++)
        {
            var transition = transitions[i];
            var field = $"transitions.{i}";
            if (!Enum.IsDefined(transition.OtherPerson)) throw CommonErrors.BadRequest.With(("name", field));
            var (from, to) = (named.GetValueOrDefault(transition.From ?? ""), named.GetValueOrDefault(transition.To ?? ""));
            if (from is null || to is null) validation.Add($"{field}.{(from is null ? "from" : "to")}", "approval.check.transitionStep");
            else if (from == to) validation.Add($"{field}.to", "approval.check.transitionSelf");
            else if (!ends.Add((from, to))) validation.Add($"{field}.to", "approval.check.transitionTwice");
            var (name, key) = Name(validation, $"{field}.name", transition.Name, transition.NameKey);
            // Eine inzwischen gelöschte Rolle fällt heraus; eine nie bekannte ist ein Fehler des Aufrufers.
            var chosen = (transition.RoleIds ?? []).Distinct().ToList();
            if (chosen.Any(r => !roles.Contains(r) && !known.Contains(r))) validation.Add($"{field}.roleIds", "approval.check.roleUnknown");
            chosen.RemoveAll(r => !roles.Contains(r));
            if (chosen.Count == 0) validation.Add($"{field}.roleIds", "approval.check.roles");
            var same = from is null || to is null ? null : old?.Transitions.FirstOrDefault(t => t.From == from && t.To == to);
            checkedTransitions.Add(transition with { Id = same?.Id ?? Ids.New(), From = from ?? "", To = to ?? "", Name = name, NameKey = key, RoleIds = chosen });
        }
        if (validation.Ok) Reach(validation, checkedSteps, checkedTransitions);
        return (checkedSteps, checkedTransitions);
    }

    /// <summary>Vom Anfang aus muss jeder Schritt erreichbar sein, und aus einem gesperrten Schritt muss es weitergehen.</summary>
    private static void Reach(Validation validation, List<WorkflowStep> steps, List<WorkflowTransition> transitions)
    {
        var reached = new HashSet<string>(StringComparer.Ordinal) { steps.First(s => s.Initial).Id };
        var open = new Queue<string>(reached);
        while (open.TryDequeue(out var id))
        {
            foreach (var next in transitions.Where(t => t.From == id && reached.Add(t.To))) open.Enqueue(next.To);
        }
        for (var i = 0; i < steps.Count; i++)
        {
            if (!reached.Contains(steps[i].Id)) validation.Add($"steps.{i}", "approval.check.unreachable");
            if (steps[i].Status == ApprovalStatus.Locked && transitions.All(t => t.From != steps[i].Id)) validation.Add($"steps.{i}", "approval.check.deadEnd");
        }
    }

    /// <summary>Ein mitgelieferter Name behält seinen Schlüssel, solange ihn niemand ändert.</summary>
    private static (string Name, string? Key) Name(Validation validation, string field, string? name, string? key) =>
        key is not null && BuiltInWorkflows.Names.TryGetValue(key, out var original) ? (original, key) : (validation.Required(field, name, MaxName), null);

    internal static IReadOnlyList<MailRecipient> Recipients(Validation validation, string field, IReadOnlyList<MailRecipient>? recipients)
    {
        var list = new List<MailRecipient>();
        foreach (var (recipient, i) in (recipients ?? []).Take(51).Select((r, i) => (r, i)))
        {
            var given = new[] { recipient.UserId, recipient.GroupId, recipient.RoleId, recipient.Address }.Count(v => !string.IsNullOrWhiteSpace(v));
            if (given != 1) validation.Add($"{field}.{i}", "common.required");
            else if (!string.IsNullOrWhiteSpace(recipient.Address)) list.Add(new MailRecipient { Address = validation.Email($"{field}.{i}", recipient.Address) });
            else if (!Ids.IsValid(recipient.UserId ?? recipient.GroupId ?? recipient.RoleId)) validation.Add($"{field}.{i}", "common.required");
            else list.Add(recipient);
        }
        if (list.Count > 50) validation.Add(field, "common.tooMany", ("max", 50));
        return [.. list.Distinct()];
    }

    private static async Task<bool> IsTakenAsync(DbSession session, string name, string exceptId) =>
        await session.ScalarAsync<long>("SELECT COUNT(*) FROM approval_workflows WHERE name_key = @key AND id <> @exceptId", new { key = NameKey.Of(name), exceptId }) > 0;

    private static async Task<WorkflowRow> RowAsync(DbSession session, string id) => await session.FirstAsync<WorkflowRow>("SELECT * FROM approval_workflows WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();

    private static IReadOnlyList<string> Describe(IReadOnlyList<WorkflowStep> steps) =>
        [.. steps.Select(s => $"{s.Name} [{EnumText.Of(s.Status)}{(s.Initial ? ", initial" : "")}{(s.Signature ? ", signature" : "")}, mail: {EnumText.Of(s.Notify)}]")];

    private static async Task<IReadOnlyList<string>> DescribeAsync(DbSession session, IReadOnlyList<WorkflowStep> steps, IReadOnlyList<WorkflowTransition> transitions)
    {
        var names = steps.ToDictionary(s => s.Id, s => s.Name, StringComparer.Ordinal);
        var roles = (await session.QueryAsync<NamedRef>("SELECT id, name FROM security_roles")).ToDictionary(r => r.Id, r => r.Name, StringComparer.Ordinal);
        return [.. transitions.Select(t =>
            $"{names[t.From]} → {names[t.To]} [{string.Join(", ", t.RoleIds.Select(r => roles.GetValueOrDefault(r, "?")))}{(t.Timed ? ", timed" : "")}{(t.OtherPerson == OtherPersonRule.None ? "" : ", other person: " + EnumText.Of(t.OtherPerson))}{(t.CommentRequired ? ", comment" : "")}]")];
    }

    private void Announce(DbTx tx, string id) => events.PublishAfter(tx, ApprovalEngine.Topic, new { type = "workflow", id });

    private async Task<WorkflowItem> ReadAsync(DbSession session, IAccess access, string id) => (await MapAsync(session, access, [await RowAsync(session, id)]))[0];

    private async Task<IReadOnlyList<WorkflowItem>> MapAsync(DbSession session, IAccess access, IReadOnlyList<WorkflowRow> rows)
    {
        if (rows.Count == 0) return [];
        var plan = await store.PlanAsync(session);
        var tree = await store.TreeAsync(session);
        var counts = (await session.QueryAsync<CountRow>(
            "SELECT s.workflow_id, s.step_id, COUNT(DISTINCT s.file_id) AS count FROM approval_states s JOIN library_files f ON f.id = s.file_id WHERE s.workflow_id {IN ids} GROUP BY s.workflow_id, s.step_id", new { ids = JsonList.Of(rows.Select(r => r.Id)) }))
            .ToLookup(c => c.WorkflowId);
        var names = await RecipientNamesAsync(session, [.. rows.SelectMany(row => plan.Find(row.Id)!.Steps).SelectMany(s => s.Recipients)]);
        return [.. rows.Select(row =>
        {
            var workflow = plan.Find(row.Id)!;
            var places = plan.Places.Where(p => p.Value == row.Id).Select(p => p.Key.Length == 0 ? null : p.Key).Where(p => p is null || tree.Find(p)?.TrashId is null).ToList();
            return new WorkflowItem
            {
                Id = row.Id, Name = row.Name, NameKey = row.TextKey, Description = row.Description, BuiltIn = row.BuiltIn is not null, Steps = workflow.Steps, Transitions = workflow.Transitions, FolderCount = places.Count,
                Folders = [.. places.Where(p => access.HasFolder(p, FolderRight.See)).Select(p => new WorkflowFolder(p, tree.PathOf(p))).OrderBy(p => p.Path, StringComparer.OrdinalIgnoreCase).Take(50)],
                FileCounts = counts[row.Id].ToDictionary(c => c.StepId, c => c.Count, StringComparer.Ordinal),
                RecipientNames = workflow.Steps.SelectMany(s => s.Recipients).Select(r => r.UserId ?? r.GroupId ?? r.RoleId).OfType<string>().Distinct().Where(names.ContainsKey).ToDictionary(id => id, id => names[id], StringComparer.Ordinal),
                CreatedAt = row.CreatedAt, CreatedBy = PrincipalRef.FromColumn(row.CreatedBy), UpdatedAt = row.UpdatedAt, UpdatedBy = PrincipalRef.FromColumn(row.UpdatedBy), Version = row.Version,
            };
        })];
    }

    private static async Task<Dictionary<string, string>> RecipientNamesAsync(DbSession session, IReadOnlyList<MailRecipient> recipients)
    {
        var ids = recipients.Select(r => r.UserId ?? r.GroupId ?? r.RoleId).OfType<string>().Distinct().ToList();
        if (ids.Count == 0) return [];
        var some = new { ids = JsonList.Of(ids) };
        var people = await session.QueryAsync<NamedRef>("SELECT id, display_name AS name FROM security_users WHERE id {IN ids} UNION ALL SELECT id, name FROM security_groups WHERE id {IN ids}", some);
        var roles = await session.QueryAsync<RoleRow>("SELECT id, name, built_in, name_customized, status FROM security_roles WHERE id {IN ids}", some);
        return people.Concat(roles.Select(r => new NamedRef(r.Id, RoleNames.KeyOf(r.BuiltIn, r.NameCustomized) ?? r.Name))).ToDictionary(r => r.Id, r => r.Name, StringComparer.Ordinal);
    }

    private sealed class RoleRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? BuiltIn { get; set; }
        public bool NameCustomized { get; set; }
        public string Status { get; set; } = "";
        public int Members { get; set; }
    }

    private sealed class UsedRow
    {
        public string StepId { get; set; } = "";
        public string RevisionId { get; set; } = "";
        public string FileId { get; set; } = "";
        public string Name { get; set; } = "";
        public string? FolderId { get; set; }
    }

    private sealed class CountRow
    {
        public string WorkflowId { get; set; } = "";
        public string StepId { get; set; } = "";
        public int Count { get; set; }
    }
}
