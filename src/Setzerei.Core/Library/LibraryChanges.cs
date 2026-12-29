// SPDX-License-Identifier: MIT
using System.Globalization;
using Dapper;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Eine Änderung in der Ablage.</summary>
public sealed record LibraryChange
{
    /// <summary>Laufende Nummer; höhere sind später.</summary>
    public required long Number { get; init; }

    /// <summary>Zeitpunkt.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary><c>file</c> oder <c>folder</c>. Was einem Ordner geschieht, betrifft alles darunter.</summary>
    public required string Kind { get; init; }

    /// <summary>Kennung der Datei oder des Ordners.</summary>
    public required string Id { get; init; }

    /// <summary>Ordner, in dem es geschah; <c>null</c> = Wurzel. Verschobenes erscheint am alten und am neuen Ort.</summary>
    public string? FolderId { get; init; }

    /// <summary>Name danach.</summary>
    public required string Name { get; init; }

    /// <summary>Was geschah, z. B. <c>created</c>, <c>revised</c>, <c>published</c>, <c>moved</c>, <c>trashed</c>.</summary>
    public required string Change { get; init; }

    /// <summary>Wer.</summary>
    public PrincipalRef? By { get; init; }

    /// <summary>Für den Fragenden gibt es den Gegenstand jetzt; sonst ist er gelöscht oder nicht mehr sichtbar.</summary>
    public required bool Available { get; init; }
}

/// <summary>Änderungen seit einem Stand.</summary>
/// <param name="Items">Änderungen, älteste zuerst.</param>
/// <param name="Next">Stand danach; beim nächsten Mal als <c>since</c> mitschicken.</param>
/// <param name="More">Es gibt noch mehr; gleich weiterfragen.</param>
public sealed record LibraryChanges(IReadOnlyList<LibraryChange> Items, string Next, bool More);

/// <summary>Sammelt die Änderungen einer Transaktion und schreibt sie als Letztes vor dem Commit; so steigt die Nummer in der Reihenfolge der Transaktionen.</summary>
internal static class LibraryChangeLog
{
    public const string Stamp = "library.changes";

    private static readonly Stamps Numbers = new();

    /// <summary>Was nur Entwürfe betrifft, erfährt nur, wer Entwürfe sehen darf.</summary>
    private static readonly HashSet<string> DraftOnly = ["checkedOut", "checkedIn", "unlocked", "approval"];

    public static void Note(DbTx tx, FileRow file, string change, Actor actor, Clock clock)
    {
        if (change == "saved") return; // ein Zwischenstand geht nur den an, der ihn speichert
        var draft = file.PublishedId is null || DraftOnly.Contains(change) || (change == "revised" && file.PublishedId != file.LatestId);
        // Eine Rücknahme betrifft gerade die, die nur Freigegebenes sehen.
        Add(tx, new Entry("file", file.Id, file.FolderId, file.Name, change, draft && change != "withdrawn", actor.ToRef(), clock.UnixMs));
    }

    public static void NoteFolder(DbTx tx, string id, string? parentId, string name, string change, Actor actor, Clock clock, bool departed = false) =>
        Add(tx, new Entry("folder", id, parentId, name, change, false, actor.ToRef(), clock.UnixMs, departed));

    private static void Add(DbTx tx, Entry entry)
    {
        if (!tx.Items.TryGetValue(typeof(LibraryChangeLog), out var found))
        {
            tx.Items[typeof(LibraryChangeLog)] = found = new List<Entry>();
            tx.BeforeCommit(WriteAsync);
        }
        var entries = (List<Entry>)found;
        if (!entries.Any(e => e.Id == entry.Id && e.FolderId == entry.FolderId && e.Change == entry.Change)) entries.Add(entry);
    }

    private static async Task WriteAsync(DbTx tx)
    {
        var entries = (List<Entry>)tx.Items[typeof(LibraryChangeLog)];
        foreach (var entry in entries)
        {
            // Dass eine neue Fassung im ersten Schritt steht, sagt schon „neue Fassung“.
            if (entry.Change == "approval" && entries.Any(e => e.Id == entry.Id && e.Change != "approval")) continue;
            var number = await Numbers.BumpAsync(tx, Stamp);
            await tx.ExecuteAsync("INSERT INTO library_changes (number, at, kind, item_id, folder_id, name, change, draft, departed, actor_id, actor) VALUES (@number, @At, @Kind, @Id, @FolderId, @Name, @Change, @draft, @departed, @actorId, @actor)",
                new { number, entry.At, entry.Kind, entry.Id, entry.FolderId, entry.Name, entry.Change, draft = entry.Draft ? 1 : 0, departed = entry.Departed ? 1 : 0, actorId = entry.By.Id, actor = entry.By.ToColumn() });
        }
    }

    private sealed record Entry(string Kind, string Id, string? FolderId, string Name, string Change, bool Draft, PrincipalRef By, long At, bool Departed = false);
}

/// <summary>Liest die Liste der Änderungen, so wie der Handelnde die Ablage sehen darf.</summary>
internal sealed class LibraryChangeService(Db db, LibraryTrees trees, IStamps stamps, Clock clock)
{
    /// <summary>So lange lassen sich Änderungen abholen; wer länger weg war, liest die Ablage neu.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromDays(30);

    private const string Epoch = "library.changes.epoch";
    private const string Floor = "library.changes.floor";

    /// <summary>Änderungen nach <paramref name="since"/>; ohne Angabe nur der jetzige Stand.</summary>
    public async Task<LibraryChanges> ListAsync(IAccess access, string? since, int limit, CancellationToken ct = default) => await db.ReadAsync(async r =>
    {
        var head = await stamps.GetAsync(r, LibraryChangeLog.Stamp); // zuerst: Was danach kommt, holt der nächste Aufruf
        var epoch = await EpochAsync(r);
        if (string.IsNullOrEmpty(since)) return new LibraryChanges([], Cursor(epoch, head), false);
        var dash = since.LastIndexOf('-');
        if (dash <= 0 || !long.TryParse(since.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var from)) throw CommonErrors.BadRequest.With(("name", "since"));
        if (since[..dash] != epoch || from > head || from < await FloorAsync(r)) throw LibraryErrors.ChangesGone.Error();
        var rows = await QueryAsync(r, access, from, head, null, null, limit + 1, newestFirst: false);
        var more = rows.Count > limit;
        var shown = more ? [.. rows.Take(limit)] : rows;
        return new LibraryChanges(await MapAsync(r, access, shown), Cursor(epoch, more ? shown[^1].Number : head), more);
    }, ct);

    /// <summary>Sichtbare Änderungen mit Nummern in <c>(from, to]</c>.</summary>
    /// <param name="session">Sitzung.</param>
    /// <param name="access">Wer fragt.</param>
    /// <param name="from">Ab hier, ausschließlich.</param>
    /// <param name="to">Bis hier, einschließlich.</param>
    /// <param name="where">Weitere Bedingung auf <c>c</c>.</param>
    /// <param name="args">Ihre Werte.</param>
    /// <param name="limit">Höchstens so viele.</param>
    /// <param name="newestFirst">Neueste zuerst.</param>
    public static Task<IReadOnlyList<ChangeRow>> QueryAsync(DbSession session, IAccess access, long from, long to, string? where, DynamicParameters? args, int limit, bool newestFirst)
    {
        args ??= new DynamicParameters();
        var (see, seeIds) = access.Folders(FolderRight.See).Sql("c.folder_id", "visible");
        var (own, ownIds) = access.Folders(FolderRight.See).Sql("c.item_id", "own");
        var (drafts, draftIds) = access.Folders(FolderRight.ReadDrafts).Sql("c.folder_id", "drafts");
        args.Add("visible", seeIds);
        args.Add("own", ownIds);
        args.Add("drafts", draftIds);
        args.AddDynamicParams(new { from, to, limit });
        var former = Former(access, args);
        return session.QueryAsync<ChangeRow>(
            $"""
            SELECT c.* FROM library_changes c
            WHERE c.number > @from AND c.number <= @to AND ((c.kind = 'file' AND {see} AND (c.draft = 0 OR {drafts})) OR (c.kind = 'folder' AND ((c.departed = 0 AND {own}) OR (c.departed = 1 AND {former})))){(where is null ? "" : $" AND {where}")}
            ORDER BY c.number {(newestFirst ? "DESC" : "")} LIMIT @limit
            """, args);
    }

    /// <summary>
    /// Wer den Ordner an seinem alten Ort sehen durfte. Dort galt je Rolle die Regel am Ordner selbst, die mit ihm umzieht, sonst die geerbte
    /// des alten Elternordners. Ohne diese Unterscheidung verriete der Eintrag den Namen eines Ordners, der eigens verborgen war.
    /// </summary>
    private static string Former(IAccess access, DynamicParameters args)
    {
        if (access.Folders(FolderRight.See).All) return "1 = 1";
        var parts = new List<string>();
        foreach (var role in access.FoldersByRole(FolderRight.See))
        {
            var i = parts.Count;
            var (parent, ids) = role.Scope.Sql("c.folder_id", $"former{i}");
            args.Add($"former{i}", ids);
            args.Add($"kept{i}", JsonList.Of(role.Own.Intersect(role.Scope.Ids)));
            args.Add($"ruled{i}", JsonList.Of(role.Own));
            parts.Add($"c.item_id {{IN kept{i}}} OR ({parent} AND NOT c.item_id {{IN ruled{i}}})");
        }
        return parts.Count == 0 ? "1 = 0" : $"({string.Join(" OR ", parts)})";
    }

    public async Task<IReadOnlyList<LibraryChange>> MapAsync(DbSession session, IAccess access, IReadOnlyList<ChangeRow> rows)
    {
        if (rows.Count == 0) return [];
        var (where, args) = FileReader.Visible(access);
        args.Add("ids", JsonList.Of(rows.Where(r => r.Kind == "file").Select(r => r.ItemId).Distinct()));
        var files = (await session.QueryAsync<string>($"SELECT f.id FROM library_files f WHERE f.id {{IN ids}} AND {where}", args)).ToHashSet(StringComparer.Ordinal);
        var tree = await trees.GetAsync(session);
        return [.. rows.Select(r => new LibraryChange
        {
            Number = r.Number, At = r.At, Kind = r.Kind, Id = r.ItemId, FolderId = r.FolderId, Name = r.Name, Change = r.Change, By = PrincipalRef.FromColumn(r.Actor),
            Available = r.Kind == "file" ? files.Contains(r.ItemId) : tree.Find(r.ItemId) is not null && access.HasFolder(r.ItemId, FolderRight.See),
        })];
    }

    /// <summary>Entfernt alte Einträge und merkt sich, ab wo die Liste noch vollständig ist.</summary>
    public Task<int> CleanupAsync(CancellationToken ct) => db.WriteAsync(async tx =>
    {
        var before = (clock.Now - Kept).ToUnixTimeMilliseconds();
        if (await tx.ScalarAsync<long?>("SELECT MAX(number) FROM library_changes WHERE at < @before", new { before }) is not { } last) return 0;
        await ServerValues.SetAsync(tx, Floor, last.ToString(CultureInfo.InvariantCulture), clock);
        return await tx.ExecuteAsync("DELETE FROM library_changes WHERE number <= @last", new { last });
    }, ct);

    /// <summary>Nach dem Zurückspielen gelten alte Stände nicht mehr: Die Nummern danach bezeichnen anderes als früher.</summary>
    public static Task RestartAsync(DbTx tx, Clock clock) => ServerValues.SetAsync(tx, Epoch, Ids.New()[^8..], clock);

    private static async Task<string> EpochAsync(DbSession session) => await ServerValues.GetAsync(session, Epoch) ?? "0";

    private static async Task<long> FloorAsync(DbSession session) => long.TryParse(await ServerValues.GetAsync(session, Floor), NumberStyles.None, CultureInfo.InvariantCulture, out var floor) ? floor : 0;

    private static string Cursor(string epoch, long number) => string.Create(CultureInfo.InvariantCulture, $"{epoch}-{number}");
}

/// <summary>Zeile aus <c>library_changes</c>.</summary>
internal sealed class ChangeRow
{
    public long Number { get; set; }
    public DateTimeOffset At { get; set; }
    public string Kind { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string? FolderId { get; set; }
    public string Name { get; set; } = "";
    public string Change { get; set; } = "";
    public bool Draft { get; set; }
    public string? ActorId { get; set; }
    public string? Actor { get; set; }
}

/// <summary>Beginnt die Liste der Änderungen nach einer Rücksicherung neu.</summary>
internal sealed class LibraryRestoreCleanup(Clock clock) : Operations.IRestoreCleanup
{
    public Task RunAsync(DbTx tx, CancellationToken ct) => LibraryChangeService.RestartAsync(tx, clock);
}
