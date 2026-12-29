// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Approval;

/// <summary>Freigabe gegenüber Ablage und Druck.</summary>
internal sealed class ApprovalGate(WorkflowStore store, ApprovalEngine engine, ApprovalAssigner assigner, ISettings settings, IAuditLog audit, Clock clock) : IApprovalGate
{
    /// <inheritdoc/>
    public async Task<string?> WorkflowOfAsync(DbSession session, string? folderId) => (await store.EffectiveAsync(session, folderId))?.Id;

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, string>> WorkflowsAsync(DbSession session, IReadOnlyCollection<string> folderIds)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        if (folderIds.Count == 0 || !await store.EnabledAsync(session)) return found;
        var plan = await store.PlanAsync(session);
        if (plan.Places.Count == 0) return found;
        var tree = await store.TreeAsync(session);
        foreach (var id in folderIds)
        {
            if (plan.Of(tree, id) is { } workflow) found[id] = workflow.Id;
        }
        return found;
    }

    /// <inheritdoc/>
    public async Task<ApprovalState?> RevisionCreatedAsync(DbTx tx, IAccess access, RevisionRef revision)
    {
        var plan = await store.PlanAsync(tx);
        var file = (await tx.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @FileId", new { revision.FileId }))!;
        var workflow = await store.EffectiveAsync(tx, revision.FolderId);
        // Der neue Entwurf ersetzt den alten samt allem, was für ihn vorgemerkt war. Die freigegebene Fassung bleibt, bis er sie ablöst.
        foreach (var old in await tx.QueryAsync<StateRow>("SELECT * FROM approval_states WHERE file_id = @FileId", new { revision.FileId }))
        {
            if (workflow is null || old.RevisionId != file.PublishedId) await engine.EndAsync(tx, access.Actor, plan, file, old, ApprovalEventKind.Superseded);
        }
        return workflow is null ? null : await engine.StartAsync(tx, access.Actor, file, await ApprovalEngine.RevisionAsync(tx, revision.RevisionId), workflow, ApprovalEventKind.Started);
    }

    /// <inheritdoc/>
    public async Task RequireEditableAsync(DbSession session, IAccess access, RevisionRef latest)
    {
        if (session is DbTx tx) await WorkflowStore.HoldAsync(tx); // sonst könnte ein Umbau des Ablaufs dazwischenkommen
        if (await ApprovalEngine.StateAsync(session, latest.RevisionId) is not { } state) return;
        if ((await store.PlanAsync(session)).Find(state.WorkflowId)?.Step(state.StepId) is { Status: ApprovalStatus.Locked } step) throw ApprovalErrors.InReview.With(("step", StepText(step)));
    }

    /// <inheritdoc/>
    public async Task RequirePrintableAsync(DbSession session, IAccess access, RevisionRef revision)
    {
        if (await ProblemAsync(session, revision) is not { } problem) return;
        var draft = (await settings.GetAsync<ApprovalSettings>(session)).DraftPrints && access.HasFolder(revision.FolderId, FolderRight.ReadDrafts)
            && await session.ScalarAsync<string>("SELECT latest_id FROM library_files WHERE id = @FileId", new { revision.FileId }) == revision.RevisionId;
        if (!draft) throw problem;
    }

    /// <inheritdoc/>
    public async Task<ErrorInfo?> WithdrawnAsync(DbSession session, RevisionRef revision, bool acceptedAsPublished) => acceptedAsPublished ? (await ProblemAsync(session, revision))?.ToInfo() : null;

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, ApprovalState>> StatesAsync(DbSession session, IReadOnlyCollection<string> revisionIds)
    {
        var states = new Dictionary<string, ApprovalState>(StringComparer.Ordinal);
        if (revisionIds.Count == 0) return states;
        var rows = await session.QueryAsync<StateRow>("SELECT * FROM approval_states WHERE revision_id {IN ids}", new { ids = JsonList.Of(revisionIds) });
        if (rows.Count == 0) return states;
        var plan = await store.PlanAsync(session);
        var due = (await session.QueryAsync<DueRow>("SELECT revision_id, MIN(due_at) AS due_at FROM approval_schedules WHERE revision_id {IN ids} GROUP BY revision_id", new { ids = JsonList.Of(rows.Select(r => r.RevisionId)) }))
            .ToDictionary(d => d.RevisionId, d => d.DueAt, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (plan.Find(row.WorkflowId)?.Step(row.StepId) is { } step)
                states[row.RevisionId] = new ApprovalState(row.WorkflowId, step.Id, step.Name, step.Status, row.Since) { StepNameKey = step.NameKey, DueAt = due.TryGetValue(row.RevisionId, out var at) ? at : null };
        }
        return states;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> FilesMovedAsync(DbTx tx, IAccess access, IReadOnlyCollection<string> fileIds, string? targetFolderId)
    {
        if (fileIds.Count == 0) return [];
        var plan = await store.PlanAsync(tx);
        var enabled = await store.EnabledAsync(tx);
        var tree = await store.TreeAsync(tx);
        var assigned = plan.Of(tree, targetFolderId);
        var target = enabled ? assigned : null;
        var changed = new List<string>();
        foreach (var file in await tx.QueryAsync<FileRow>("SELECT * FROM library_files WHERE id {IN ids} ORDER BY name_key, id", new { ids = JsonList.Of(fileIds) }))
        {
            var states = (await tx.QueryAsync<StateRow>("SELECT * FROM approval_states WHERE file_id = @Id", new { file.Id })).ToDictionary(s => s.RevisionId, StringComparer.Ordinal);
            var stays = assigned is not null && states.Values.All(s => s.WorkflowId == assigned.Id);
            // Bei ausgeschalteten Freigaben behält Angefangenes seinen Ablauf, solange am Ziel derselbe eingetragen ist.
            if (!enabled && (states.Count == 0 || stays)) continue;
            var draft = file.LatestId != file.PublishedId;
            if (draft && target is null && (states.ContainsKey(file.LatestId) || (enabled && plan.Of(tree, file.FolderId) is not null)) && !access.HasFolder(file.FolderId, FolderRight.Manage))
                throw ApprovalErrors.LeaveForbidden.With(("name", file.Name));
            if (target is not null && file.PublishedId is { } published && states.GetValueOrDefault(published)?.WorkflowId != target.Id && !access.HasFolder(targetFolderId, FolderRight.Manage))
                throw ApprovalErrors.EnterForbidden.With(("name", file.Name), ("workflow", NameText(target.Name, target.NameKey)));
            if (!await assigner.ApplyAsync(tx, access.Actor, plan, file, target, ExistingFiles.Keep)) continue;
            changed.Add(file.Id);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("approval", "approval.fileMoved")
            {
                Target = new AuditTarget("file", file.Id, file.Name), Details = new { workflow = target?.Name, published = file.PublishedId is not null, draft },
            });
        }
        return changed;
    }

    /// <inheritdoc/>
    public async Task FolderMovedAsync(DbTx tx, IAccess access, string folderId, string? targetFolderId)
    {
        var plan = await store.PlanAsync(tx);
        if (plan.Places.Count == 0 || access.HasFolder(targetFolderId, FolderRight.Manage)) return;
        var tree = await store.TreeAsync(tx);
        // Auch bei ausgeschalteten Freigaben: Die Einstellung bliebe und gälte, sobald sie wieder an sind.
        if (tree.Find(folderId) is not { } folder || folder.ParentId == targetFolderId || plan.Of(tree, targetFolderId) is not { } target) return;
        foreach (var node in tree.Down(folderId))
        {
            if (plan.Places.TryGetValue(node.Id, out var own) && own != target.Id)
                throw ApprovalErrors.SettingForbidden.With(("name", access.HasFolder(node.Id, FolderRight.See) ? node.Name : folder.Name), ("workflow", NameText(target.Name, target.NameKey)));
        }
    }

    /// <inheritdoc/>
    public async Task FoldersCopiedAsync(DbTx tx, IAccess access, IReadOnlyDictionary<string, string> copies, string? targetFolderId)
    {
        var plan = await store.PlanAsync(tx);
        var own = copies.Where(c => plan.Places.ContainsKey(c.Key)).ToList();
        if (own.Count == 0) return;
        plan = await store.BeginAsync(tx);
        var tree = await store.TreeAsync(tx);
        var target = plan.Of(tree, targetFolderId);
        var free = target is null || access.HasFolder(targetFolderId, FolderRight.Manage);
        foreach (var (source, copy) in own)
        {
            if (!plan.Places.TryGetValue(source, out var workflow) || (!free && workflow != target!.Id)) continue;
            await tx.ExecuteAsync("INSERT INTO approval_folders (place, folder_id, workflow_id, updated_at, updated_by) VALUES (@copy, @copy, @workflow, @now, @by)",
                new { copy, workflow, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("approval", "approval.folderSet")
            {
                Target = new AuditTarget("folder", copy, tree.Find(copy)?.Name),
                Changes = new AuditChanges().Add("workflow", null, FolderWorkflowService.Describe(plan, true, workflow)).Items, Details = new { path = tree.PathOf(copy), copiedFrom = tree.PathOf(source) },
            });
        }
    }

    /// <inheritdoc/>
    public async Task RequireCopyableAsync(DbSession session, IAccess access, RevisionRef revision, string? targetFolderId)
    {
        if (access.HasFolder(revision.FolderId, FolderRight.Manage) || await store.EffectiveAsync(session, targetFolderId) is not null) return;
        var file = await session.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @FileId", new { revision.FileId }) ?? throw CommonErrors.NotFound.Error();
        if (file.PublishedId == revision.RevisionId) return;
        if (await ApprovalEngine.StateAsync(session, revision.RevisionId) is not null || await store.EffectiveAsync(session, file.FolderId) is not null) throw ApprovalErrors.CopyForbidden.With(("name", file.Name));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, ApprovedFile>?> ApprovedFilesAsync(DbSession session, string revisionId)
    {
        if ((await ApprovalEngine.StateAsync(session, revisionId))?.FilesAt is null) return null;
        return (await ApprovedFiles.RowsAsync(session, revisionId)).ToDictionary(f => f.Path, f => new ApprovedFile(f.FileId, f.Name, f.ContentSha256, f.Size), StringComparer.Ordinal);
    }

    /// <inheritdoc/>
    public async Task FilesPurgedAsync(DbTx tx, IReadOnlyCollection<string> fileIds)
    {
        await WorkflowStore.HoldAsync(tx);
        var args = new { ids = JsonList.Of(fileIds) };
        await tx.ExecuteAsync("DELETE FROM approval_states WHERE file_id {IN ids}", args);
        await tx.ExecuteAsync("DELETE FROM approval_events WHERE file_id {IN ids}", args);
    }

    /// <inheritdoc/>
    public async Task RevisionsPurgedAsync(DbTx tx, IReadOnlyCollection<string> revisionIds)
    {
        await WorkflowStore.HoldAsync(tx);
        var args = new { ids = JsonList.Of(revisionIds) };
        await tx.ExecuteAsync("DELETE FROM approval_states WHERE revision_id {IN ids}", args);
        await tx.ExecuteAsync("DELETE FROM approval_events WHERE revision_id {IN ids}", args);
    }

    /// <inheritdoc/>
    public async Task<bool> IsUntouchedAsync(DbSession session, string revisionId)
    {
        var args = new { revisionId, started = EnumText.Of(ApprovalEventKind.Started) };
        return await session.ScalarAsync<long>(
            """
            SELECT (SELECT COUNT(*) FROM approval_events WHERE revision_id = @revisionId AND kind <> @started) + (SELECT COUNT(*) FROM approval_schedules WHERE revision_id = @revisionId)
            """, args) == 0;
    }

    /// <summary>Name eines Schritts für Fehlermeldungen; mitgelieferte in der Sprache des Lesers.</summary>
    public static object StepText(WorkflowStep step) => NameText(step.Name, step.NameKey);

    public static object NameText(string name, string? key) => key is null ? name : new LocalizedText(key);

    /// <summary>Warum eine Revision nicht als freigegeben gilt; <c>null</c>, wenn sie es ist oder nichts freigegeben werden muss.</summary>
    private async Task<ApiException?> ProblemAsync(DbSession session, RevisionRef revision)
    {
        var row = await session.FirstAsync<ReleaseRow>(
            """
            SELECT f.name, f.published_id, r.published_at, s.step_id, s.workflow_id
            FROM library_files f JOIN library_revisions r ON r.id = @RevisionId AND r.file_id = f.id LEFT JOIN approval_states s ON s.revision_id = r.id WHERE f.id = @FileId
            """, new { revision.FileId, revision.RevisionId });
        if (row is null) return CommonErrors.NotFound.Error();
        if (row.PublishedId == revision.RevisionId)
        {
            // Eine vorgemerkte Rücknahme gilt ab ihrer Minute, auch wenn der Server sie noch nicht ausgeführt hat.
            return row.WorkflowId is not null && await IsOverdueAsync(session, revision.RevisionId, row) ? ApprovalErrors.Withdrawn.With(("name", row.Name)) : null;
        }
        if (row.WorkflowId is null && await store.EffectiveAsync(session, revision.FolderId) is null) return null;
        if (row.PublishedAt is null) return ApprovalErrors.NotReleased.With(("name", row.Name));
        return (row.PublishedId is null ? ApprovalErrors.Withdrawn : ApprovalErrors.Superseded).With(("name", row.Name));
    }

    private async Task<bool> IsOverdueAsync(DbSession session, string revisionId, ReleaseRow row)
    {
        var due = await session.QueryAsync<string>("SELECT transition_id FROM approval_schedules WHERE revision_id = @revisionId AND due_at <= @now", new { revisionId, now = clock.UnixMs });
        if (due.Count == 0 || (await store.PlanAsync(session)).Find(row.WorkflowId) is not { } workflow) return false;
        return workflow.From(row.StepId!).Any(t => due.Contains(t.Id) && workflow.Step(t.To)!.Status != ApprovalStatus.Published);
    }

    private sealed class ReleaseRow
    {
        public string Name { get; set; } = "";
        public string? PublishedId { get; set; }
        public DateTimeOffset? PublishedAt { get; set; }
        public string? StepId { get; set; }
        public string? WorkflowId { get; set; }
    }

    private sealed class DueRow
    {
        public string RevisionId { get; set; } = "";
        public DateTimeOffset DueAt { get; set; }
    }
}
