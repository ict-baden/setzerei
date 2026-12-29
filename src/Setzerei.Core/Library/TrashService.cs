// SPDX-License-Identifier: MIT
using Dapper;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Approval;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Papierkorb: Löschen auf Zeit, Wiederherstellen und endgültiges Löschen.</summary>
internal sealed class TrashService(
    Db db, LibraryTrees trees, FileService files, FolderService folders, TransferService transfers, IRightsMaintenance rights, ISettings settings, IAuditLog audit, IEventHub events, Clock clock, IApprovalGate? gate = null, ILibraryProtection? protection = null)
{
    private static readonly ListDefinition Trash = new ListDefinition("t.*, (CASE WHEN t.folder_id IS NULL AND t.orphaned = 0 THEN 1 WHEN EXISTS (SELECT 1 FROM library_folders o WHERE o.id = t.folder_id AND o.trash_id IS NULL) THEN 1 ELSE 0 END) AS origin", "library_trash t", "t.id")
        .Text("name", "t.name", "t.name_key").Token("kind", "t.kind").Time("deletedAt", "t.deleted_at").Text("path", "t.path", "t.path").Search("t.name", "t.path").DefaultSort("-deletedAt");

    /// <summary>Legt eine Datei in den Papierkorb.</summary>
    public Task DeleteFileAsync(IAccess access, string id, int? version, CancellationToken ct = default) => db.WriteAsync(tx => DeleteFileAsync(tx, access, id, version), ct);

    /// <summary>Darf der Handelnde diese Datei jetzt löschen? Sonst der Grund als Fehler.</summary>
    public async Task RequireDeletableAsync(DbSession session, IAccess access, FileRow file)
    {
        access.RequireFolder(file.FolderId, FolderRight.Delete);
        await transfers.RequireDeletableAsync(session, access, file);
        await files.RequireUnlockedAsync(session, access, file);
    }

    /// <summary>Legt eine Datei innerhalb einer laufenden Transaktion in den Papierkorb.</summary>
    public async Task DeleteFileAsync(DbTx tx, IAccess access, string id, int? version)
    {
        var file = await FileService.LockAsync(tx, id, version);
        FileService.RequireVisible(access, file);
        await RequireDeletableAsync(tx, access, file);
        var tree = await trees.FreshAsync(tx);
        var trashId = await InsertAsync(tx, access, "file", id, file.Name, file.FolderId, tree.PathOf(file.FolderId), 1);
        await tx.ExecuteAsync("DELETE FROM library_checkouts WHERE file_id = @id", new { id });
        await tx.ExecuteOneAsync("UPDATE library_files SET trash_id = @trashId, place = @place, version = version + 1 WHERE id = @id", new { id, trashId, place = LibraryNames.TrashPlace(id) });
        await files.RecordAsync(tx, access, "file.trashed", file, "trashed", new { path = tree.PathOf(file.FolderId, file.Name) });
        LibraryEvents.Trash(events, tx);
    }

    /// <summary>Legt einen Ordner samt Inhalt in den Papierkorb, ganz oder gar nicht.</summary>
    public Task DeleteFolderAsync(IAccess access, string id, int? version, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        var tree = await trees.BeginAsync(tx);
        var folder = tree.Find(id) ?? throw CommonErrors.NotFound.Error();
        access.RequireFolder(id, FolderRight.Delete);
        if (version is not null && folder.Version != version) throw CommonErrors.Changed.With(("version", folder.Version));
        var nodes = tree.Down(id).ToList();
        await transfers.RequireFreeAsync(tx, access, nodes, deleting: true);
        var args = new { ids = JsonList.Of(nodes.Select(n => n.Id)) };
        var count = await tx.ScalarAsync<int>("SELECT COUNT(*) FROM library_files WHERE folder_id {IN ids} AND trash_id IS NULL", args);
        var trashId = await InsertAsync(tx, access, "folder", id, folder.Name, folder.ParentId, tree.PathOf(folder.ParentId), count);
        await tx.ExecuteAsync("DELETE FROM library_checkouts WHERE file_id IN (SELECT id FROM library_files WHERE folder_id {IN ids} AND trash_id IS NULL)", args);
        await tx.ExecuteAsync("UPDATE library_files SET trash_id = @trashId, version = version + 1 WHERE folder_id {IN ids} AND trash_id IS NULL", new { args.ids, trashId });
        await tx.ExecuteAsync("UPDATE library_folders SET trash_id = @trashId, version = version + 1 WHERE id {IN ids}", new { args.ids, trashId });
        await tx.ExecuteOneAsync("UPDATE library_folders SET place = @place WHERE id = @id", new { id, place = LibraryNames.TrashPlace(id) });
        await folders.RecordAsync(tx, access, "folder.trashed", id, folder.Name, folder.ParentId, "trashed", new { path = tree.PathOf(id), files = count });
        LibraryEvents.Trash(events, tx);
    }, ct);

    /// <summary>Legt Dateien und Ordner in den Papierkorb; ein Fehler betrifft nur seinen Eintrag.</summary>
    public async Task<BulkResult> DeleteAsync(IAccess access, IReadOnlyList<string> fileIds, IReadOnlyList<string> folderIds, CancellationToken ct = default) => new(
    [
        .. (await BulkResult.RunAsync(folderIds, id => DeleteFolderAsync(access, id, null, ct))).Results,
        .. (await BulkResult.RunAsync(fileIds, id => DeleteFileAsync(access, id, null, ct))).Results,
    ]);

    /// <summary>Einträge, deren früheren Ort der Handelnde sehen darf.</summary>
    public async Task<Page<TrashItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryTrashView);
        var days = (await settings.GetAsync<LibrarySettings>(ct)).TrashDays;
        return await db.ReadAsync(async r =>
        {
            var (where, args) = Visible(access);
            var page = await Trash.PageAsync<TrashRow>(r, query, where, args);
            return page.Select(t => new TrashItem
            {
                Id = t.Id, Kind = t.Kind, ItemId = t.ItemId, Name = t.Name, Path = t.Path, FolderId = t.Origin ? t.FolderId : null, OriginMissing = !t.Origin, FileCount = t.FileCount, DeletedAt = t.DeletedAt,
                DeletedBy = PrincipalRef.FromColumn(t.DeletedBy), PurgeAt = days > 0 ? t.DeletedAt.AddDays(days) : null,
            });
        }, ct);
    }

    /// <summary>Stellt Einträge am alten Ort oder unter <paramref name="target"/> wieder her; vergebene Namen bekommen eine laufende Nummer.</summary>
    public async Task<TransferResult> RestoreAsync(IAccess access, IReadOnlyList<string> ids, Optional<string?> target, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryTrashRestore);
        return new TransferResult(await TransferItem.RunAsync(ids, id => db.WriteAsync(tx => RestoreAsync(tx, access, id, target), ct)));
    }

    /// <summary>
    /// Holt eine Datei zurück, die der Handelnde an dieser Stelle selbst vor weniger als <paramref name="within"/> gelöscht hat: Manche Programme
    /// speichern, indem sie die alte Datei löschen und eine neue anlegen. Ohne diesen Weg begänne jedes Mal ein neuer Verlauf. Liefert die
    /// Kennung oder <c>null</c>.
    /// </summary>
    public Task<string?> ReviveAsync(IAccess access, string? folderId, string name, TimeSpan within, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        var rows = await tx.QueryAsync<TrashRow>("SELECT * FROM library_trash WHERE kind = 'file' AND name_key = @key AND deleted_at > @after ORDER BY deleted_at DESC, id DESC",
            new { key = NameKey.Of(name), after = (clock.Now - within).ToUnixTimeMilliseconds() });
        var own = rows.FirstOrDefault(t => t.FolderId == folderId && !t.Orphaned && PrincipalRef.FromColumn(t.DeletedBy)?.Id == access.Actor.Id);
        return own is null || await LibraryNames.IsTakenAsync(tx, folderId, own.Name) ? null : (await RestoreAsync(tx, access, own.Id, default)).Id;
    }, ct);

    /// <summary>Löscht Einträge endgültig.</summary>
    public async Task<BulkResult> PurgeAsync(IAccess access, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryTrashPurge);
        return await BulkResult.RunAsync(ids, id => db.WriteAsync(tx => PurgeAsync(tx, access, id), ct));
    }

    /// <summary>Löscht alles, was der Handelnde im Papierkorb sieht, endgültig; liefert die Zahl der Einträge.</summary>
    public async Task<int> EmptyAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryTrashPurge);
        var (where, args) = Visible(access);
        var ids = await db.ReadAsync(r => r.QueryAsync<string>($"SELECT t.id FROM library_trash t WHERE {where} ORDER BY t.deleted_at, t.id", args), ct);
        return await PurgeAllAsync(access, ids, ct);
    }

    /// <summary>Löscht Einträge endgültig, die länger als eingestellt im Papierkorb liegen.</summary>
    public async Task<int> ExpireAsync(IAccess access, CancellationToken ct)
    {
        var days = (await settings.GetAsync<LibrarySettings>(ct)).TrashDays;
        if (days <= 0) return 0;
        var before = clock.Now.AddDays(-days).ToUnixTimeMilliseconds();
        return await PurgeAllAsync(access, await db.ReadAsync(r => r.QueryAsync<string>("SELECT id FROM library_trash WHERE deleted_at < @before ORDER BY deleted_at, id", new { before }), ct), ct);
    }

    private async Task<int> PurgeAllAsync(IAccess access, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var count = 0;
        foreach (var id in ids)
        {
            try
            {
                await db.WriteAsync(tx => PurgeAsync(tx, access, id), ct);
                count++;
            }
            catch (ApiException ex) when (ex.Code == CommonErrors.NotFound.Code)
            {
                // Jemand anders war schneller.
            }
        }
        if (count > 0) await db.WriteAsync(tx => audit.AppendAsync(tx, access.Actor, new AuditEntry("library", "trash.emptied") { Details = new { count } }), ct);
        return count;
    }

    private static (string Where, DynamicParameters Args) Visible(IAccess access)
    {
        var args = new DynamicParameters();
        if (access.IsAdministrator || access.Actor.Kind == ActorKind.System) return ("1 = 1", args);
        var (see, seeIds) = access.Folders(FolderRight.See).Sql("t.folder_id", "visible");
        var (own, ownIds) = access.Folders(FolderRight.See).Sql("t.item_id", "own");
        var (drafts, draftIds) = access.Folders(FolderRight.ReadDrafts).Sql("t.folder_id", "drafts");
        args.Add("visible", seeIds);
        args.Add("own", ownIds);
        args.Add("drafts", draftIds);
        return ($"t.orphaned = 0 AND {see} AND ((t.kind = 'folder' AND {own}) OR (t.kind = 'file' AND ({drafts} OR EXISTS (SELECT 1 FROM library_files x WHERE x.id = t.item_id AND x.published_id IS NOT NULL))))", args);
    }

    private static async Task<TrashRow> LoadAsync(DbTx tx, IAccess access, string id)
    {
        await tx.ExecuteAsync("UPDATE library_trash SET deleted_at = deleted_at WHERE id = @id", new { id }); // sperrt den Eintrag
        var (where, args) = Visible(access);
        args.Add("id", id);
        return await tx.FirstAsync<TrashRow>($"SELECT t.* FROM library_trash t WHERE t.id = @id AND {where}", args) ?? throw CommonErrors.NotFound.Error();
    }

    private async Task<string> InsertAsync(DbTx tx, IAccess access, string kind, string itemId, string name, string? folderId, string path, int count)
    {
        var id = Ids.New();
        await tx.ExecuteAsync(
            """
            INSERT INTO library_trash (id, kind, item_id, name, name_key, folder_id, path, orphaned, file_count, deleted_at, deleted_by)
            VALUES (@id, @kind, @itemId, @name, @key, @folderId, @path, 0, @count, @now, @by)
            """, new { id, kind, itemId, name, key = NameKey.Of(name), folderId, path, count, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
        return id;
    }

    private async Task<(string Id, string Name)> RestoreAsync(DbTx tx, IAccess access, string id, Optional<string?> target)
    {
        var tree = await trees.BeginAsync(tx);
        var entry = await LoadAsync(tx, access, id);
        var originMissing = entry.Orphaned || (entry.FolderId is not null && tree.Find(entry.FolderId) is null);
        if (!target.HasValue && originMissing) throw LibraryErrors.OriginMissing.With(("name", entry.Name), ("path", entry.Path));
        var targetId = target.HasValue ? target.Value : entry.FolderId;
        if (targetId is not null && tree.Find(targetId) is null) throw CommonErrors.NotFound.Error();
        access.RequireFolder(targetId, FolderRight.Write);
        await protection.RequireFolderAsync(tx, access, targetId, tree.Find(targetId)?.Name);
        var name = await LibraryNames.FreeAsync(entry.Name, entry.Kind == "file", n => LibraryNames.IsTakenAsync(tx, targetId, n));
        var values = new { entry.ItemId, targetId, place = LibraryNames.Place(targetId), name, key = NameKey.Of(name), id };
        if (entry.Kind == "file")
        {
            await transfers.LeaveAsync(tx, access, [entry.ItemId], targetId);
            await tx.ExecuteOneAsync("UPDATE library_files SET trash_id = NULL, folder_id = @targetId, place = @place, name = @name, name_key = @key, version = version + 1 WHERE id = @ItemId", values);
            var file = (await tx.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @ItemId", values))!;
            await files.RecordAsync(tx, access, "file.restored", file, "restored", new { path = tree.PathOf(targetId, name) });
        }
        else
        {
            var nodes = new LibraryTree(await tx.QueryAsync<FolderNode>("SELECT * FROM library_folders WHERE trash_id = @id", values)).Down(entry.ItemId).ToList();
            var height = new LibraryTree(nodes).Height(entry.ItemId);
            if (tree.Up(targetId).Count() + height > LibraryTree.MaxDepth) throw LibraryErrors.TooDeep.With(("max", LibraryTree.MaxDepth));
            var content = await tx.QueryAsync<FileRow>("SELECT * FROM library_files WHERE trash_id = @id", values);
            if (gate is not null) await gate.FolderMovedAsync(tx, access, entry.ItemId, targetId);
            await transfers.LeaveAsync(tx, access, await transfers.ChangingFilesAsync(tx, nodes, content, targetId), targetId);
            await tx.ExecuteAsync("UPDATE library_files SET trash_id = NULL, version = version + 1 WHERE trash_id = @id", values);
            await tx.ExecuteAsync("UPDATE library_folders SET trash_id = NULL, version = version + 1 WHERE trash_id = @id", values);
            await tx.ExecuteOneAsync("UPDATE library_folders SET parent_id = @targetId, place = @place, name = @name, name_key = @key WHERE id = @ItemId", values);
            await folders.RecordAsync(tx, access, "folder.restored", entry.ItemId, name, targetId, "restored", new { path = tree.PathOf(targetId, name), files = content.Count });
        }
        await tx.ExecuteOneAsync("DELETE FROM library_trash WHERE id = @id", values);
        LibraryEvents.Trash(events, tx);
        return (entry.ItemId, name);
    }

    private async Task PurgeAsync(DbTx tx, IAccess access, string id)
    {
        var entry = await LoadAsync(tx, access, id);
        var fileIds = await tx.QueryAsync<string>("SELECT id FROM library_files WHERE trash_id = @id", new { id });
        var folderIds = await tx.QueryAsync<string>("SELECT id FROM library_folders WHERE trash_id = @id", new { id });
        if (folderIds.Count > 0) await trees.BeginAsync(tx);
        var args = new { id, files = JsonList.Of(fileIds), folders = JsonList.Of(folderIds) };
        if (gate is not null) await gate.FilesPurgedAsync(tx, fileIds);
        await tx.ExecuteAsync("DELETE FROM library_tags WHERE (target_kind = 'file' AND target_id {IN files}) OR (target_kind = 'folder' AND target_id {IN folders})", args);
        await tx.ExecuteAsync("DELETE FROM library_checkouts WHERE file_id {IN files}", args);
        await tx.ExecuteAsync("DELETE FROM library_revisions WHERE file_id {IN files}", args);
        await tx.ExecuteAsync("DELETE FROM library_files WHERE id {IN files}", args);
        if (folderIds.Count > 0)
        {
            // Was schon vorher einzeln im Papierkorb lag, verliert seinen Ort und lässt sich nur noch an einen anderen zurückholen.
            await tx.ExecuteAsync("UPDATE library_trash SET folder_id = NULL, orphaned = 1 WHERE folder_id {IN folders} AND id <> @id", args);
            await tx.ExecuteAsync("UPDATE library_files SET folder_id = NULL WHERE folder_id {IN folders}", args);
            await tx.ExecuteAsync("UPDATE library_folders SET parent_id = NULL WHERE parent_id {IN folders}", args);
            await tx.ExecuteAsync("DELETE FROM library_folders WHERE id {IN folders}", args);
            await rights.TargetsDeletedAsync(tx, HierarchyKind.Folder, folderIds);
        }
        await tx.ExecuteOneAsync("DELETE FROM library_trash WHERE id = @id", args);
        await ContentIntake.ForgetUnusedAsync(tx);
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("library", entry.Kind + ".purged") { Target = new AuditTarget(entry.Kind, entry.ItemId, entry.Name), Details = new { path = entry.Path, files = fileIds.Count } });
        LibraryEvents.Trash(events, tx);
    }

    private sealed class TrashRow
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "";
        public string ItemId { get; set; } = "";
        public string Name { get; set; } = "";
        public string? FolderId { get; set; }
        public string Path { get; set; } = "";
        public bool Orphaned { get; set; }
        public bool Origin { get; set; }
        public int FileCount { get; set; }
        public DateTimeOffset DeletedAt { get; set; }
        public string? DeletedBy { get; set; }
    }
}

/// <summary>Räumt den Papierkorb und überzählige Entwürfe nach den Einstellungen auf.</summary>
internal sealed class LibraryCleanupTask(Db db, TrashService trash, ContentIntake intake, LibraryChangeService changes, DraftCleanup drafts, ISettings settings, IAccessFactory accounts, ILogger<LibraryCleanupTask> log) : IScheduledTask
{
    /// <inheritdoc/>
    public string Name => "library.cleanup";

    /// <inheritdoc/>
    public TimeSpan Interval => TimeSpan.FromHours(6);

    /// <inheritdoc/>
    public async Task RunAsync(CancellationToken ct)
    {
        var purged = await trash.ExpireAsync(accounts.System(), ct);
        await changes.CleanupAsync(ct);
        var rule = await settings.GetAsync<LibrarySettings>(ct);
        var thinned = rule.KeepDrafts > 0 ? (await drafts.RunAsync(new DraftRule { Keep = rule.KeepDrafts, Days = rule.DraftDays }, ct)).Revisions : 0;
        await intake.RefreshAsync(db, ct);
        if (purged + thinned > 0) log.LogInformation("Ablage aufgeräumt: {Entries} Einträge aus dem Papierkorb, {Revisions} Entwürfe.", purged, thinned);
    }
}
