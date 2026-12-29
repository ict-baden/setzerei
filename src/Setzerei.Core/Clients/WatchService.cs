// SPDX-License-Identifier: MIT
using Dapper;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Clients;

/// <summary>Beobachtete Datei oder beobachteter Ordner einer Person.</summary>
public sealed record WatchItem
{
    /// <summary><c>file</c> oder <c>folder</c>; ein Ordner zählt mit allem darunter.</summary>
    public required string Kind { get; init; }

    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name; <c>null</c>, wenn es den Gegenstand für die Person nicht mehr gibt.</summary>
    public string? Name { get; init; }

    /// <summary>Pfad in der Ablage.</summary>
    public string? Path { get; init; }

    /// <summary>Neuigkeiten auch als Mail.</summary>
    public required bool Mail { get; init; }

    /// <summary>Beobachtet seit.</summary>
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>Angaben beim Beobachten.</summary>
/// <param name="Mail">Neuigkeiten auch als Mail.</param>
public sealed record WatchInput(bool Mail);

/// <summary>Neuigkeiten aus dem, was eine Person beobachtet; eigene Änderungen gehören nicht dazu.</summary>
/// <param name="Items">Änderungen, neueste zuerst.</param>
/// <param name="Unseen">Wie viele davon neu sind, höchstens 100.</param>
/// <param name="Position">Stand dieser Liste; beim Bestätigen mitschicken, damit nichts Späteres als gesehen gilt.</param>
public sealed record WatchNews(IReadOnlyList<WatchChange> Items, int Unseen, long Position);

/// <summary>Eine Neuigkeit.</summary>
/// <param name="Change">Änderung.</param>
/// <param name="Path">Ordner, in dem sie geschah.</param>
/// <param name="Unseen">Noch nicht bestätigt.</param>
public sealed record WatchChange(LibraryChange Change, string Path, bool Unseen);

/// <summary>Beobachten von Dateien und Ordnern.</summary>
internal sealed class WatchService(Db db, LibraryTrees trees, LibraryChangeService changes, IStamps stamps, IEventHub events, Clock clock)
{
    public const int Max = 100, MaxNews = 100;

    public Task<IReadOnlyList<WatchItem>> ListAsync(IAccess access, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var rows = await WatchesAsync(r, Own(access));
        var (where, args) = FileReader.Visible(access);
        args.Add("ids", JsonList.Of(rows.Where(w => w.Kind == "file").Select(w => w.ItemId)));
        var files = (await r.QueryAsync<FileRow>($"SELECT f.* FROM library_files f WHERE f.id {{IN ids}} AND {where}", args)).ToDictionary(f => f.Id, StringComparer.Ordinal);
        var tree = await trees.GetAsync(r);
        return (IReadOnlyList<WatchItem>)[.. rows.Select(w =>
        {
            var file = files.GetValueOrDefault(w.ItemId);
            var folder = w.Kind == "folder" && access.HasFolder(w.ItemId, FolderRight.See) ? tree.Find(w.ItemId) : null;
            return new WatchItem { Kind = w.Kind, Id = w.ItemId, Name = file?.Name ?? folder?.Name, Path = file is not null ? tree.PathOf(file.FolderId, file.Name) : folder is not null ? tree.PathOf(folder.Id) : null, Mail = w.Mail, CreatedAt = w.CreatedAt };
        }).OrderBy(w => w.Path is null).ThenBy(w => w.Path, StringComparer.OrdinalIgnoreCase)];
    }, ct);

    /// <summary>Beginnt zu beobachten oder ändert, ob Mails kommen.</summary>
    public async Task SetAsync(IAccess access, string kind, string id, WatchInput input, CancellationToken ct = default)
    {
        var userId = Own(access);
        await db.WriteAsync(async tx =>
        {
            if (kind == "file") await FileReader.LoadAsync(tx, access, id);
            else if ((await trees.GetAsync(tx)).Find(id) is null) throw CommonErrors.NotFound.Error();
            else access.RequireFolder(id, FolderRight.See);
            var now = await stamps.GetAsync(tx, LibraryChangeLog.Stamp);
            await tx.ExecuteAsync("UPDATE security_users SET version = version WHERE id = @userId", new { userId });
            // Wer Mails erst später einschaltet, bekommt nicht alles Vergangene nachgeschickt.
            if (await tx.ExecuteAsync("UPDATE clients_watches SET mail_number = CASE WHEN mail = @mail THEN mail_number ELSE @now END, mail = @mail WHERE user_id = @userId AND kind = @kind AND item_id = @id", new { userId, kind, id, mail = input.Mail ? 1 : 0, now }) > 0) return;
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM clients_watches WHERE user_id = @userId", new { userId }) >= Max) throw ClientErrors.TooManyWatches.With(("max", Max));
            await tx.ExecuteAsync("INSERT INTO clients_watches (user_id, kind, item_id, mail, seen_number, mail_number, created_at) VALUES (@userId, @kind, @id, @mail, @now, @now, @at)",
                new { userId, kind, id, mail = input.Mail ? 1 : 0, now, at = clock.UnixMs });
            Changed(tx, userId);
        }, ct);
    }

    public Task RemoveAsync(IAccess access, string kind, string id, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        var userId = Own(access);
        await tx.ExecuteAsync("DELETE FROM clients_watches WHERE user_id = @userId AND kind = @kind AND item_id = @id", new { userId, kind, id });
        Changed(tx, userId);
    }, ct);

    /// <summary>Was sich seit dem Beobachten getan hat, soweit die Liste der Änderungen zurückreicht.</summary>
    public Task<WatchNews> NewsAsync(IAccess access, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var head = await stamps.GetAsync(r, LibraryChangeLog.Stamp);
        var watches = await WatchesAsync(r, Own(access));
        if (watches.Count == 0) return new WatchNews([], 0, head);
        var tree = await trees.GetAsync(r);
        var since = watches.ToDictionary(w => w, _ => 0L);
        foreach (var watch in watches) since[watch] = await r.ScalarAsync<long?>("SELECT MIN(number) FROM library_changes WHERE at >= @CreatedAt", new { watch.CreatedAt }) is { } first ? first - 1 : head;
        var rows = await FindAsync(r, access, tree, watches, w => since[w], head, MaxNews);
        var fresh = (await FindAsync(r, access, tree, watches, w => w.SeenNumber, head, MaxNews)).Select(c => c.Number).ToHashSet();
        var shown = await changes.MapAsync(r, access, rows);
        return new WatchNews([.. shown.Select(c => new WatchChange(c, tree.PathOf(c.FolderId), fresh.Contains(c.Number)))], fresh.Count, head);
    }, ct);

    /// <summary>Alles bis zu diesem Stand ist gesehen.</summary>
    public Task SeenAsync(IAccess access, long position, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        var userId = Own(access);
        var until = Math.Min(position, await stamps.GetAsync(tx, LibraryChangeLog.Stamp));
        await tx.ExecuteAsync("UPDATE clients_watches SET seen_number = @until WHERE user_id = @userId AND seen_number < @until", new { userId, until });
        Changed(tx, userId);
    }, ct);

    /// <summary>Zahl der Neuigkeiten, höchstens <see cref="MaxNews"/>.</summary>
    public Task<int> UnseenAsync(IAccess access, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var watches = access.Actor.UserId is { } userId ? await WatchesAsync(r, userId) : [];
        return watches.Count == 0 ? 0 : (await FindAsync(r, access, await trees.GetAsync(r), watches, w => w.SeenNumber, await stamps.GetAsync(r, LibraryChangeLog.Stamp), MaxNews)).Count;
    }, ct);

    /// <summary>Fremde Änderungen an Beobachtetem, die der Handelnde sehen darf, neueste zuerst.</summary>
    public static async Task<IReadOnlyList<ChangeRow>> FindAsync(DbSession session, IAccess access, LibraryTree tree, IReadOnlyList<WatchRow> watches, Func<WatchRow, long> from, long to, int limit)
    {
        var parts = new List<string>();
        var args = new DynamicParameters();
        for (var i = 0; i < watches.Count; i++)
        {
            var watch = watches[i];
            if (from(watch) >= to) continue;
            args.Add($"from{i}", from(watch));
            args.Add($"item{i}", watch.ItemId);
            var where = $"c.item_id = @item{i}";
            if (watch.Kind == "folder")
            {
                args.Add($"in{i}", JsonList.Of(tree.Down(watch.ItemId).Select(n => n.Id)));
                where += $" OR c.folder_id {{IN in{i}}}";
            }
            parts.Add($"(c.number > @from{i} AND ({where}))");
        }
        if (parts.Count == 0) return [];
        args.Add("self", access.Actor.UserId);
        return await LibraryChangeService.QueryAsync(session, access, 0, to, $"(c.actor_id IS NULL OR c.actor_id <> @self) AND ({string.Join(" OR ", parts)})", args, limit, newestFirst: true);
    }

    public static Task<IReadOnlyList<WatchRow>> WatchesAsync(DbSession session, string userId) => session.QueryAsync<WatchRow>("SELECT * FROM clients_watches WHERE user_id = @userId ORDER BY created_at, item_id", new { userId });

    private void Changed(DbTx tx, string userId) => events.PublishAfter(tx, "notices", new { refresh = true }, new EventScope { PrincipalId = userId });

    private static string Own(IAccess access) => access.Actor.UserId ?? throw SecurityErrors.BrowserOnly.Error();
}

/// <summary>Zeile aus <c>clients_watches</c>.</summary>
internal sealed class WatchRow
{
    public string UserId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string ItemId { get; set; } = "";
    public bool Mail { get; set; }
    public long SeenNumber { get; set; }
    public long MailNumber { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Hinweis auf Neuigkeiten in Beobachtetem.</summary>
internal sealed class WatchNotices(WatchService watches) : INoticeSource
{
    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        if (context.Access.Actor.UserId is null || await watches.UnseenAsync(context.Access, ct) is not (> 0 and var count)) return [];
        return [new Notice("clients.news", NoticeSeverity.Info, "clients.notice.news") { Args = new Dictionary<string, object?> { ["count"] = count }, Link = "#/beobachtet" }];
    }
}

/// <summary>
/// Schickt Neuigkeiten als Mail. Damit ein Nachmittag Arbeit nicht zu dreißig Mails wird, wartet eine Mail, bis eine Weile Ruhe war, höchstens
/// aber eine Stunde. Wer inzwischen im Browser nachgesehen hat, bekommt keine mehr.
/// </summary>
internal sealed partial class WatchMailTask(Db db, LibraryTrees trees, IStamps stamps, IMailQueue mails, IAccessFactory accounts, Clock clock, ILogger<WatchMailTask> logger) : IScheduledTask
{
    private const int MaxListed = 20;
    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(10), Longest = TimeSpan.FromHours(1);

    public string Name => "clients.watchMails";

    public TimeSpan Interval => TimeSpan.FromMinutes(5);

    public async Task RunAsync(CancellationToken ct)
    {
        if (!await mails.IsConfiguredAsync()) return;
        var head = await db.ReadAsync(r => stamps.GetAsync(r, LibraryChangeLog.Stamp), ct);
        var users = await db.ReadAsync(r => r.QueryAsync<string>("SELECT DISTINCT user_id FROM clients_watches WHERE mail = 1 AND mail_number < @head ORDER BY user_id", new { head }), ct);
        foreach (var userId in users)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await accounts.ForUserAsync(userId, ct) is { } access) await SendAsync(access, userId, head, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(ex, userId);
            }
        }
    }

    private async Task SendAsync(IAccess access, string userId, long head, CancellationToken ct)
    {
        var (rows, tree) = await db.ReadAsync(async r =>
        {
            var tree = await trees.GetAsync(r);
            var watches = (await WatchService.WatchesAsync(r, userId)).Where(w => w.Mail).ToList();
            return (await WatchService.FindAsync(r, access, tree, watches, w => Math.Max(w.MailNumber, w.SeenNumber), head, 500), tree);
        }, ct);
        if (rows.Count > 0 && rows[0].At > clock.Now - Quiet && rows[^1].At > clock.Now - Longest) return;
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE clients_watches SET mail_number = @head WHERE user_id = @userId AND mail = 1 AND mail_number < @head", new { userId, head });
            if (rows.Count == 0) return;
            // Je Gegenstand eine Zeile mit dem, was zuletzt geschah.
            var items = rows.GroupBy(c => c.ItemId).Select(g => g.First()).ToList();
            var lines = items.Take(MaxListed).Select(c => new LocalizedText("mail.clients.news.line", new Dictionary<string, object?>
            {
                ["path"] = tree.PathOf(c.FolderId, c.Name), ["change"] = new LocalizedText($"clients.change.{c.Kind}.{c.Change}"), ["by"] = PrincipalRef.FromColumn(c.Actor)?.Name ?? ProductInfo.Name,
            })).ToList();
            await mails.EnqueueAsync(tx, new MailMessage
            {
                Kind = "clients.news", To = [new MailRecipient { UserId = userId }], SubjectKey = "mail.clients.news.subject", BodyKey = items.Count > MaxListed ? "mail.clients.news.more" : "mail.clients.news.body",
                Args = new Dictionary<string, object?> { ["count"] = items.Count, ["name"] = items[0].Name, ["lines"] = lines, ["rest"] = items.Count - MaxListed }, Link = "#/beobachtet",
            });
        }, ct);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Neuigkeiten für {User} konnten nicht verschickt werden.")]
    private partial void LogFailed(Exception ex, string user);
}
