// SPDX-License-Identifier: MIT
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Dateien und Ordner verschieben und kopieren.</summary>
internal sealed class TransferService(
    Db db, LibraryTrees trees, FileReader reader, FileService files, FolderService folders, ContentIntake intake, RevisionWriter writer, RevisionPublishing publishing, IContentStore contents, Clock clock, IApprovalGate? gate = null, ILibraryProtection? protection = null)
{
    private const int MaxCopies = 2000;

    /// <summary>Verschiebt Dateien und Ordner. Braucht das Recht zum Löschen an der Quelle und zum Schreiben am Ziel.</summary>
    public async Task<TransferResult> MoveAsync(IAccess access, TransferInput input, CancellationToken ct = default) => new(
    [
        .. await TransferItem.RunAsync(input.FolderIds, id => db.WriteAsync(tx => MoveFolderAsync(tx, access, id, input.TargetFolderId), ct)),
        .. await TransferItem.RunAsync(input.FileIds, id => db.WriteAsync(tx => MoveFileAsync(tx, access, id, input.TargetFolderId), ct)),
    ]);

    /// <summary>
    /// Kopiert Dateien (ihre lesbare Revision) und Ordner samt Inhalt. Verlauf, Freigaben und Rechte der Quelle gehen nicht mit, wohl aber der
    /// Ablauf, der an einem Ordner eingestellt ist. Entwürfe aus einem Ordner mit Ablauf kommen in einen ohne nur wie beim Verschieben.
    /// </summary>
    public async Task<TransferResult> CopyAsync(IAccess access, TransferInput input, CancellationToken ct = default) => new(
    [
        .. await TransferItem.RunAsync(input.FolderIds, id => CopyFolderAsync(access, id, input.TargetFolderId, ct)),
        .. await TransferItem.RunAsync(input.FileIds, async id =>
        {
            var file = await db.ReadAsync(r => FileReader.LoadAsync(r, access, id), ct);
            access.RequireFolder(input.TargetFolderId, FolderRight.Write);
            return await CopyFileAsync(access, file, input.TargetFolderId, access, ct);
        }),
    ]);

    /// <summary>Verschiebt eine Datei in einen anderen Ordner, dort genau unter <paramref name="name"/>.</summary>
    public Task<(string Id, string Name)> MoveFileToAsync(IAccess access, string id, string? targetId, string name, CancellationToken ct = default) => db.WriteAsync(tx => MoveFileAsync(tx, access, id, targetId, name), ct);

    /// <summary>Verschiebt einen Ordner in einen anderen, dort genau unter <paramref name="name"/>.</summary>
    public Task<(string Id, string Name)> MoveFolderToAsync(IAccess access, string id, string? targetId, string name, CancellationToken ct = default) => db.WriteAsync(tx => MoveFolderAsync(tx, access, id, targetId, name), ct);

    /// <summary>Kopiert eine Datei genau unter <paramref name="name"/>.</summary>
    public async Task<(string Id, string Name)> CopyFileToAsync(IAccess access, string id, string? targetId, string name, CancellationToken ct = default)
    {
        var file = await db.ReadAsync(r => FileReader.LoadAsync(r, access, id), ct);
        access.RequireFolder(targetId, FolderRight.Write);
        return await CopyFileAsync(access, file, targetId, access, ct, Exact(name));
    }

    /// <summary>Kopiert einen Ordner samt Inhalt genau unter <paramref name="name"/>.</summary>
    public Task<(string Id, string Name)> CopyFolderToAsync(IAccess access, string id, string? targetId, string name, CancellationToken ct = default) => CopyFolderAsync(access, id, targetId, ct, Exact(name));

    /// <summary>
    /// Meldet der Freigabe, dass Dateien den Ordner wechseln, solange sie noch im alten stehen. Endet dabei ihr Ablauf, veröffentlicht die
    /// Ablage die neueste Revision selbst wie jede andere ohne Ablauf.
    /// </summary>
    public async Task LeaveAsync(DbTx tx, IAccess access, IReadOnlyCollection<string> fileIds, string? targetFolderId)
    {
        if (gate is null || fileIds.Count == 0) return;
        var changed = await gate.FilesMovedAsync(tx, access, fileIds, targetFolderId);
        if (changed.Count == 0 || await gate.WorkflowOfAsync(tx, targetFolderId) is not null) return;
        foreach (var file in await tx.QueryAsync<FileRow>("SELECT * FROM library_files WHERE id {IN ids}", new { ids = JsonList.Of(changed) }))
        {
            if (file.PublishedId != file.LatestId) await publishing.PublishQuietlyAsync(tx, access.Actor, file, file.LatestId);
        }
    }

    /// <summary>
    /// Alles unter einem Ordner darf bewegt oder gelöscht werden: Recht an jedem Unterordner, nichts von anderen ausgecheckt, nichts in Prüfung.
    /// Sonst ein Fehler mit den Namen der Dateien, die der Handelnde sehen darf.
    /// </summary>
    public async Task RequireFreeAsync(DbTx tx, IAccess access, IReadOnlyList<FolderNode> nodes, bool deleting)
    {
        foreach (var node in nodes)
        {
            if (!access.HasFolder(node.Id, FolderRight.Delete)) throw LibraryErrors.FolderBlocked.With(("count", 0), ("files", Array.Empty<string>()), ("folder", access.HasFolder(node.Id, FolderRight.See) ? node.Name : null));
        }
        await protection.RequireFoldersAsync(tx, access, [.. nodes.Select(n => n.Id)], id => nodes.First(n => n.Id == id).Name);
        var blocked = new List<string>();
        var count = 0;
        foreach (var file in await FilesInAsync(tx, nodes))
        {
            try
            {
                await files.RequireUnlockedAsync(tx, access, file);
                if (deleting) await RequireDeletableAsync(tx, access, file);
            }
            catch (ApiException)
            {
                count++;
                if (blocked.Count < 20 && FileReader.IsVisible(access, file)) blocked.Add(file.Name);
            }
        }
        if (count > 0) throw LibraryErrors.FolderBlocked.With(("count", count), ("files", blocked), ("folder", null));
    }

    /// <summary>
    /// Wirft 409, wenn dieser Inhalt im Zielordner ohne Freigabe druckbar wäre, auf welchem Weg er auch dorthin kommt.
    /// </summary>
    /// <param name="session">Sitzung.</param>
    /// <param name="access">Wer handelt.</param>
    /// <param name="fileId">Datei, aus der der Inhalt stammt; sie kann inzwischen gelöscht sein.</param>
    /// <param name="revisionId">Ihre Revision; <c>null</c> für einen Zwischenstand, der nie eine war.</param>
    /// <param name="draft">Der Inhalt war beim Entnehmen nicht freigegeben; zählt nur, wenn es die Datei nicht mehr gibt.</param>
    /// <param name="targetId">Zielordner.</param>
    /// <param name="name">Name für die Meldung, wenn es die Datei nicht mehr gibt.</param>
    public async Task RequireCopyableAsync(DbSession session, IAccess access, string fileId, string? revisionId, bool draft, string? targetId, string name)
    {
        if (gate is null) return;
        if (await session.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @fileId", new { fileId }) is { } file) await gate.RequireCopyableAsync(session, access, new RevisionRef(fileId, revisionId ?? "", file.FolderId, "", null), targetId);
        else if (draft && await gate.WorkflowOfAsync(session, targetId) is null) throw ApprovalErrors.CopyForbidden.With(("name", name));
    }

    /// <summary>Der Inhalt braucht dort, wo er liegt, noch eine Freigabe.</summary>
    public async Task<bool> IsDraftAsync(DbSession session, FileRow file, string? revisionId) =>
        gate is not null && (revisionId is null || revisionId != file.PublishedId) && await gate.WorkflowOfAsync(session, file.FolderId) is not null;

    /// <summary>Veröffentlichtes in Ordnern mit Ablauf löscht nur, wer es ausdrücklich darf.</summary>
    public async Task RequireDeletableAsync(DbSession session, IAccess access, FileRow file)
    {
        if (file.PublishedId is null || gate is null || access.Has(Permissions.LibraryDeletePublished)) return;
        if (await gate.WorkflowOfAsync(session, file.FolderId) is not null) throw LibraryErrors.DeletePublished.With(("name", file.Name));
    }

    /// <summary>
    /// Ein Ordner samt allem darunter, auch dem, was im Papierkorb liegt: Es hängt weiter an seinem Ordner und käme sonst nach dem Umhängen
    /// ohne Prüfung zurück.
    /// </summary>
    private static async Task<(IReadOnlyList<FolderNode> Nodes, IReadOnlyList<FileRow> Files)> EverythingInAsync(DbTx tx, string id)
    {
        var nodes = new LibraryTree(await tx.QueryAsync<FolderNode>("SELECT * FROM library_folders")).Down(id).ToList();
        return (nodes, await tx.QueryAsync<FileRow>("SELECT * FROM library_files WHERE folder_id {IN ids} ORDER BY name_key, id", new { ids = JsonList.Of(nodes.Select(n => n.Id)) }));
    }

    public static Task<IReadOnlyList<FileRow>> FilesInAsync(DbSession session, IReadOnlyList<FolderNode> nodes) =>
        session.QueryAsync<FileRow>("SELECT * FROM library_files WHERE folder_id {IN ids} AND trash_id IS NULL ORDER BY name_key", new { ids = JsonList.Of(nodes.Select(n => n.Id)) });

    /// <summary>
    /// Dateien in einem Teilbaum, für die nach dem Umhängen ein anderer Ablauf gilt. Der Ablauf kommt von oben oder vom Unterordner selbst;
    /// das weiß nur die Freigabe. Deshalb wird der Ordner in der Transaktion probeweise umgehängt und wieder zurück.
    /// </summary>
    public async Task<IReadOnlyList<string>> ChangingFilesAsync(DbTx tx, IReadOnlyList<FolderNode> nodes, IReadOnlyList<FileRow> content, string? targetId)
    {
        if (gate is null || content.Count == 0) return [];
        var ids = content.Select(f => f.FolderId!).Distinct().ToList();
        var before = await gate.WorkflowsAsync(tx, ids);
        await tx.ExecuteOneAsync("UPDATE library_folders SET parent_id = @targetId WHERE id = @Id", new { nodes[0].Id, targetId });
        var after = await gate.WorkflowsAsync(tx, ids);
        await tx.ExecuteOneAsync("UPDATE library_folders SET parent_id = @ParentId WHERE id = @Id", new { nodes[0].Id, nodes[0].ParentId });
        return [.. content.Where(f => before.GetValueOrDefault(f.FolderId!) != after.GetValueOrDefault(f.FolderId!)).Select(f => f.Id)];
    }

    private static string Exact(string name)
    {
        var validation = new Validation();
        name = LibraryNames.Check(validation, "name", name);
        validation.ThrowIfInvalid();
        return name;
    }

    /// <summary>Der gewünschte Name, wenn er frei ist; ohne Wunsch der bisherige, bei Bedarf mit laufender Nummer.</summary>
    private static async Task<string> NameAtAsync(DbTx tx, string? targetId, string current, string? exact, bool hasExtension)
    {
        if (exact is null) return await LibraryNames.FreeAsync(current, hasExtension, n => LibraryNames.IsTakenAsync(tx, targetId, n));
        return await LibraryNames.IsTakenAsync(tx, targetId, exact) ? throw CommonErrors.NameTaken.ForField("name") : exact;
    }

    /// <summary>Verschiebt eine Datei in der Transaktion des Aufrufers; ohne <paramref name="exact"/> bekommt sie bei Bedarf eine laufende Nummer.</summary>
    public async Task<(string Id, string Name)> MoveFileAsync(DbTx tx, IAccess access, string id, string? targetId, string? exact = null)
    {
        var file = await FileService.LockAsync(tx, id);
        FileService.RequireVisible(access, file);
        access.RequireFolder(file.FolderId, FolderRight.Delete);
        await folders.EnsureAsync(tx, access, targetId, []);
        if (file.FolderId == targetId) throw LibraryErrors.TargetSame.With(("name", file.Name));
        await files.RequireUnlockedAsync(tx, access, file);
        if (exact is not null) FileService.RequireSameExtension(file, exact = Exact(exact));
        var from = await files.PathAsync(tx, file);
        await LeaveAsync(tx, access, [id], targetId);
        var name = await NameAtAsync(tx, targetId, file.Name, exact, true);
        await tx.ExecuteOneAsync("UPDATE library_files SET folder_id = @targetId, place = @place, name = @name, name_key = @key, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @id",
            new { id, targetId, place = LibraryNames.Place(targetId), name, key = NameKey.Of(name), now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
        LibraryEvents.File(files.Events, clock, tx, file, "moved", access.Actor); // der alte Ordner erfährt es auch
        (file.FolderId, file.Name) = (targetId, name);
        await files.RecordAsync(tx, access, "file.moved", file, "moved", new { from, to = await files.PathAsync(tx, file) });
        return (id, name);
    }

    /// <summary>Verschiebt einen Ordner samt Inhalt in der Transaktion des Aufrufers.</summary>
    public async Task<(string Id, string Name)> MoveFolderAsync(DbTx tx, IAccess access, string id, string? targetId, string? exact = null)
    {
        var tree = await trees.BeginAsync(tx);
        var folder = tree.Find(id) ?? throw CommonErrors.NotFound.Error();
        access.RequireFolder(id, FolderRight.Delete);
        if (targetId is not null && tree.Find(targetId) is null) throw CommonErrors.NotFound.Error();
        access.RequireFolder(targetId, FolderRight.Write);
        await protection.RequireFolderAsync(tx, access, targetId, tree.Find(targetId)?.Name);
        if (tree.IsInside(targetId, id)) throw LibraryErrors.TargetInside.With(("name", folder.Name));
        if (folder.ParentId == targetId) throw LibraryErrors.TargetSame.With(("name", folder.Name));
        if (tree.Up(targetId).Count() + tree.Height(id) > LibraryTree.MaxDepth) throw LibraryErrors.TooDeep.With(("max", LibraryTree.MaxDepth));
        var nodes = tree.Down(id).ToList();
        await RequireFreeAsync(tx, access, nodes, deleting: false);
        if (gate is not null) await gate.FolderMovedAsync(tx, access, id, targetId);
        var (all, content) = await EverythingInAsync(tx, id);
        await LeaveAsync(tx, access, await ChangingFilesAsync(tx, all, content, targetId), targetId);
        var name = await NameAtAsync(tx, targetId, folder.Name, exact is null ? null : Exact(exact), false);
        await tx.ExecuteOneAsync("UPDATE library_folders SET parent_id = @targetId, place = @place, name = @name, name_key = @key, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @id",
            new { id, targetId, place = LibraryNames.Place(targetId), name, key = NameKey.Of(name), now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
        await folders.RecordAsync(tx, access, "folder.moved", id, name, targetId, "moved", new { from = tree.PathOf(id), to = tree.PathOf(targetId, name) }, before: folder);
        return (id, name);
    }

    /// <summary>Kopiert eine Datei; <paramref name="source"/> liest sie, <paramref name="access"/> gilt am Ziel.</summary>
    private async Task<(string Id, string Name)> CopyFileAsync(IAccess access, FileRow file, string? targetId, IAccess source, CancellationToken ct, string? exact = null)
    {
        source.RequireFolder(file.FolderId, FolderRight.Read);
        var (revision, from) = await db.ReadAsync(async r => (await reader.RevisionAsync(r, source, file, null), await files.PathAsync(r, file)), ct);
        var content = await intake.PrepareAsync(exact ?? file.Name, await contents.GetAsync(revision.ContentSha256, ct) ?? throw CommonErrors.NotFound.Error(), targetId, ct);
        return await db.WriteAsync(async tx =>
        {
            await folders.EnsureAsync(tx, access, targetId, []);
            if (gate is not null) await gate.RequireCopyableAsync(tx, source, RevisionWriter.RefOf(file, revision), targetId);
            var name = await NameAtAsync(tx, targetId, file.Name, exact, true);
            var (copy, created) = await writer.CreateAsync(tx, access, targetId, name, content, RevisionOrigin.Copied, null, $"{from} {revision.Number}");
            if (file.Description is not null) await tx.ExecuteOneAsync("UPDATE library_files SET description = @Description WHERE id = @id", new { id = copy.Id, file.Description });
            await TagStore.CopyAsync(tx, "file", file.Id, copy.Id);
            await files.RecordAsync(tx, access, "file.copied", copy, "created", new { from, revision = created.Number, path = await files.PathAsync(tx, copy) });
            return (copy.Id, name);
        }, ct);
    }

    private async Task<(string Id, string Name)> CopyFolderAsync(IAccess access, string id, string? targetId, CancellationToken ct, string? exact = null)
    {
        var (plan, content) = await db.ReadAsync(async r =>
        {
            var tree = await trees.GetAsync(r);
            if (tree.Find(id) is null || (targetId is not null && tree.Find(targetId) is null)) throw CommonErrors.NotFound.Error();
            access.RequireFolder(id, FolderRight.Read);
            access.RequireFolder(targetId, FolderRight.Write);
            if (tree.IsInside(targetId, id)) throw LibraryErrors.TargetInside.With(("name", tree.Find(id)!.Name));
            if (tree.Up(targetId).Count() + tree.Height(id) > LibraryTree.MaxDepth) throw LibraryErrors.TooDeep.With(("max", LibraryTree.MaxDepth));
            // Was der Handelnde nicht lesen darf, fehlt in der Kopie – samt allem darunter.
            var readable = new List<FolderNode>();
            foreach (var node in tree.Down(id))
            {
                if (access.HasFolder(node.Id, FolderRight.Read) && (node.Id == id || readable.Any(n => n.Id == node.ParentId))) readable.Add(node);
            }
            var inside = (await FilesInAsync(r, readable)).Where(f => FileReader.IsVisible(access, f)).ToList();
            if (inside.Count > MaxCopies) throw LibraryErrors.TooMuch.With(("max", MaxCopies));
            return (readable, inside);
        }, ct);

        // Neue Ordner erben vom Ziel; die geladenen Rechte kennen sie noch nicht.
        var inherited = new InheritedAccess(access, targetId);
        var (map, name) = await db.WriteAsync(async tx =>
        {
            var tree = await trees.BeginAsync(tx);
            if (targetId is not null && tree.Find(targetId) is null) throw CommonErrors.NotFound.Error();
            await protection.RequireFolderAsync(tx, access, targetId, tree.Find(targetId)?.Name);
            var copies = new Dictionary<string, string>(StringComparer.Ordinal);
            var free = await NameAtAsync(tx, targetId, plan[0].Name, exact, false);
            foreach (var node in plan)
            {
                var first = node.Id == id;
                copies[node.Id] = await folders.InsertAsync(tx, access, tree, first ? targetId : copies[node.ParentId!], first ? free : node.Name, node.Description, "folder.copied");
                await TagStore.CopyAsync(tx, "folder", node.Id, copies[node.Id]);
                tree = await trees.FreshAsync(tx);
            }
            if (gate is not null)
            {
                await gate.FoldersCopiedAsync(tx, access, copies, targetId);
                // Alles oder nichts: Eine Kopie, der die Entwürfe fehlen, hielte jemand für vollständig.
                foreach (var file in content) await gate.RequireCopyableAsync(tx, access, RevisionWriter.RefOf(file, await reader.RevisionAsync(tx, access, file, null)), copies[file.FolderId!]);
            }
            return (copies, free);
        }, ct);
        var failed = new List<string>();
        foreach (var file in content)
        {
            try
            {
                await CopyFileAsync(inherited, file, map[file.FolderId!], access, ct);
            }
            catch (ApiException)
            {
                failed.Add(file.Name); // inzwischen gelöscht oder heute nicht mehr zulässig
            }
        }
        return failed.Count == 0 ? (map[id], name) : throw LibraryErrors.CopyIncomplete.With(("name", name), ("count", failed.Count), ("files", failed.Take(20)));
    }
}
