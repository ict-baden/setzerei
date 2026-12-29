// SPDX-License-Identifier: MIT
using Setzerei.Core.Approval;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Ordner ansehen, anlegen und ändern.</summary>
internal sealed class FolderService(Db db, LibraryTrees trees, IAuditLog audit, IEventHub events, Clock clock, IApprovalGate? gate = null, ILibraryProtection? protection = null)
{
    /// <summary>Alle sichtbaren Ordner, Eltern vor Kindern, nach Namen.</summary>
    public Task<FolderTree> TreeAsync(IAccess access, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var tree = await trees.GetAsync(r);
        var (where, args) = FileReader.Visible(access);
        var counts = (await r.QueryAsync<CountRow>($"SELECT f.folder_id, COUNT(*) AS count FROM library_files f WHERE {where} GROUP BY f.folder_id", args)).ToDictionary(c => c.FolderId ?? "", c => c.Count);
        // Durchgänge: Der Weg zu einem sichtbaren Ordner bleibt begehbar, auch wo der Handelnde sonst nichts sieht.
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in tree.Nodes.Where(n => access.HasFolder(n.Id, FolderRight.See)))
        {
            foreach (var up in tree.Up(node.Id).TakeWhile(up => shown.Add(up.Id))) { }
        }
        var items = await MapAsync(r, access, tree, [.. Ordered(tree, null).Where(n => shown.Contains(n.Id))], counts);
        return new FolderTree(RightsAt(access, null), counts.GetValueOrDefault(""), items) { RootWorkflowId = gate is null ? null : await gate.WorkflowOfAsync(r, null) };
    }, ct);

    public Task<FolderItem> GetAsync(IAccess access, string id, CancellationToken ct = default) => db.ReadAsync(r => ItemAsync(r, access, id), ct);

    public async Task<FolderItem> CreateAsync(IAccess access, FolderInput input, CancellationToken ct = default)
    {
        var validation = new Validation();
        var name = LibraryNames.Check(validation, "name", input.Name.Value);
        var description = validation.Text("description", input.Description.Value, 1000, multiline: true);
        validation.ThrowIfInvalid();
        return await db.WriteAsync(async tx =>
        {
            var tree = await trees.BeginAsync(tx);
            if (input.ParentId is not null && tree.Find(input.ParentId) is null) throw CommonErrors.NotFound.Error();
            access.RequireFolder(input.ParentId, FolderRight.Write);
            await protection.RequireFolderAsync(tx, access, input.ParentId, tree.Find(input.ParentId)?.Name);
            if (await LibraryNames.IsTakenAsync(tx, input.ParentId, name)) throw CommonErrors.NameTaken.ForField("name");
            var id = await InsertAsync(tx, access, tree, input.ParentId, name, description);
            if (input.Tags.HasValue) await TagStore.SetAsync(tx, "folder", id, input.Tags.Value, new AuditChanges());
            return await ItemAsync(tx, new InheritedAccess(access, input.ParentId), id);
        }, ct);
    }

    /// <summary>Ändert Name, Bemerkung oder Schlagwörter. <paramref name="check"/> prüft in derselben Transaktion, was der Aufrufer zusätzlich verlangt.</summary>
    public Task<FolderItem> UpdateAsync(IAccess access, string id, FolderInput input, int? version, CancellationToken ct = default, Func<DbTx, Task>? check = null) => db.WriteAsync(async tx =>
    {
        await UpdateAsync(tx, access, id, input, version, check);
        return await ItemAsync(tx, access, id);
    }, ct);

    /// <summary>Dasselbe in der Transaktion des Aufrufers.</summary>
    public async Task UpdateAsync(DbTx tx, IAccess access, string id, FolderInput input, int? version = null, Func<DbTx, Task>? check = null)
    {
        var tree = await trees.BeginAsync(tx);
        var folder = tree.Find(id) ?? throw CommonErrors.NotFound.Error();
        access.RequireFolder(id, FolderRight.Write);
        if (check is not null) await check(tx);
        if (version is not null && folder.Version != version) throw CommonErrors.Changed.With(("version", folder.Version));
        await protection.RequireFolderAsync(tx, access, id, folder.Name);
        var validation = new Validation();
        var name = input.Name.HasValue ? LibraryNames.Check(validation, "name", input.Name.Value) : folder.Name;
        var description = input.Description.HasValue ? validation.Text("description", input.Description.Value, 1000, multiline: true) : folder.Description;
        validation.ThrowIfInvalid();
        if (await LibraryNames.IsTakenAsync(tx, folder.ParentId, name, id)) throw CommonErrors.NameTaken.ForField("name");
        var changes = new AuditChanges().Add("name", folder.Name, name).Add("description", folder.Description, description);
        if (input.Tags.HasValue) await TagStore.SetAsync(tx, "folder", id, input.Tags.Value, changes);
        if (changes.Any)
        {
            await tx.ExecuteOneAsync("UPDATE library_folders SET name = @name, name_key = @key, description = @description, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @id",
                new { id, name, key = NameKey.Of(name), description, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            await RecordAsync(tx, access, "folder.updated", id, name, folder.ParentId, "updated", null, changes);
        }
    }

    /// <summary>
    /// Zielordner aus Ordner und Unterpfad; legt fehlende an. Verlangt das Recht zum Schreiben und hält den Ordner bis zum Ende der
    /// Transaktion fest, damit er nicht gleichzeitig im Papierkorb landet.
    /// </summary>
    public async Task<(string? FolderId, bool Created)> EnsureAsync(DbTx tx, IAccess access, string? folderId, IReadOnlyList<string> path)
    {
        var tree = await trees.FreshAsync(tx);
        if (folderId is not null && tree.Find(folderId) is null) throw CommonErrors.NotFound.Error();
        var (target, rest) = Walk(tree, folderId, path);
        if (rest.Count > 0)
        {
            tree = await trees.BeginAsync(tx);
            if (folderId is not null && tree.Find(folderId) is null) throw CommonErrors.NotFound.Error();
            (target, rest) = Walk(tree, folderId, path);
        }
        access.RequireFolder(target, FolderRight.Write);
        await protection.RequireFolderAsync(tx, access, target, tree.Find(target)?.Name);
        if (target is not null && await tx.ExecuteAsync("UPDATE library_folders SET version = version WHERE id = @target AND trash_id IS NULL", new { target }) == 0) throw CommonErrors.NotFound.Error();
        foreach (var name in rest)
        {
            if (await LibraryNames.IsTakenAsync(tx, target, name)) throw CommonErrors.NameTaken.ForField("path"); // eine Datei heißt schon so
            target = await InsertAsync(tx, access, tree, target, name, null);
            tree = await trees.FreshAsync(tx);
        }
        return (target, rest.Count > 0);
    }

    /// <summary>Rechte des Handelnden an einem Ordner.</summary>
    public static IReadOnlyList<FolderRight> RightsAt(IAccess access, string? folderId) => [.. Enum.GetValues<FolderRight>().Where(r => access.HasFolder(folderId, r))];

    /// <summary>Legt einen Ordner an; den freien Namen und das Recht hat der Aufrufer geprüft.</summary>
    public async Task<string> InsertAsync(DbTx tx, IAccess access, LibraryTree tree, string? parentId, string name, string? description, string action = "folder.created")
    {
        if (tree.Up(parentId).Count() >= LibraryTree.MaxDepth) throw LibraryErrors.TooDeep.With(("max", LibraryTree.MaxDepth));
        var id = Ids.New();
        await tx.ExecuteAsync(
            """
            INSERT INTO library_folders (id, parent_id, place, name, name_key, description, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @parentId, @place, @name, @key, @description, @now, @by, @now, @by, 1)
            """, new { id, parentId, place = LibraryNames.Place(parentId), name, key = NameKey.Of(name), description, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
        await RecordAsync(tx, access, action, id, name, parentId, "created", new { path = tree.PathOf(parentId, name) });
        return id;
    }

    public async Task RecordAsync(DbTx tx, IAccess access, string action, string id, string name, string? parentId, string change, object? details, AuditChanges? changes = null, FolderNode? before = null)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("library", action) { Target = new AuditTarget("folder", id, name), Changes = changes?.Items ?? [], Details = details });
        LibraryEvents.Folder(events, clock, tx, id, parentId, name, change, access.Actor, before);
    }

    private static (string? Target, IReadOnlyList<string> Missing) Walk(LibraryTree tree, string? start, IReadOnlyList<string> path)
    {
        var target = start;
        for (var i = 0; i < path.Count; i++)
        {
            if (tree.Child(target, path[i]) is not { } next) return (target, [.. path.Skip(i)]);
            target = next.Id;
        }
        return (target, []);
    }

    private static IEnumerable<FolderNode> Ordered(LibraryTree tree, string? parentId) => tree.Children(parentId).SelectMany(c => Ordered(tree, c.Id).Prepend(c));

    private async Task<FolderItem> ItemAsync(DbSession session, IAccess access, string id)
    {
        var tree = await trees.GetAsync(session);
        if (tree.Find(id) is not { } node) throw CommonErrors.NotFound.Error();
        access.RequireFolder(id, FolderRight.See);
        var (where, args) = access.HasFolder(id, FolderRight.ReadDrafts) ? ("", new Dapper.DynamicParameters()) : (" AND published_id IS NOT NULL AND retired = 0", new Dapper.DynamicParameters());
        args.Add("id", id);
        var count = await session.ScalarAsync<int>($"SELECT COUNT(*) FROM library_files WHERE folder_id = @id AND trash_id IS NULL{where}", args);
        return (await MapAsync(session, access, tree, [node], new Dictionary<string, int> { [id] = count }))[0];
    }

    private async Task<IReadOnlyList<FolderItem>> MapAsync(DbSession session, IAccess access, LibraryTree tree, IReadOnlyList<FolderNode> nodes, IReadOnlyDictionary<string, int> counts)
    {
        var visible = nodes.Where(n => access.HasFolder(n.Id, FolderRight.See)).Select(n => n.Id).ToList();
        var tags = await FileReader.TagsAsync(session, "folder", visible);
        var workflows = gate is null ? null : await gate.WorkflowsAsync(session, visible);
        var locked = protection is null ? null : await protection.FoldersAsync(session, visible);
        return [.. nodes.Select(n =>
        {
            var rights = RightsAt(access, n.Id);
            var see = rights.Contains(FolderRight.See);
            var guarded = locked?.GetValueOrDefault(n.Id);
            // Was der Abgleich verwaltet, kann hier niemand ändern; so bietet es auch niemand an.
            if (guarded is not null) rights = [.. rights.Where(r => r is not (FolderRight.Write or FolderRight.Delete))];
            return new FolderItem
            {
                Id = n.Id, ParentId = n.ParentId, Name = n.Name, Path = tree.PathOf(n.Id), Description = see ? n.Description : null, Tags = [.. tags[n.Id]], WorkflowId = workflows?.GetValueOrDefault(n.Id), Rights = rights, Passage = !see,
                FileCount = counts.GetValueOrDefault(n.Id), CreatedAt = n.CreatedAt, CreatedBy = see ? PrincipalRef.FromColumn(n.CreatedBy) : null, UpdatedAt = n.UpdatedAt, UpdatedBy = see ? PrincipalRef.FromColumn(n.UpdatedBy) : null, Version = n.Version, ProtectedBy = guarded?.SourceName,
            };
        })];
    }

    private sealed class CountRow
    {
        public string? FolderId { get; set; }
        public int Count { get; set; }
    }
}
