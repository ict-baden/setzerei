// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Approval;

/// <summary>Welcher Ablauf für welchen Ordner gilt.</summary>
internal sealed class FolderWorkflowService(Db db, WorkflowStore store, ApprovalAssigner assigner, IRevisionPublishing publishing, IAuditLog audit, IEventHub events, Clock clock)
{
    private const int MaxComment = 2000;

    /// <summary>Einstellung eines Ordners und was ohne sie gälte; <c>null</c> ist die Ablage selbst.</summary>
    public Task<FolderWorkflow> GetAsync(IAccess access, string? folderId, CancellationToken ct = default) => db.ReadAsync(r => ReadAsync(r, access, folderId), ct);

    /// <summary>Folgen einer anderen Einstellung, ohne sie zu treffen.</summary>
    public Task<FolderWorkflowImpact> ImpactAsync(IAccess access, string? folderId, FolderWorkflowInput input, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var tree = await store.TreeAsync(r);
        RequireManage(access, tree, folderId);
        var plan = await store.PlanAsync(r);
        Check(plan, input);
        var moving = await store.EnabledAsync(r) ? Moving(plan, After(plan, folderId, input), tree, folderId) : [];
        if (moving.Count == 0) return new FolderWorkflowImpact(0, 0, 0, 0);
        var (where, args) = Inside(moving.Keys);
        var counts = await r.FirstAsync<CountRow>(
            $"SELECT COUNT(*) AS files, COALESCE(SUM(CASE WHEN f.published_id IS NOT NULL THEN 1 ELSE 0 END), 0) AS released, COALESCE(SUM(CASE WHEN f.published_id = f.latest_id THEN 0 ELSE 1 END), 0) AS drafts FROM library_files f WHERE f.trash_id IS NULL AND {where}", args);
        return new FolderWorkflowImpact(moving.Keys.Count(k => k.Length > 0 && tree.Find(k)?.TrashId is null), counts!.Files, counts.Released, counts.Drafts);
    }, ct);

    /// <summary>
    /// Trifft die Einstellung und stellt vorhandene Dateien um, auch die im Papierkorb. Entfällt der Ablauf, werden offene Entwürfe
    /// veröffentlicht: Ohne Ablauf gilt immer die neueste Fassung.
    /// </summary>
    public async Task<FolderWorkflow> SetAsync(IAccess access, string? folderId, FolderWorkflowInput input, CancellationToken ct = default)
    {
        var validation = new Validation();
        var comment = validation.Text("comment", input.Comment, MaxComment, multiline: true);
        validation.ThrowIfInvalid();
        return await db.WriteAsync(async tx =>
        {
            var before = await store.BeginAsync(tx);
            var tree = await store.TreeAsync(tx);
            RequireManage(access, tree, folderId);
            Check(before, input);
            var place = folderId ?? "";
            var known = before.Places.TryGetValue(place, out var old);
            var wanted = input.Mode == FolderWorkflowMode.Own ? input.WorkflowId : null;
            if (known == (input.Mode != FolderWorkflowMode.Inherit) && old == wanted) return await ReadAsync(tx, access, folderId);
            await tx.ExecuteAsync("DELETE FROM approval_folders WHERE place = @place", new { place });
            if (input.Mode != FolderWorkflowMode.Inherit)
            {
                await tx.ExecuteAsync("INSERT INTO approval_folders (place, folder_id, workflow_id, updated_at, updated_by) VALUES (@place, @folderId, @wanted, @now, @by)",
                    new { place, folderId, wanted, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            }
            var after = await store.PlanAsync(tx);
            var moving = await store.EnabledAsync(tx) ? Moving(before, after, tree, folderId) : [];
            // Ein Unterordner mit eigenen Rechten gehört vielleicht jemand anderem; über ihn entscheidet niemand nebenbei.
            if (moving.Keys.FirstOrDefault(k => k.Length > 0 && tree.Find(k)?.TrashId is null && !access.HasFolder(k, FolderRight.Manage)) is { } foreign)
                throw CommonErrors.Forbidden.With(("permission", "folder.manage"), ("folder", access.HasFolder(foreign, FolderRight.See) ? tree.PathOf(foreign) : null));
            var changed = moving.Count == 0 ? 0 : await MoveFilesAsync(tx, access.Actor, after, moving, input.Existing);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("approval", "approval.folderSet")
            {
                Target = new AuditTarget("folder", folderId, folderId is null ? null : tree.Find(folderId)!.Name),
                Changes = new AuditChanges().Add("workflow", Describe(before, known, old), Describe(after, input.Mode != FolderWorkflowMode.Inherit, wanted)).Items,
                Details = new { path = tree.PathOf(folderId), existing = moving.Count == 0 ? null : EnumText.Of(input.Existing), files = changed, comment },
            });
            events.PublishAfter(tx, ApprovalEngine.Topic, new { type = "folder", id = folderId });
            events.PublishAfter(tx, "library", new { type = "folder", id = folderId, folderId = tree.Find(folderId)?.ParentId, change = "updated" });
            return await ReadAsync(tx, access, folderId);
        }, ct);
    }

    /// <summary>Stellt Dateien um, für deren Ordner jetzt ein anderer Ablauf gilt; je Ordner der Ablauf danach.</summary>
    public async Task<int> MoveFilesAsync(DbTx tx, Actor actor, WorkflowPlan plan, IReadOnlyDictionary<string, Workflow?> folders, ExistingFiles existing)
    {
        var (where, args) = Inside(folders.Keys);
        await tx.ExecuteAsync($"UPDATE library_files SET version = version WHERE id IN (SELECT f.id FROM library_files f WHERE {where})", args); // sperrt die Zeilen
        var changed = 0;
        foreach (var file in await tx.QueryAsync<FileRow>($"SELECT f.* FROM library_files f WHERE {where}", args))
        {
            var workflow = folders[file.FolderId ?? ""];
            if (!await assigner.ApplyAsync(tx, actor, plan, file, workflow, existing)) continue;
            if (workflow is null && file.PublishedId != file.LatestId) await publishing.PublishAsync(tx, actor, file.LatestId);
            changed++;
        }
        return changed;
    }

    /// <summary>Bringt einzelne Dateien in den Ablauf ihres Ordners; schon Freigegebenes bleibt es.</summary>
    public async Task RepairAsync(DbTx tx, IReadOnlyCollection<string> fileIds)
    {
        var args = new { ids = JsonList.Of(fileIds) };
        var (plan, tree) = (await store.PlanAsync(tx), await store.TreeAsync(tx));
        await tx.ExecuteAsync("UPDATE library_files SET version = version WHERE id {IN ids}", args);
        foreach (var file in await tx.QueryAsync<FileRow>("SELECT * FROM library_files WHERE id {IN ids}", args))
        {
            if (plan.Of(tree, file.FolderId) is { } workflow) await assigner.ApplyAsync(tx, Actor.System(), plan, file, workflow, ExistingFiles.Keep);
        }
    }

    private static Dictionary<string, Workflow?> Moving(WorkflowPlan before, WorkflowPlan after, LibraryTree tree, string? folderId)
    {
        var ids = folderId is null ? tree.Nodes.Select(n => (string?)n.Id).Prepend(null) : tree.Down(folderId).Select(n => (string?)n.Id);
        var moving = new Dictionary<string, Workflow?>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var now = after.Of(tree, id);
            if (before.Of(tree, id)?.Id != now?.Id) moving[id ?? ""] = now;
        }
        return moving;
    }

    private static WorkflowPlan After(WorkflowPlan plan, string? folderId, FolderWorkflowInput input)
    {
        var places = new Dictionary<string, string?>(plan.Places, StringComparer.Ordinal);
        places.Remove(folderId ?? "");
        if (input.Mode != FolderWorkflowMode.Inherit) places[folderId ?? ""] = input.Mode == FolderWorkflowMode.Own ? input.WorkflowId : null;
        return new WorkflowPlan(plan.Workflows, places);
    }

    private static (string Where, object Args) Inside(IEnumerable<string> places)
    {
        var all = places.ToList();
        return ($"(f.folder_id {{IN folders}}{(all.Contains("") ? " OR f.folder_id IS NULL" : "")})", new { folders = JsonList.Of(all.Where(p => p.Length > 0)) });
    }

    private static void Check(WorkflowPlan plan, FolderWorkflowInput input)
    {
        if (!Enum.IsDefined(input.Mode) || !Enum.IsDefined(input.Existing)) throw CommonErrors.BadRequest.With(("name", "mode"));
        if (input.Mode == FolderWorkflowMode.Own && plan.Find(input.WorkflowId) is null) throw CommonErrors.Invalid.ForField("workflowId", "common.required");
    }

    private static void RequireManage(IAccess access, LibraryTree tree, string? folderId)
    {
        if (folderId is not null && tree.Find(folderId) is not { TrashId: null }) throw CommonErrors.NotFound.Error();
        access.RequireFolder(folderId, FolderRight.Manage);
    }

    internal static object? Describe(WorkflowPlan plan, bool own, string? workflowId) => !own ? null : workflowId is null ? new LocalizedText("approval.folder.none") : plan.Find(workflowId)?.Name;

    private async Task<FolderWorkflow> ReadAsync(DbSession session, IAccess access, string? folderId)
    {
        var tree = await store.TreeAsync(session);
        if (folderId is not null && tree.Find(folderId) is not { TrashId: null }) throw CommonErrors.NotFound.Error();
        access.RequireFolder(folderId, FolderRight.See);
        var plan = await store.PlanAsync(session);
        var own = plan.Places.TryGetValue(folderId ?? "", out var chosen);
        var (found, source, inherited) = plan.Source(tree, folderId, skipSelf: true);
        return new FolderWorkflow
        {
            FolderId = folderId, Mode = !own ? FolderWorkflowMode.Inherit : chosen is null ? FolderWorkflowMode.None : FolderWorkflowMode.Own, Workflow = plan.Of(tree, folderId)?.ToName(), Inherited = plan.Find(inherited)?.ToName(),
            InheritedFrom = found && (source is null || access.HasFolder(source, FolderRight.See)) ? new WorkflowFolder(source, tree.PathOf(source)) : null,
            Enabled = await store.EnabledAsync(session), CanChange = access.HasFolder(folderId, FolderRight.Manage),
            Choices = access.HasFolder(folderId, FolderRight.Manage) ? [.. plan.Workflows.Values.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).Select(w => w.ToName())] : [],
        };
    }

    private sealed class CountRow
    {
        public int Files { get; set; }
        public int Released { get; set; }
        public int Drafts { get; set; }
    }
}

/// <summary>
/// Gleicht nach, was ohne Ablauf entstanden ist, während Freigaben ausgeschaltet waren: Was dabei druckbar wurde, gilt als freigegeben, und
/// jeder Entwurf steht wieder in dem Ablauf, der für seinen Ordner gilt.
/// </summary>
internal sealed class ApprovalRepairTask(Db db, WorkflowStore store, FolderWorkflowService folders) : IScheduledTask
{
    public string Name => "approval.repair";

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public async Task RunAsync(CancellationToken ct)
    {
        var missing = await db.ReadAsync(async r =>
        {
            var plan = await store.PlanAsync(r);
            if (plan.Places.Count == 0 || !await store.EnabledAsync(r)) return [];
            var tree = await store.TreeAsync(r);
            var found = new List<string>();
            foreach (var group in tree.Nodes.Select(n => (string?)n.Id).Prepend(null).Select(id => (Id: id, Workflow: plan.Of(tree, id))).Where(x => x.Workflow is not null).GroupBy(x => x.Workflow!.Id))
            {
                var ids = group.Select(x => x.Id).ToList();
                found.AddRange(await r.QueryAsync<string>(
                    $"""
                    SELECT f.id FROM library_files f WHERE (f.folder_id {"{IN folders}"}{(ids.Contains(null) ? " OR f.folder_id IS NULL" : "")})
                      AND (NOT EXISTS (SELECT 1 FROM approval_states s WHERE s.revision_id = f.latest_id AND s.workflow_id = @workflow)
                        OR (f.published_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM approval_states s WHERE s.revision_id = f.published_id AND s.workflow_id = @workflow)))
                    """, new { folders = JsonList.Of(ids.OfType<string>()), workflow = group.Key }));
            }
            return found;
        }, ct);
        foreach (var part in missing.Chunk(200)) await db.WriteAsync(tx => folders.RepairAsync(tx, part), ct);
    }
}
