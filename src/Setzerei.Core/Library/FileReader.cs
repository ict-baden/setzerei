// SPDX-License-Identifier: MIT
using System.Text;
using Dapper;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Wo eine Dateiliste sucht.</summary>
/// <param name="FolderId">Ordner; <c>null</c> = Wurzel.</param>
/// <param name="Deep">Auch alles darunter.</param>
/// <param name="Content">Der Suchtext gilt auch für Texte, Barcodes, Bilder und Variablen in den Vorlagen.</param>
public sealed record FileScope(string? FolderId, bool Deep, bool Content);

/// <summary>Wert, der in einem Feld der Dateien vorkommt, für Filter.</summary>
/// <param name="Value">Wert für den Filter.</param>
/// <param name="Label">Anzeigename, wenn er vom Wert abweicht.</param>
/// <param name="LabelKey">Sprachschlüssel eines mitgelieferten Eintrags; er gilt dann statt des Namens.</param>
/// <param name="Count">Dateien damit.</param>
public sealed record LibraryFacet(string Value, string? Label, string? LabelKey, long Count);

/// <summary>
/// Liest Dateien so, wie der Handelnde sie sehen darf: ohne <see cref="FolderRight.ReadDrafts"/> gibt es nur, was veröffentlicht ist, und
/// nur mit den Angaben der veröffentlichten Revision.
/// </summary>
internal sealed class FileReader(LibraryTrees trees, IApprovalGate? gate = null)
{
    private const int HitsPerFile = 5;

    /// <summary>Eine Seite Dateien.</summary>
    public async Task<Page<FileItem>> ListAsync(DbSession session, IAccess access, ListQuery query, FileScope scope)
    {
        var (tree, draft, filters, terms, where, args) = await PrepareAsync(session, access, query, scope);
        var page = await LibrarySearch.Files(draft).PageAsync<FileView>(session, query with { Text = null, Filters = filters }, where, args);
        var items = await MapAsync(session, access, tree, page.Items);
        if (scope.Content && terms.Count > 0) items = await HitsAsync(session, items, terms);
        return new Page<FileItem>(items, page.Next, page.Total);
    }

    /// <summary>Welche Werte eines Feldes in den Dateien vorkommen, häufigste zuerst. Der Suchtext gilt hier dem Wert, nicht der Datei.</summary>
    public async Task<IReadOnlyList<LibraryFacet>> FacetAsync(DbSession session, IAccess access, ListQuery query, FileScope scope, string field)
    {
        var search = query.Text?.Trim();
        // Das Feld selbst schränkt nicht ein, sonst ließe sich nichts dazuwählen. Mit ihm prüft PrepareAsync aber das Leserecht.
        var inside = LibrarySearch.IsInside(field);
        var (_, draft, filters, _, where, args) = await PrepareAsync(session, access, query with { Text = null, Filters = [.. query.Filters.Where(f => f.Field != field)] }, scope, inside);
        if (LibrarySearch.FacetOf(field, draft) is not { } facet) throw CommonErrors.BadRequest.With(("part", "facet"), ("name", field));
        var (condition, parameters) = LibrarySearch.Files(draft).Condition(query with { Text = null, Filters = filters }, where, args);
        if (!string.IsNullOrEmpty(search))
        {
            parameters.Add("facet", Like.Contains(search));
            condition += $" AND {{FOLD {facet.Label}}} LIKE @facet ESCAPE '\\'";
        }
        var rows = await session.QueryAsync<FacetRow>(
            $"SELECT {facet.Value} AS value, MAX({facet.Label}) AS label, MAX({facet.LabelKey}) AS label_key, COUNT(DISTINCT f.id) AS count FROM {FileView.From} JOIN {facet.Join} WHERE {condition} AND {facet.Value} <> '' GROUP BY {facet.Value} ORDER BY COUNT(DISTINCT f.id) DESC, {facet.Value} LIMIT 100", parameters);
        return [.. rows.Select(r => new LibraryFacet(r.Value, r.Label == r.Value ? null : r.Label, r.LabelKey, r.Count))];
    }

    private async Task<(LibraryTree Tree, string Draft, List<ListFilter> Filters, IReadOnlyList<string> Terms, string Where, DynamicParameters Args)> PrepareAsync(DbSession session, IAccess access, ListQuery query, FileScope scope, bool inside = false)
    {
        var tree = await trees.GetAsync(session);
        if (scope.FolderId is not null && tree.Find(scope.FolderId) is null) throw CommonErrors.NotFound.Error();
        if (!scope.Deep) access.RequireFolder(scope.FolderId, FolderRight.See);
        else if (scope.FolderId is not null && !access.HasFolder(scope.FolderId, FolderRight.See) && !access.IsPassage(scope.FolderId)) throw CommonErrors.NotFound.Error();
        var (where, args) = Visible(access);
        if (!scope.Deep)
        {
            where += " AND f.place = @place";
            args.Add("place", LibraryNames.Place(scope.FolderId));
        }
        else if (scope.FolderId is not null)
        {
            where += " AND f.folder_id {IN within}";
            args.Add("within", JsonList.Of(tree.Down(scope.FolderId).Select(n => n.Id)));
        }
        var (terms, conditions) = LibrarySearch.Parse(query.Text);
        var filters = LibrarySearch.Normalize([.. query.Filters, .. conditions]).ToList();
        var draft = access.Folders(FolderRight.ReadDrafts).Sql("f.folder_id", "drafts").Condition;
        for (var i = 0; i < terms.Count; i++)
        {
            args.Add($"term{i}", Like.Contains(terms[i]));
            where += $"""
                 AND (f.name_key LIKE @term{i} ESCAPE '\' OR {"{FOLD COALESCE(f.description, '')}"} LIKE @term{i} ESCAPE '\'
                    OR EXISTS (SELECT 1 FROM library_tags t WHERE t.target_kind = 'file' AND t.target_id = f.id AND t.name_key LIKE @term{i} ESCAPE '\')
                """;
            if (scope.Content) where += $" OR EXISTS (SELECT 1 FROM library_index i WHERE i.content_sha256 = (CASE WHEN {draft} THEN l.content_sha256 ELSE p.content_sha256 END) AND i.search LIKE @term{i} ESCAPE '\\')";
            where += ")";
        }
        // Inhalte findet nur, wer sie auch lesen darf.
        if (inside || (scope.Content && terms.Count > 0) || filters.Any(f => LibrarySearch.IsInside(f.Field)))
        {
            var (condition, value) = access.Folders(FolderRight.Read).Sql("f.folder_id", "readable");
            where += $" AND {condition}";
            args.Add("readable", value);
        }
        return (tree, draft, filters, terms, where, args);
    }

    /// <summary>Bedingung für sichtbare Dateien. Stillgelegte sieht nur, wer auch Entwürfe sieht: Alle anderen brauchen sie nicht mehr.</summary>
    public static (string Where, DynamicParameters Args) Visible(IAccess access)
    {
        var args = new DynamicParameters();
        var (see, seeIds) = access.Folders(FolderRight.See).Sql("f.folder_id", "visible");
        var (draft, draftIds) = access.Folders(FolderRight.ReadDrafts).Sql("f.folder_id", "drafts");
        args.Add("visible", seeIds);
        args.Add("drafts", draftIds);
        return ($"f.trash_id IS NULL AND {see} AND ((f.published_id IS NOT NULL AND f.retired = 0) OR {draft})", args);
    }

    /// <summary>Eine sichtbare Datei oder 404.</summary>
    public static async Task<FileView> LoadAsync(DbSession session, IAccess access, string id)
    {
        var file = await session.FirstAsync<FileView>($"SELECT {FileView.Columns} FROM {FileView.From} WHERE f.id = @id AND f.trash_id IS NULL", new { id });
        if (file is not null && IsVisible(access, file)) return file;
        // Wer eine stillgelegte Vorlage von früher kennt, soll den Grund erfahren statt „gibt es nicht“.
        throw file is { Retired: true, PublishedId: not null } && access.HasFolder(file.FolderId, FolderRight.See) ? LibraryErrors.Retired.With(("name", file.Name)) : CommonErrors.NotFound.Error();
    }

    /// <summary>Sieht der Handelnde die Datei überhaupt? Wie <see cref="Visible"/>.</summary>
    public static bool IsVisible(IAccess access, FileRow file) => access.HasFolder(file.FolderId, FolderRight.See) && (file is { PublishedId: not null, Retired: false } || access.HasFolder(file.FolderId, FolderRight.ReadDrafts));

    /// <summary>Datei zu Kennung oder Pfad; bei Vorlagen darf die Endung fehlen.</summary>
    public async Task<FileView> FindAsync(DbSession session, IAccess access, string idOrPath) => await LoadAsync(session, access, await ResolveAsync(session, idOrPath));

    /// <summary>
    /// Warum eine Vorlage nicht druckt, die für den Handelnden sonst „nicht vorhanden“ ist: Ihr fehlt die Freigabe, oder sie ist zurückgenommen.
    /// Das erfährt nur, wer im Ordner drucken darf; sonst <c>null</c>.
    /// </summary>
    public async Task<ApiException?> HiddenProblemAsync(DbSession session, IAccess access, string idOrPath)
    {
        string id;
        try { id = await ResolveAsync(session, idOrPath); } catch (ApiException ex) when (ex.Code == CommonErrors.NotFound.Code) { return null; }
        return await session.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @id AND trash_id IS NULL AND kind = 'template' AND published_id IS NULL AND retired = 0", new { id }) is { } file
            && access.HasFolder(file.FolderId, FolderRight.Print) ? await NotPublishedAsync(session, file) : null;
    }

    private async Task<string> ResolveAsync(DbSession session, string idOrPath)
    {
        if (Ids.IsValid(idOrPath) && await session.ScalarAsync<long>("SELECT COUNT(*) FROM library_files WHERE id = @idOrPath AND trash_id IS NULL", new { idOrPath }) > 0) return idOrPath;
        var parts = LibraryNames.Split(idOrPath);
        var tree = await trees.GetAsync(session);
        if (parts.Length == 0 || !tree.TryResolve(parts[..^1], out var folderId)) throw CommonErrors.NotFound.Error();
        foreach (var name in new[] { parts[^1], parts[^1] + LibraryNames.TemplateExtension })
        {
            if (await session.ScalarAsync<string>("SELECT id FROM library_files WHERE place = @place AND name_key = @key", new { place = LibraryNames.Place(folderId), key = NameKey.Of(name) }) is { } id) return id;
        }
        throw CommonErrors.NotFound.Error();
    }

    /// <summary>
    /// Die gewünschte Revision, oder ein Fehler mit dem Grund – nie stillschweigend eine andere. Ohne Angabe die neueste, die der Handelnde
    /// sehen darf; <c>latest</c>, <c>published</c>, eine Nummer oder eine Kennung ausdrücklich.
    /// </summary>
    public async Task<RevisionRow> RevisionAsync(DbSession session, IAccess access, FileRow file, string? wanted)
    {
        var drafts = access.HasFolder(file.FolderId, FolderRight.ReadDrafts);
        wanted = string.IsNullOrWhiteSpace(wanted) ? drafts ? "latest" : "published" : wanted.Trim();
        string? id = null;
        if (wanted.Equals("latest", StringComparison.OrdinalIgnoreCase)) id = file.LatestId;
        else if (wanted.Equals("published", StringComparison.OrdinalIgnoreCase)) id = file.PublishedId ?? throw await NotPublishedAsync(session, file);
        else if (Ids.IsValid(wanted)) id = wanted;
        RevisionRow? revision = null;
        if (id is not null) revision = await session.FirstAsync<RevisionRow>("SELECT * FROM library_revisions WHERE id = @id AND file_id = @fileId", new { id, fileId = file.Id });
        else if (RevisionRow.TryParse(wanted, out var major, out var minor))
            revision = await session.FirstAsync<RevisionRow>("SELECT * FROM library_revisions WHERE file_id = @fileId AND major = @major AND minor = @minor", new { fileId = file.Id, major, minor });
        if (!drafts && (revision is null || !await IsReleasedAsync(session, file, revision))) throw LibraryErrors.DraftsForbidden.With(("name", file.Name), ("revision", wanted));
        return revision ?? throw LibraryErrors.RevisionNotFound.With(("name", file.Name), ("revision", wanted));
    }

    /// <summary>Warum es keine veröffentlichte Revision gibt; mit einem Ablauf der Grund aus der Freigabe, etwa eine Rücknahme.</summary>
    public async Task<ApiException> NotPublishedAsync(DbSession session, FileRow file)
    {
        // Gab es schon eine, sagt die jüngste davon, warum sie nicht mehr gilt, auch wenn es inzwischen einen neuen Entwurf gibt.
        var last = await session.FirstAsync<RevisionRow>("SELECT * FROM library_revisions WHERE file_id = @Id AND published_at IS NOT NULL ORDER BY major DESC, minor DESC LIMIT 1", new { file.Id }) ?? await FileService.LatestAsync(session, file);
        var reason = gate is null ? null : await gate.WithdrawnAsync(session, RevisionWriter.RefOf(file, last), true);
        return reason is null ? LibraryErrors.NotPublished.With(("name", file.Name)) : new ApiException(LibraryErrors.NotPublished.Status, reason.Code, reason.Key, reason.Args);
    }

    /// <summary>
    /// Kein Entwurf: die veröffentlichte Revision, in Ordnern ohne Ablauf auch frühere veröffentlichte. In Ordnern mit Ablauf gilt nur die
    /// jeweils veröffentlichte; eine abgelöste soll niemand mehr benutzen.
    /// </summary>
    public async Task<bool> IsReleasedAsync(DbSession session, FileRow file, RevisionRow revision) =>
        revision.Id == file.PublishedId || (revision.PublishedAt is not null && (gate is null || await gate.WorkflowOfAsync(session, file.FolderId) is null));

    /// <summary>Zeilen zu Antworten.</summary>
    public async Task<IReadOnlyList<FileItem>> MapAsync(DbSession session, IAccess access, LibraryTree tree, IReadOnlyList<FileView> files)
    {
        if (files.Count == 0) return [];
        var tags = await TagsAsync(session, "file", files.Select(f => f.Id));
        var shown = files.Select(f => access.HasFolder(f.FolderId, FolderRight.ReadDrafts) ? f.LatestId : f.PublishedId!).ToList();
        var states = gate is null ? null : await gate.StatesAsync(session, shown);
        return [.. files.Select((f, i) => Map(access, tree, f, [.. tags[f.Id]], states?.GetValueOrDefault(shown[i])))];
    }

    /// <summary>Stand der Freigabe je Revision; Revisionen ohne Ablauf fehlen.</summary>
    public async Task<IReadOnlyDictionary<string, ApprovalState>> StatesAsync(DbSession session, IReadOnlyCollection<string> revisionIds) =>
        gate is null ? new Dictionary<string, ApprovalState>() : await gate.StatesAsync(session, revisionIds);

    public static async Task<ILookup<string, string>> TagsAsync(DbSession session, string kind, IEnumerable<string> ids) =>
        (await session.QueryAsync<TagRow>("SELECT target_id, name FROM library_tags WHERE target_kind = @kind AND target_id {IN ids} ORDER BY name_key", new { kind, ids = JsonList.Of(ids) })).ToLookup(t => t.TargetId, t => t.Name);

    /// <summary>Sperre in der Form der API.</summary>
    public static FileLock? LockOf(IAccess access, string? ownerId, string? owner, DateTimeOffset? since, DateTimeOffset? saved) =>
        since is { } at ? new FileLock(PrincipalRef.FromColumn(owner), at, ownerId == OwnerId(access.Actor), ownerId == OwnerId(access.Actor) ? saved : null) : null;

    /// <summary>Kennung dessen, der auscheckt; der Server selbst zählt als einer.</summary>
    public static string OwnerId(Actor actor) => actor.Id ?? "system";

    /// <summary>Schwerster Befund aus der gespeicherten Liste.</summary>
    public static TemplateIssueSeverity? WorstOf(string? issues) => issues is null or "[]" ? null : IssuesOf(issues).Select(i => (TemplateIssueSeverity?)i.Severity).Max();

    /// <summary>Gespeicherte Befunde.</summary>
    public static IReadOnlyList<TemplateIssue> IssuesOf(string? issues) => string.IsNullOrEmpty(issues) ? [] : SetzereiJson.Read<List<TemplateIssue>>(issues) ?? [];

    private static FileItem Map(IAccess access, LibraryTree tree, FileView f, IReadOnlyList<string> tags, ApprovalState? state)
    {
        var drafts = access.HasFolder(f.FolderId, FolderRight.ReadDrafts);
        return new FileItem
        {
            Id = f.Id, FolderId = f.FolderId, Name = f.Name, Path = tree.PathOf(f.FolderId, f.Name), Kind = f.FileKind, Description = f.Description, Tags = tags,
            RevisionId = drafts ? f.LatestId : f.PublishedId!, Revision = drafts ? f.LatestNumber : f.PublishedNumber!, PublishedRevision = f.PublishedNumber,
            Size = drafts ? f.LatestSize : f.PublishedSize ?? 0, ContentSha256 = drafts ? f.LatestContent : f.PublishedContent ?? "",
            Width = drafts ? f.LatestWidth : f.PublishedWidth, Height = drafts ? f.LatestHeight : f.PublishedHeight,
            Retired = f.Retired, CheckedOut = LockOf(access, f.LockId, f.LockOwner, f.LockSince, f.LockSaved), State = state, Issue = WorstOf(drafts ? f.LatestIssues : f.PublishedIssues),
            CreatedAt = f.CreatedAt, CreatedBy = PrincipalRef.FromColumn(f.CreatedBy),
            // Wer keine Entwürfe sehen darf, erfährt auch nicht, dass gerade jemand daran arbeitet.
            UpdatedAt = drafts ? f.UpdatedAt : f.PublishedTime ?? f.CreatedAt, UpdatedBy = PrincipalRef.FromColumn(drafts ? f.UpdatedBy : f.PublishedName), Version = f.Version,
        };
    }

    private static async Task<IReadOnlyList<FileItem>> HitsAsync(DbSession session, IReadOnlyList<FileItem> items, IReadOnlyList<string> terms)
    {
        var args = new DynamicParameters();
        args.Add("contents", JsonList.Of(items.Select(i => i.ContentSha256).Distinct()));
        for (var i = 0; i < terms.Count; i++) args.Add($"term{i}", Like.Contains(terms[i]));
        var any = string.Join(" OR ", terms.Select((_, i) => $"search LIKE @term{i} ESCAPE '\\'"));
        var hits = (await session.QueryAsync<HitRow>($"SELECT content_sha256, kind, name, value FROM library_index WHERE content_sha256 {{IN contents}} AND ({any}) ORDER BY content_sha256, number LIMIT 5000", args)).ToLookup(h => h.ContentSha256);
        return [.. items.Select(i => i with { Hits = [.. hits[i.ContentSha256].Take(HitsPerFile).Select(h => new ContentHit(h.Kind, h.Name, h.Value))] })];
    }

    private sealed class TagRow
    {
        public string TargetId { get; set; } = "";
        public string Name { get; set; } = "";
    }

    private sealed class FacetRow
    {
        public string Value { get; set; } = "";
        public string Label { get; set; } = "";
        public string? LabelKey { get; set; }
        public long Count { get; set; }
    }

    private sealed class HitRow
    {
        public string ContentSha256 { get; set; } = "";
        public string Kind { get; set; } = "";
        public string? Name { get; set; }
        public string Value { get; set; } = "";
    }
}
