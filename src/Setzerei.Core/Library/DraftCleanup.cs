// SPDX-License-Identifier: MIT
using Setzerei.Core.Approval;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Regel für das Aufräumen von Entwürfen.</summary>
public sealed record DraftRule
{
    /// <summary>So viele unveröffentlichte Revisionen je Datei bleiben immer.</summary>
    public int Keep { get; init; }

    /// <summary>Jüngere bleiben auch darüber hinaus, in Tagen.</summary>
    public int Days { get; init; }
}

/// <summary>Datei, aus der das Aufräumen Revisionen nähme.</summary>
/// <param name="File">Datei.</param>
/// <param name="Path">Pfad.</param>
/// <param name="Revisions">Nummern, älteste zuerst.</param>
/// <param name="Bytes">Größe dieser Revisionen.</param>
public sealed record DraftCleanupFile(NamedRef File, string Path, IReadOnlyList<string> Revisions, long Bytes);

/// <summary>Was das Aufräumen täte oder getan hat.</summary>
public sealed record DraftCleanupResult
{
    /// <summary>Angewandte Regel.</summary>
    public required DraftRule Rule { get; init; }

    /// <summary>Betroffene Dateien.</summary>
    public required int Files { get; init; }

    /// <summary>Revisionen.</summary>
    public required int Revisions { get; init; }

    /// <summary>Ihre Größe; gleiche Inhalte belegen den Platz nur einmal, frei wird also höchstens so viel.</summary>
    public required long Bytes { get; init; }

    /// <summary>Entwürfe, die die Regel träfe, aber noch gebraucht werden.</summary>
    public required int InUse { get; init; }

    /// <summary>Dateien mit den größten Mengen, höchstens hundert.</summary>
    public required IReadOnlyList<DraftCleanupFile> Items { get; init; }
}

/// <summary>
/// Entfernt alte Entwürfe. Nie: was je veröffentlicht wurde, die neueste Fassung, was in einem Freigabeablauf steht oder was ein anderes Modul
/// noch braucht (<see cref="IRevisionUse"/>).
/// </summary>
internal sealed class DraftCleanup(Db db, LibraryTrees trees, IAccessFactory accounts, IAuditLog audit, Clock clock, IEnumerable<IRevisionUse> uses, IApprovalGate? gate = null)
{
    private const int MaxItems = 100;

    /// <summary>Zeigt, was die Regel träfe, ohne etwas zu ändern.</summary>
    public async Task<DraftCleanupResult> PreviewAsync(IAccess access, DraftRule rule, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsStorage);
        Check(rule);
        return await WalkAsync(rule, async file => await db.ReadAsync(r => FindAsync(r, file, rule), ct), ct);
    }

    /// <summary>Wendet die Regel an.</summary>
    public async Task<DraftCleanupResult> RunAsync(IAccess access, DraftRule rule, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsStorage);
        Check(rule);
        return await WalkAsync(rule, file => db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE library_files SET version = version WHERE id = @file", new { file }); // hält eine gleichzeitige neue Fassung oder Freigabe auf
            var found = await FindAsync(tx, file, rule);
            if (found.File is not { } row || found.Old.Count == 0) return found;
            IReadOnlyList<string> ids = [.. found.Old.Select(v => v.Id)];
            if (gate is not null) await gate.RevisionsPurgedAsync(tx, ids);
            await tx.ExecuteAsync("DELETE FROM library_revisions WHERE id {IN ids}", new { ids = JsonList.Of(ids) });
            await ContentIntake.ForgetUnusedAsync(tx);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("library", "revisions.cleaned") { Target = new AuditTarget("file", row.Id, row.Name), Details = new { revisions = found.Old.Select(v => v.Number) } });
            return found;
        }, ct), ct);
    }

    /// <summary>Für den Zeitplan, nach der Einstellung.</summary>
    public Task<DraftCleanupResult> RunAsync(DraftRule rule, CancellationToken ct) => RunAsync(accounts.System(), rule, ct);

    private static void Check(DraftRule rule)
    {
        var validation = new Validation();
        validation.Range("keep", rule.Keep, 1, 10_000);
        validation.Range("days", rule.Days, 1, 3650);
        validation.ThrowIfInvalid();
    }

    private async Task<DraftCleanupResult> WalkAsync(DraftRule rule, Func<string, Task<Found>> visit, CancellationToken ct)
    {
        var (busy, tree) = await db.ReadAsync(async r => (await r.QueryAsync<string>("SELECT file_id FROM library_revisions WHERE published_at IS NULL GROUP BY file_id HAVING COUNT(*) > @Keep ORDER BY file_id", new { rule.Keep }), await trees.GetAsync(r)), ct);
        var items = new List<DraftCleanupFile>();
        var used = 0;
        foreach (var id in busy)
        {
            ct.ThrowIfCancellationRequested();
            var found = await visit(id);
            used += found.InUse;
            if (found is { File: { } file, Old.Count: > 0 }) items.Add(new DraftCleanupFile(new NamedRef(file.Id, file.Name), tree.PathOf(file.FolderId, file.Name), [.. found.Old.OrderBy(v => v.Position).Select(v => v.Number)], found.Old.Sum(v => v.Size)));
        }
        return new DraftCleanupResult { Rule = rule, Files = items.Count, Revisions = items.Sum(i => i.Revisions.Count), Bytes = items.Sum(i => i.Bytes), InUse = used, Items = [.. items.OrderByDescending(i => i.Bytes).Take(MaxItems)] };
    }

    private async Task<Found> FindAsync(DbSession session, string fileId, DraftRule rule)
    {
        if (await session.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @fileId", new { fileId }) is not { } file) return new Found(null, [], 0);
        var drafts = await session.QueryAsync<RevisionRow>("SELECT * FROM library_revisions WHERE file_id = @fileId AND published_at IS NULL ORDER BY position DESC", new { fileId });
        var old = drafts.Skip(rule.Keep).Where(v => v.Id != file.LatestId && v.Id != file.PublishedId && v.CreatedAt < clock.Now.AddDays(-rule.Days)).ToList();
        if (old.Count == 0) return new Found(file, [], 0);
        var ids = old.Select(v => v.Id).ToList();
        var needed = new HashSet<string>(StringComparer.Ordinal);
        if (gate is not null) needed.UnionWith((await gate.StatesAsync(session, ids)).Where(s => s.Value.Status != ApprovalStatus.InWork).Select(s => s.Key)); // an ihnen hängen Unterschriften
        foreach (var use in uses) needed.UnionWith(await use.InUseAsync(session, ids));
        return new Found(file, [.. old.Where(v => !needed.Contains(v.Id))], needed.Count);
    }

    private sealed record Found(FileRow? File, IReadOnlyList<RevisionRow> Old, int InUse);
}
