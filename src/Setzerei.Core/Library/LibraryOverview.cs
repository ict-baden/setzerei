// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Angaben über die Ablage als Ganzes.</summary>
internal sealed class LibraryOverview(Db db, LibraryTrees trees, ISettings settings, IContentStore contents, ContentIntake intake)
{
    /// <summary>Regeln der Ablage für Oberfläche und Programme.</summary>
    public async Task<LibraryInfo> InfoAsync(IAccess access, CancellationToken ct = default)
    {
        var (library, fonts) = (await settings.GetAsync<LibrarySettings>(ct), await settings.GetAsync<LibraryFontSettings>(ct));
        var tree = await db.ReadAsync(trees.GetAsync, ct);
        var folder = LibraryNames.Split(fonts.Folder) is { Length: > 0 } parts && tree.TryResolve(parts, out var id) && access.HasFolder(id, FolderRight.See) ? id : null;
        return new LibraryInfo(library.Versioning, library.Numbering, library.CommentRequired, intake.MaxBytes(library), library.Extensions, library.TrashDays, folder);
    }

    /// <summary>Belegter Speicher; zählt alles, unabhängig von Ordnerrechten.</summary>
    public async Task<LibraryUsage> UsageAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsStorage);
        var stored = await contents.UsageAsync(ct);
        return await db.ReadAsync(async r =>
        {
            var row = (await r.FirstAsync<Row>(
                """
                SELECT (SELECT COUNT(*) FROM library_files WHERE trash_id IS NULL) AS files,
                    (SELECT COUNT(*) FROM library_revisions v JOIN library_files f ON f.id = v.file_id WHERE f.trash_id IS NULL) AS revisions,
                    (SELECT COALESCE(SUM(v.size), 0) FROM library_files f JOIN library_revisions v ON v.id = f.latest_id WHERE f.trash_id IS NULL) AS latest_bytes,
                    (SELECT COALESCE(SUM(size), 0) FROM (SELECT v.content_sha256, MAX(v.size) AS size FROM library_revisions v JOIN library_files f ON f.id = v.file_id WHERE f.trash_id IS NULL GROUP BY v.content_sha256) live) AS revision_bytes,
                    (SELECT COUNT(*) FROM library_files WHERE trash_id IS NOT NULL) AS trash_files,
                    (SELECT COALESCE(SUM(size), 0) FROM (SELECT v.content_sha256, MAX(v.size) AS size FROM library_revisions v JOIN library_files f ON f.id = v.file_id WHERE f.trash_id IS NOT NULL GROUP BY v.content_sha256) gone) AS trash_bytes
                """))!;
            return new LibraryUsage((int)row.Files, (int)row.Revisions, row.LatestBytes, row.RevisionBytes, (int)row.TrashFiles, row.TrashBytes, stored.Objects, stored.Bytes);
        }, ct);
    }

    private sealed class Row
    {
        public long Files { get; set; }
        public long Revisions { get; set; }
        public long LatestBytes { get; set; }
        public long RevisionBytes { get; set; }
        public long TrashFiles { get; set; }
        public long TrashBytes { get; set; }
    }
}

/// <summary>Zähler der Ablage.</summary>
internal sealed class LibraryMetrics(Db db) : IMetricSource
{
    public async Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        var (files, revisions, locks, trash) = await db.ReadAsync(async r => (await r.ScalarAsync<long>("SELECT COUNT(*) FROM library_files WHERE trash_id IS NULL"), await r.ScalarAsync<long>("SELECT COUNT(*) FROM library_revisions"),
            await r.ScalarAsync<long>("SELECT COUNT(*) FROM library_checkouts"), await r.ScalarAsync<long>("SELECT COUNT(*) FROM library_trash")), ct);
        writer.Gauge("setzerei_library_files", "Files in the library", files).Gauge("setzerei_library_revisions", "Revisions of all files", revisions)
            .Gauge("setzerei_library_checked_out_files", "Files currently checked out", locks).Gauge("setzerei_library_trash_entries", "Entries in the trash", trash);
    }
}

/// <summary>Meldet, wenn der eingestellte Schriftordner fehlt.</summary>
internal sealed class LibraryNotices(Db db, LibraryTrees trees, ISettings settings) : INoticeSource
{
    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        if (!context.Access.Has(Permissions.OperationsSettings)) return [];
        var folder = (await settings.GetAsync<LibraryFontSettings>(ct)).Folder;
        var parts = LibraryNames.Split(folder);
        if (parts.Length == 0 || (await db.ReadAsync(trees.GetAsync, ct)).TryResolve(parts, out _)) return [];
        return [new Notice("library.fontFolder", NoticeSeverity.Warning, "library.notice.fontFolderMissing") { Args = new Dictionary<string, object?> { ["path"] = folder } }];
    }
}
