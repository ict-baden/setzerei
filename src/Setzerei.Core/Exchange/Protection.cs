// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Library;

namespace Setzerei.Core.Exchange;

/// <summary>Schreibschutz für alles, was ein Abgleich hier angelegt hat; er gilt, solange es die Quelle gibt und sie ihn verlangt.</summary>
internal sealed class SyncProtection : ILibraryProtection
{
    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, LibraryProtection>> FoldersAsync(DbSession session, IReadOnlyCollection<string> folderIds)
    {
        if (folderIds.Count == 0) return new Dictionary<string, LibraryProtection>();
        var rows = await session.QueryAsync<Row>(
            "SELECT i.local_id, s.id, s.name FROM exchange_items i JOIN exchange_sources s ON s.id = i.source_id WHERE i.kind = 'folder' AND i.passage = 0 AND s.protect = 1 AND i.local_id {IN ids}", new { ids = JsonList.Of(folderIds) });
        return rows.DistinctBy(r => r.LocalId).ToDictionary(r => r.LocalId, r => new LibraryProtection(r.Id, r.Name), StringComparer.Ordinal);
    }

    /// <inheritdoc/>
    public async Task<LibraryProtection?> FileAsync(DbSession session, string fileId, string? folderId)
    {
        var row = await session.FirstAsync<Row>(
            """
            SELECT i.local_id, s.id, s.name FROM exchange_items i JOIN exchange_sources s ON s.id = i.source_id
            WHERE s.protect = 1 AND ((i.kind = 'file' AND i.local_id = @fileId) OR (i.kind = 'folder' AND i.passage = 0 AND i.local_id = @folderId))
            """, new { fileId, folderId = folderId ?? "" });
        return row is null ? null : new LibraryProtection(row.Id, row.Name);
    }

    /// <inheritdoc/>
    public ApiException Refusal(LibraryProtection protection, string name) => ExchangeErrors.Protected.With(("name", name), ("source", protection.SourceName));

    private sealed class Row
    {
        public string LocalId { get; set; } = "";
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }
}

/// <summary>Fassungen, an denen der Abgleich Änderungen hier erkennt, räumt niemand weg.</summary>
internal sealed class SyncRevisionUse : IRevisionUse
{
    /// <inheritdoc/>
    public async Task<IReadOnlyCollection<string>> InUseAsync(DbSession session, IReadOnlyCollection<string> revisionIds) =>
        [.. await session.QueryAsync<string>("SELECT local_revision_id FROM exchange_items WHERE local_revision_id {IN ids}", new { ids = JsonList.Of(revisionIds) })];
}

/// <summary>
/// Was ein anderer Server hier schon gesehen haben kann, behält seinen Inhalt unter seiner Nummer. Ohne Ablauf ist jedes Speichern am Netzlaufwerk
/// sofort freigegeben; verschmölze ein späteres mit einem geholten, stünde dieselbe Nummer auf beiden Servern für Verschiedenes.
/// </summary>
internal sealed class OfferedRevisionUse(LibraryTrees trees) : IRevisionUse
{
    /// <inheritdoc/>
    public async Task<IReadOnlyCollection<string>> InUseAsync(DbSession session, IReadOnlyCollection<string> revisionIds)
    {
        var readers = await session.QueryAsync<PartnerRow>("SELECT * FROM exchange_partners WHERE last_used_at IS NOT NULL");
        if (readers.Count == 0) return [];
        var offered = await session.QueryAsync<Row>(
            "SELECT v.id, v.published_at, f.folder_id FROM library_revisions v JOIN library_files f ON f.id = v.file_id WHERE v.published_at IS NOT NULL AND v.id {IN ids}", new { ids = JsonList.Of(revisionIds) });
        if (offered.Count == 0) return [];
        var tree = await trees.GetAsync(session);
        return [.. offered.Where(o => readers.Any(p => p.LastUsedAt >= o.PublishedAt && (p.FolderIds is not { } folders || tree.Up(o.FolderId).Any(n => folders.Contains(n.Id))))).Select(o => o.Id)];
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public DateTimeOffset PublishedAt { get; set; }
        public string? FolderId { get; set; }
    }
}
