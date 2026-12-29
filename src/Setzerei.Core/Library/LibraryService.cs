// SPDX-License-Identifier: MIT
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Zugang der anderen Module zur Ablage.</summary>
internal sealed class LibraryService(Db db, LibraryTrees trees, FileReader reader, IContentStore contents, IApprovalGate? gate = null) : ILibrary, ILibraryContent, ILibraryUsage
{
    private const int MaxPage = 500;
    private readonly ContentCache _cache = new(64L * 1024 * 1024);

    /// <inheritdoc/>
    public async Task<TemplateFile> GetForPrintAsync(IAccess access, string fileIdOrPath, string? revision = null, TemplateUse use = TemplateUse.Print, CancellationToken ct = default)
    {
        var (file, row, reference) = await db.ReadAsync(async r =>
        {
            var found = await reader.FindAsync(r, access, fileIdOrPath);
            access.RequireFolder(found.FolderId, use == TemplateUse.Print ? FolderRight.Print : FolderRight.Read);
            if (found.FileKind != LibraryFileKind.Template) throw LibraryErrors.NotATemplate.With(("name", found.Name));
            if (use == TemplateUse.Print && found.Retired) throw LibraryErrors.Retired.With(("name", found.Name));
            var version = await reader.RevisionAsync(r, access, found, string.IsNullOrWhiteSpace(revision) ? "published" : revision);
            if (use == TemplateUse.Print && gate is not null) await gate.RequirePrintableAsync(r, access, RevisionWriter.RefOf(found, version));
            return (found, version, Ref(await trees.GetAsync(r), found, access.HasFolder(found.FolderId, FolderRight.ReadDrafts)));
        }, ct);
        return new TemplateFile
        {
            File = reference, RevisionId = row.Id, Revision = row.Number, Published = row.Id == file.PublishedId, ContentSha256 = row.ContentSha256, TemplateHash = row.TemplateHash ?? "",
            Content = await ContentAsync(row.ContentSha256, ct),
        };
    }

    /// <inheritdoc/>
    public async Task<Page<LibraryFileRef>> TemplatesAsync(IAccess access, string? query = null, string? folderId = null, int limit = 100, string? cursor = null, CancellationToken ct = default, string? sort = null)
    {
        var down = sort?.StartsWith('-') == true ? -1 : 1;
        var byName = (sort?.TrimStart('-') ?? "path") switch { "path" => false, "name" => true, _ => throw CommonErrors.BadRequest.With(("name", "sort")) };
        limit = Math.Clamp(limit, 1, MaxPage);
        var after = cursor is null ? null : Cursor.Read(cursor);
        var all = await db.ReadAsync(async r =>
        {
            var tree = await trees.GetAsync(r);
            if (folderId is not null && tree.Find(folderId) is null) throw CommonErrors.NotFound.Error();
            var (print, ids) = access.Folders(FolderRight.Print).Sql("f.folder_id", "printable");
            var within = folderId is null ? null : JsonList.Of(tree.Down(folderId).Select(n => n.Id));
            var rows = await r.QueryAsync<FileView>(
                $"SELECT {FileView.Columns} FROM {FileView.From} WHERE f.trash_id IS NULL AND f.kind = 'template' AND f.retired = 0 AND f.published_id IS NOT NULL AND {print}{(within is null ? "" : " AND f.folder_id {IN within}")}",
                new { printable = ids, within });
            return rows.Where(f => FileReader.IsVisible(access, f)).Select(f => Ref(tree, f, access.HasFolder(f.FolderId, FolderRight.ReadDrafts))).ToList();
        }, ct);
        var terms = LibrarySearch.Words(query).Select(NameKey.Fold).ToList();
        var sorted = all.Select(f => (File: f, Path: NameKey.Fold(f.Path))).Where(f => terms.All(t => f.Path.Contains(t, StringComparison.Ordinal)))
            .Select(f => (f.File, Key: byName ? NameKey.Fold(f.File.Name) : f.Path)).ToList();
        sorted.Sort((a, b) => Compare(a.Key, a.File.Id, b.Key, b.File.Id));
        var rest = after is null ? sorted : [.. sorted.SkipWhile(f => Compare(f.Key, f.File.Id, after.Value.Key, after.Value.Id) <= 0)];
        var page = rest.Take(limit).ToList();
        return new Page<LibraryFileRef>([.. page.Select(f => f.File)], rest.Count > limit ? Cursor.Write(page[^1].Key, page[^1].File.Id) : null, after is null ? sorted.Count : null);

        int Compare(string key, string id, string otherKey, string otherId) => down * (string.CompareOrdinal(key, otherKey) is not 0 and var byKey ? byKey : string.CompareOrdinal(id, otherId));
    }

    /// <inheritdoc/>
    public Task<LibraryFileRef> FindAsync(IAccess access, string fileIdOrPath, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var file = await reader.FindAsync(r, access, fileIdOrPath);
        return Ref(await trees.GetAsync(r), file, access.HasFolder(file.FolderId, FolderRight.ReadDrafts));
    }, ct);

    /// <inheritdoc/>
    public async Task<RevisionRef?> RevisionAsync(DbSession session, string revisionId)
    {
        var revision = await session.FirstAsync<RevisionRow>("SELECT * FROM library_revisions WHERE id = @revisionId", new { revisionId });
        var file = revision is null ? null : await session.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @FileId AND trash_id IS NULL", new { revision.FileId });
        return file is null ? null : RevisionWriter.RefOf(file, revision!);
    }

    /// <summary>Wer eine Fassung geschrieben hat; <c>null</c>, wenn es sie nicht mehr gibt.</summary>
    public Task<PrincipalRef?> AuthorAsync(string revisionId, CancellationToken ct = default) =>
        db.ReadAsync(async r => PrincipalRef.FromColumn(await r.ScalarAsync<string>("SELECT created_by FROM library_revisions WHERE id = @revisionId", new { revisionId })), ct);

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, LibraryFileRef>> GetAsync(IReadOnlyCollection<string> fileIds, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var tree = await trees.GetAsync(r);
        var rows = await r.QueryAsync<FileView>($"SELECT {FileView.Columns} FROM {FileView.From} WHERE f.trash_id IS NULL AND f.id {{IN ids}}", new { ids = JsonList.Of(fileIds) });
        return (IReadOnlyDictionary<string, LibraryFileRef>)rows.ToDictionary(f => f.Id, f => Ref(tree, f, drafts: true), StringComparer.Ordinal);
    }, ct);

    /// <inheritdoc/>
    public async Task<LibraryContent?> ReadAsync(string fileId, CancellationToken ct = default)
    {
        // Ohne Freigabeablauf ist die neueste Revision immer auch veröffentlicht.
        var found = await db.ReadAsync(async r => await r.FirstAsync<FileView>($"SELECT {FileView.Columns} FROM {FileView.From} WHERE f.trash_id IS NULL AND f.published_id IS NOT NULL AND f.id = @fileId", new { fileId }) is { } file
            ? (File: file, Ref: Ref(await trees.GetAsync(r), file, drafts: false)) : ((FileView File, LibraryFileRef Ref)?)null, ct);
        return found is { } f ? new LibraryContent(f.Ref, f.File.PublishedId!, await ContentAsync(f.File.PublishedContent!, ct)) : null;
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<LibraryFileRef>> OfAsync(string kind, IReadOnlyCollection<string> names, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var tree = await trees.GetAsync(r);
        var rows = await r.QueryAsync<FileView>(
            $"""
            SELECT {FileView.Columns} FROM {FileView.From} WHERE f.trash_id IS NULL AND EXISTS (SELECT 1 FROM library_index i
                WHERE i.content_sha256 IN (l.content_sha256, p.content_sha256) AND ((i.kind = @kind AND i.search {"{IN keys}"}) OR (i.kind = @idKind AND i.value {"{IN ids}"})))
            ORDER BY f.id
            """, new { kind, keys = JsonList.Of(names.Select(NameKey.Fold)), idKind = kind == "connection" ? ContentIntake.ConnectionId : "", ids = JsonList.Of(names) });
        return (IReadOnlyList<LibraryFileRef>)[.. rows.Select(f => Ref(tree, f, drafts: true))];
    }, ct);

    /// <summary>
    /// Druckvorlagen an festgelegten Stellen, nach Pfad geordnet, auch stillgelegte und solche, von denen es nur einen Entwurf gibt. Rechte und ob
    /// sich eine davon drucken lässt, prüft der Aufrufer; gelöschte fehlen.
    /// </summary>
    /// <param name="fileIds">Einzelne Dateien.</param>
    /// <param name="folders">Ordner, jeweils mit oder ohne alles darunter.</param>
    /// <param name="ct">Abbruch.</param>
    public Task<IReadOnlyList<LibraryFileRef>> InPlacesAsync(IReadOnlyCollection<string> fileIds, IReadOnlyCollection<(string Id, bool Deep)> folders, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var tree = await trees.GetAsync(r);
        var within = folders.SelectMany(f => f.Deep ? tree.Down(f.Id).Select(n => n.Id) : tree.Find(f.Id) is null ? [] : [f.Id]).Distinct(StringComparer.Ordinal);
        var rows = await r.QueryAsync<FileView>(
            $"SELECT {FileView.Columns} FROM {FileView.From} WHERE f.trash_id IS NULL AND f.kind = 'template' AND (f.id {"{IN ids}"} OR f.folder_id {"{IN within}"})",
            new { ids = JsonList.Of(fileIds), within = JsonList.Of(within) });
        return (IReadOnlyList<LibraryFileRef>)[.. rows.Select(f => Ref(tree, f, drafts: true)).OrderBy(f => NameKey.Fold(f.Path), StringComparer.Ordinal).ThenBy(f => f.Id, StringComparer.Ordinal)];
    }, ct);

    /// <inheritdoc cref="FileReader.HiddenProblemAsync"/>
    public Task<ApiException?> HiddenProblemAsync(IAccess access, string fileIdOrPath, CancellationToken ct = default) => db.ReadAsync(r => reader.HiddenProblemAsync(r, access, fileIdOrPath), ct);

    /// <summary>Warum sich diese Vorlage zurzeit nicht drucken lässt: stillgelegt, nie freigegeben oder zurückgenommen. <c>null</c>, wenn nichts dagegen spricht. Rechte prüft der Aufrufer.</summary>
    public Task<ApiException?> ProblemAsync(string fileId, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        if (await r.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @fileId AND trash_id IS NULL", new { fileId }) is not { } file) return CommonErrors.NotFound.Error();
        if (file.Retired) return LibraryErrors.Retired.With(("name", file.Name));
        return file.PublishedId is null ? await reader.NotPublishedAsync(r, file) : null;
    }, ct);

    /// <summary>Ein Ordner und alles darunter; leer, wenn es ihn nicht gibt.</summary>
    public Task<IReadOnlyList<string>> FoldersBelowAsync(string id, CancellationToken ct = default) =>
        db.ReadAsync(async r => (IReadOnlyList<string>)[.. (await trees.GetAsync(r)).Down(id).Select(n => n.Id)], ct);

    /// <summary>Pfade von Ordnern; gelöschte fehlen.</summary>
    public Task<IReadOnlyDictionary<string, string>> FolderPathsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var tree = await trees.GetAsync(r);
        return (IReadOnlyDictionary<string, string>)ids.Distinct(StringComparer.Ordinal).Where(id => tree.Find(id) is not null).ToDictionary(id => id, id => tree.PathOf(id), StringComparer.Ordinal);
    }, ct);

    /// <summary>Inhalt aus dem Zwischenspeicher oder der Datenbank. Eine Prüfsumme steht immer für denselben Inhalt.</summary>
    public async Task<byte[]> ContentAsync(string sha256, CancellationToken ct)
    {
        if (_cache.Get(sha256) is { } known) return known;
        var bytes = await contents.GetAsync(sha256, ct) ?? throw CommonErrors.NotFound.Error();
        _cache.Set(sha256, bytes, bytes.Length);
        return bytes;
    }

    private static LibraryFileRef Ref(LibraryTree tree, FileView file, bool drafts) => new()
    {
        Id = file.Id, Name = file.Name, FolderId = file.FolderId, Path = tree.PathOf(file.FolderId, file.Name), Kind = file.FileKind,
        Revision = drafts || file.PublishedNumber is null ? file.LatestNumber : file.PublishedNumber, PublishedRevision = file.PublishedNumber, Retired = file.Retired,
    };

    private sealed class ContentCache(long maxBytes) : ByteCache<byte[]>(maxBytes);

    private static class Cursor
    {
        public static string Write(string key, string id) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(SetzereiJson.Write(new[] { key, id }))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public static (string Key, string Id)? Read(string text)
        {
            try
            {
                var padded = text.Replace('-', '+').Replace('_', '/');
                var parts = SetzereiJson.Read<string[]>(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(padded.PadRight((padded.Length + 3) / 4 * 4, '='))));
                if (parts is [{ } key, { } id]) return (key, id);
            }
            catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException)
            {
                // fällt unten durch
            }
            throw CommonErrors.BadRequest.With(("name", "cursor"));
        }
    }
}

/// <summary>Zwischenspeicher mit begrenzter Größe; was am längsten nicht gebraucht wurde, geht zuerst.</summary>
internal class ByteCache<T>(long maxBytes) where T : class
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _order = new();
    private long _bytes;

    /// <summary>Belegte Bytes.</summary>
    public long Bytes
    {
        get
        {
            lock (_gate) return _bytes;
        }
    }

    public T? Get(string key, DateTimeOffset? now = null)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var node)) return null;
            if (node.Value.Until is { } until && now >= until)
            {
                Remove(node);
                return null;
            }
            _order.Remove(node);
            _order.AddFirst(node);
            return node.Value.Value;
        }
    }

    public void Set(string key, T value, long size, DateTimeOffset? until = null)
    {
        if (size > maxBytes / 4) return; // ein einzelner Brocken soll nicht alles andere verdrängen
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var old)) Remove(old);
            _entries[key] = _order.AddFirst(new Entry(key, value, size, until));
            _bytes += size;
            while (_bytes > maxBytes) Remove(_order.Last!);
        }
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _order.Remove(node);
        _entries.Remove(node.Value.Key);
        _bytes -= node.Value.Size;
    }

    private sealed record Entry(string Key, T Value, long Size, DateTimeOffset? Until);
}
