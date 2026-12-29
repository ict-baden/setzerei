// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;

namespace Setzerei.Core.Approval;

/// <summary>Was eine Fassung kurz vor der Entscheidung aus der Ablage holte, und der Ordner, ab dem ihre Pfade galten.</summary>
internal sealed record CapturedFiles(string? FolderId, IReadOnlyList<TemplateFileLink> Files)
{
    /// <summary>Kennzahl aus Pfaden und Inhalten. Ist sie beim Entscheiden eine andere als beim Ansehen, liegt inzwischen etwas anderes in der Ablage.</summary>
    public string Stamp => StampOf(Files);

    /// <summary>Kennzahl dieser Dateien.</summary>
    public static string StampOf(IEnumerable<TemplateFileLink> files) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', files.Select(f => f.Path + '\t' + f.ContentSha256).Order(StringComparer.Ordinal).Distinct()))));
}

/// <summary>Zeile aus <c>approval_files</c>.</summary>
internal sealed class ApprovedFileRow
{
    public string Path { get; set; } = "";
    public string? FileId { get; set; }
    public string? Name { get; set; }
    public string? Revision { get; set; }
    public string? ContentSha256 { get; set; }
    public long Size { get; set; }
}

/// <summary>
/// Bilder und Daten, die zu einer Freigabe gehören. Eine Vorlage holt sie aus der Ablage; ohne sie festzuhalten, könnte eine Person allein
/// ändern, was auf einem freigegebenen Etikett steht, sobald die Datei in einem Ordner ohne Ablauf liegt.
/// </summary>
internal sealed class ApprovedFiles(Db db, WorkflowStore store, ITemplateGuard guard, IContentStore contents, Clock clock)
{
    private const int BatchSize = 100;

    /// <summary>Was die Fassung jetzt aus der Ablage holt. Öffnet die Vorlage, deshalb nie in einer Schreibtransaktion.</summary>
    public async Task<CapturedFiles?> CaptureAsync(string revisionId, CancellationToken ct)
    {
        var row = await db.ReadAsync(r => r.FirstAsync<RevisionRef>(
            "SELECT f.folder_id, f.kind, r.content_sha256 FROM library_revisions r JOIN library_files f ON f.id = r.file_id WHERE r.id = @revisionId", new { revisionId }), ct);
        if (row is null) return null;
        return new CapturedFiles(row.FolderId, (await ReadAsync(row, ct)).Files);
    }

    /// <summary>Hält die Dateien für eine Fassung fest; was vorher galt, wird ersetzt.</summary>
    public async Task StoreAsync(DbTx tx, string revisionId, CapturedFiles captured)
    {
        await tx.ExecuteAsync("DELETE FROM approval_files WHERE revision_id = @revisionId", new { revisionId });
        foreach (var (file, position) in captured.Files.DistinctBy(f => f.Path, StringComparer.Ordinal).Select((f, i) => (f, i)))
        {
            await tx.ExecuteAsync("INSERT INTO approval_files (revision_id, position, path, file_id, name, revision, content_sha256, size) VALUES (@revisionId, @position, @Path, @FileId, @Name, @Revision, @ContentSha256, @Size)",
                new { revisionId, position, file.Path, file.FileId, file.Name, file.Revision, file.ContentSha256, file.Size });
        }
        await tx.ExecuteOneAsync("UPDATE approval_states SET files_at = @now WHERE revision_id = @revisionId", new { revisionId, now = clock.UnixMs });
    }

    /// <summary>
    /// Holt nach, was ohne Entscheidung als freigegeben gilt: beim Einführen eines Ablaufs Übernommenes, Verschobenes und Freigaben aus einer
    /// älteren Fassung der Setzerei. Für sie gilt der Stand von jetzt.
    /// </summary>
    public async Task FillAsync(CancellationToken ct)
    {
        var after = "";
        while (true)
        {
            var open = await db.ReadAsync(r => r.QueryAsync<string>(
                $"""
                SELECT s.revision_id FROM approval_states s JOIN library_files f ON f.published_id = s.revision_id
                WHERE s.files_at IS NULL AND f.kind = 'template' AND s.revision_id > @after ORDER BY s.revision_id LIMIT {BatchSize}
                """, new { after }), ct);
            foreach (var id in open)
            {
                if (await CaptureAsync(id, ct) is not { } captured) continue;
                await db.WriteAsync(async tx =>
                {
                    await WorkflowStore.HoldAsync(tx);
                    // Inzwischen kann jemand entschieden oder die Vorlage verschoben haben.
                    var same = await tx.ScalarAsync<long>(
                        "SELECT COUNT(*) FROM approval_states s JOIN library_files f ON f.published_id = s.revision_id WHERE s.revision_id = @id AND s.files_at IS NULL AND COALESCE(f.folder_id, '') = @folder",
                        new { id, folder = captured.FolderId ?? "" });
                    if (same > 0) await StoreAsync(tx, id, captured);
                }, ct);
            }
            if (open.Count < BatchSize) return;
            after = open[^1];
        }
    }

    public static Task<IReadOnlyList<ApprovedFileRow>> RowsAsync(DbSession session, string revisionId) =>
        session.QueryAsync<ApprovedFileRow>("SELECT path, file_id, name, revision, content_sha256, size FROM approval_files WHERE revision_id = @revisionId ORDER BY position", new { revisionId });

    /// <summary>Für die Entscheidung und danach: was die Fassung mitbringt, was davon festgehalten ist und was sich seither geändert hat.</summary>
    public async Task<RevisionFiles> GetAsync(IAccess access, string revisionId, CancellationToken ct = default)
    {
        var (row, state, planned) = await db.ReadAsync(async r =>
        {
            var found = await r.FirstAsync<RevisionRef>("SELECT f.id AS file_id, f.folder_id, f.kind, f.published_id, r.content_sha256 FROM library_revisions r JOIN library_files f ON f.id = r.file_id WHERE r.id = @revisionId", new { revisionId })
                ?? throw CommonErrors.NotFound.Error();
            await FileReader.LoadAsync(r, access, found.FileId);
            if (found.PublishedId != revisionId && !access.HasFolder(found.FolderId, FolderRight.ReadDrafts)) throw CommonErrors.NotFound.Error();
            return (found, await ApprovalEngine.StateAsync(r, revisionId), (await ApprovalEngine.SchedulesAsync(r, revisionId)).Count > 0);
        }, ct);
        var now = await ReadAsync(row, ct);
        // Festgehaltenes gilt, solange die Fassung freigegeben ist oder ihre Freigabe bevorsteht; sonst wird beim Entscheiden neu festgehalten.
        var fixedAt = row.PublishedId == revisionId || planned ? state?.FilesAt : null;
        return await db.ReadAsync(async r =>
        {
            var (plan, tree) = (await store.PlanAsync(r), await store.TreeAsync(r));
            var kept = fixedAt is null ? null : (await RowsAsync(r, revisionId)).ToDictionary(f => f.Path, StringComparer.Ordinal);
            return new RevisionFiles
            {
                FixedAt = fixedAt, Stamp = CapturedFiles.StampOf(now.Files),
                Files =
                [
                    .. now.Files.DistinctBy(f => f.Path, StringComparer.Ordinal).Select(f =>
                    {
                        var old = kept?.GetValueOrDefault(f.Path);
                        return new RevisionFile
                        {
                            Path = f.Path, FileId = f.FileId is not null && access.HasFolder(f.FolderId, FolderRight.See) ? f.FileId : null, Fixed = old?.Revision, Current = f.Revision, Draft = access.HasFolder(f.FolderId, FolderRight.ReadDrafts) ? f.Draft : null,
                            Changed = old is not null && old.ContentSha256 != f.ContentSha256, Governed = f.FileId is not null && plan.Of(tree, f.FolderId) is not null,
                        };
                    }),
                ],
                ValuePaths = [.. now.ValuePaths.Select(p => new RevisionValuePath(p.Path, plan.Of(tree, p.FolderId) is not null)).Distinct()],
                Connections = now.Connections,
            };
        }, ct);
    }

    private async Task<TemplateLinks> ReadAsync(RevisionRef row, CancellationToken ct) =>
        EnumText.Parse<LibraryFileKind>(row.Kind) == LibraryFileKind.Template && await contents.GetAsync(row.ContentSha256, ct) is { } content ? await guard.LinksAsync(content, row.FolderId, ct) : TemplateLinks.None;

    private sealed class RevisionRef
    {
        public string FileId { get; set; } = "";
        public string? FolderId { get; set; }
        public string Kind { get; set; } = "";
        public string? PublishedId { get; set; }
        public string ContentSha256 { get; set; } = "";
    }
}
