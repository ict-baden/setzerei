// SPDX-License-Identifier: MIT
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Gefundene Datei der Ablage, auf die eine Vorlage verweist.</summary>
internal sealed record AssetRef(string FileId, string Name, string ContentSha256, long Size, string? FolderId = null);

/// <summary>
/// Findet Dateien der Ablage zu Pfaden aus Vorlagen. Es gelten die Rechte dessen, für den gedruckt oder angezeigt wird; was er nicht lesen
/// darf, fehlt für ihn. Veröffentlichtes druckt mit veröffentlichten Bildern und Daten, nie mit Entwürfen davon.
/// </summary>
internal sealed class LibraryAssets(Db db, LibraryTrees trees, IContentStore contents, IApprovalGate? gate = null)
{
    public Task<LibraryTree> TreeAsync(CancellationToken ct) => db.ReadAsync(trees.GetAsync, ct);

    /// <summary>
    /// Macht aus einem Pfad der Vorlage die Teile ab der Wurzel der Ablage; <c>null</c>, wenn er aus ihr hinausführt (absolut, anderer
    /// Rechner, Adresse, Gerät, zu viele <c>..</c>).
    /// </summary>
    public static IReadOnlyList<string>? Normalize(LibraryTree tree, string? folderId, string path)
    {
        var text = path.Trim();
        if (text.Length == 0 || text[0] is '/' or '\\' or '~' || text.Contains(':') || text.Any(char.IsControl)) return null;
        var parts = folderId is null ? [] : tree.PathOf(folderId).Split('/').ToList();
        foreach (var part in text.Split('/', '\\').Select(p => p.Trim()))
        {
            if (part is "" or ".") continue;
            if (part != "..") parts.Add(part);
            else if (parts.Count == 0) return null;
            else parts.RemoveAt(parts.Count - 1);
        }
        return parts;
    }

    /// <summary>Datei zu Pfadteilen ab der Wurzel.</summary>
    /// <param name="tree">Ordner.</param>
    /// <param name="parts">Ordnernamen und Dateiname.</param>
    /// <param name="access">Handelnder; <c>null</c> prüft nur, ob es die Datei gibt.</param>
    /// <param name="use">Drucken oder anzeigen.</param>
    /// <param name="drafts">Auch Entwürfe, soweit der Handelnde sie sehen darf.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<AssetRef?> FindAsync(LibraryTree tree, IReadOnlyList<string> parts, IAccess? access, TemplateUse use, bool drafts, CancellationToken ct)
    {
        if (parts.Count == 0 || !tree.TryResolve(parts.Take(parts.Count - 1), out var folderId)) return null;
        if (access is not null && !access.HasFolder(folderId, FolderRight.Read) && !access.HasFolder(folderId, FolderRight.Print)) return null;
        var latest = access is null || (drafts && access.HasFolder(folderId, FolderRight.ReadDrafts));
        var row = await db.ReadAsync(r => r.FirstAsync<Row>(
            $"""
            SELECT f.id AS file_id, f.name, f.retired, v.content_sha256, v.size FROM library_files f JOIN library_revisions v ON v.id = {(latest ? "f.latest_id" : "f.published_id")}
            WHERE f.place = @place AND f.name_key = @key
            """, new { place = LibraryNames.Place(folderId), key = NameKey.Of(parts[^1]) }), ct);
        return row is null || (row.Retired && use == TemplateUse.Print) ? null : new AssetRef(row.FileId, row.Name, row.ContentSha256, row.Size, folderId);
    }

    /// <summary>Datei zu einem Pfad der Vorlage, wie sie jetzt gedruckt würde, ohne Rücksicht auf Rechte.</summary>
    public async Task<TemplateFileLink> LinkAsync(LibraryTree tree, IReadOnlyList<string> parts, string path, CancellationToken ct)
    {
        var none = new TemplateFileLink(path, null, null, null, null, null, 0, null);
        if (parts.Count == 0 || !tree.TryResolve(parts.Take(parts.Count - 1), out var folderId)) return none;
        var file = await db.ReadAsync(r => r.FirstAsync<FileView>($"SELECT {FileView.Columns} FROM {FileView.From} WHERE f.place = @place AND f.name_key = @key", new { place = LibraryNames.Place(folderId), key = NameKey.Of(parts[^1]) }), ct);
        if (file is null) return none;
        var draft = file.LatestId == file.PublishedId ? null : file.LatestNumber;
        return file.PublishedId is null || file.Retired
            ? new TemplateFileLink(path, file.Id, folderId, file.Name, null, null, 0, draft)
            : new TemplateFileLink(path, file.Id, folderId, file.Name, file.PublishedNumber, file.PublishedContent, file.PublishedSize ?? 0, draft);
    }

    /// <summary>Mit der Freigabe festgehaltene Dateien einer Revision nach ihrem Pfad in der Vorlage; <c>null</c>, wenn keine festgehalten sind.</summary>
    public async Task<IReadOnlyDictionary<string, ApprovedFile>?> ApprovedAsync(string revisionId, CancellationToken ct) => gate is null ? null : await db.ReadAsync(r => gate.ApprovedFilesAsync(r, revisionId), ct);

    /// <summary>Für den Ordner gilt ein Freigabeablauf.</summary>
    public async Task<bool> IsGovernedAsync(string? folderId, CancellationToken ct) => gate is not null && await db.ReadAsync(r => gate.WorkflowOfAsync(r, folderId), ct) is not null;

    /// <summary>Inhalt einer gefundenen Datei.</summary>
    public async Task<byte[]> ReadAsync(AssetRef asset, CancellationToken ct) =>
        await contents.GetAsync(asset.ContentSha256, ct) ?? throw new FileNotFoundException(null, asset.Name);

    private sealed class Row
    {
        public string FileId { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Retired { get; set; }
        public string ContentSha256 { get; set; } = "";
        public long Size { get; set; }
    }
}
