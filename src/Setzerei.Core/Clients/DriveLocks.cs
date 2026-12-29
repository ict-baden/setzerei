// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Clients;

/// <summary>
/// Sperren des Netzlaufwerks. Eine Sperre auf einer Datei der Ablage ist ein Auschecken: Andere sehen sie überall, und was unter ihr gespeichert
/// wird, wird erst beim Entsperren zu einer Fassung.
/// </summary>
internal sealed partial class DriveLocks(Db db, FileService files, DriveRefusals refusals, IAccessFactory accounts, ISettings settings, Clock clock, ILogger<DriveLocks> logger)
{
    /// <summary>Kürzeste und längste Dauer in Sekunden. Programme verlängern rechtzeitig; ein abgestürztes soll andere nicht lange aufhalten.</summary>
    public const int MinSeconds = 60, MaxSeconds = 3600, DefaultSeconds = 600;

    private const string Prefix = "urn:uuid:";

    // Endete das Auschecken auf anderem Weg (im Browser eingecheckt, von der Verwaltung gelöst), gilt auch die Sperre nicht mehr.
    // Ein späteres Auschecken derselben Person belebt sie nicht wieder.
    private const string Held = "EXISTS (SELECT 1 FROM library_checkouts c WHERE c.file_id = k.file_id AND c.owner_id = k.user_id AND c.since <= k.created_at)";
    private const string Valid = $"k.expires_at > @now AND (k.file_id IS NULL OR {Held})";

    /// <summary>Gültige Sperre auf einer Datei der Ablage, wer auch immer sie hält.</summary>
    public Task<LockRow?> OfFileAsync(DbSession session, string fileId) => session.FirstAsync<LockRow>($"SELECT k.* FROM clients_locks k WHERE k.file_id = @fileId AND {Valid} ORDER BY k.created_at DESC", new { fileId, now = clock.UnixMs });

    /// <summary>Gültige Sperre auf einem vorübergehenden Eintrag.</summary>
    public Task<LockRow?> OfPlaceAsync(DbSession session, string userId, string place, string name) =>
        session.FirstAsync<LockRow>($"SELECT k.* FROM clients_locks k WHERE k.user_id = @userId AND k.place = @place AND k.name_key = @key AND k.file_id IS NULL AND {Valid} ORDER BY k.created_at DESC",
            new { userId, place, key = NameKey.Of(name), now = clock.UnixMs });

    /// <summary>Gültige Sperren auf Dateien und vorübergehenden Einträgen eines Ordners.</summary>
    public Task<IReadOnlyList<LockRow>> InAsync(DbSession session, string userId, string place, IEnumerable<string> fileIds) =>
        session.QueryAsync<LockRow>($"SELECT k.* FROM clients_locks k WHERE (k.file_id {{IN files}} OR (k.user_id = @userId AND k.place = @place AND k.file_id IS NULL)) AND {Valid}", new { files = JsonList.Of(fileIds), userId, place, now = clock.UnixMs });

    /// <summary>Eine der Sperren hat dieser Person gehört, auch wenn sie inzwischen nicht mehr gilt.</summary>
    public Task<bool> IsOwnAsync(string userId, IEnumerable<string> tokens, CancellationToken ct) =>
        db.ReadAsync(async r => await r.ScalarAsync<long>("SELECT COUNT(*) FROM clients_locks WHERE user_id = @userId AND token {IN tokens}", new { userId, tokens = JsonList.Of(tokens) }) > 0, ct);

    public DriveLock Show(LockRow row, string userId) => new(row.UserId == userId ? row.Token : null, row.Owner, Math.Max(0, (int)(row.ExpiresAt - clock.Now).TotalSeconds));

    /// <summary>Sperrt eine Datei der Ablage (checkt sie aus) oder einen vorübergehenden Eintrag.</summary>
    public async Task<LockRow> TakeAsync(DriveUser user, string place, string name, string? fileId, string? owner, int? seconds, CancellationToken ct)
    {
        var madeCheckout = false;
        if (fileId is not null)
        {
            // Was die Person selbst im Browser ausgecheckt hat, bleibt nach dem Entsperren ausgecheckt. Auscheckungen abgelaufener Sperren gehen über.
            var (held, inherited) = await db.WriteAsync(async tx =>
            {
                var before = (await FileService.CheckoutAsync(tx, fileId), await tx.ScalarAsync<long>($"SELECT COUNT(*) FROM clients_locks k WHERE k.file_id = @fileId AND k.user_id = @UserId AND k.made_checkout = 1 AND {Held}", new { fileId, user.UserId }) > 0);
                await tx.ExecuteAsync($"DELETE FROM clients_locks WHERE file_id = @fileId AND token NOT IN (SELECT k.token FROM clients_locks k WHERE k.file_id = @fileId AND {Valid})", new { fileId, now = clock.UnixMs });
                return before;
            }, ct);
            madeCheckout = held is null || (held.OwnerId == user.UserId && inherited);
            await files.CheckOutAsync(user.Access, fileId, ct);
        }
        var duration = Math.Clamp(seconds ?? DefaultSeconds, MinSeconds, MaxSeconds);
        var row = new LockRow
        {
            Token = Prefix + new Guid(RandomNumberGenerator.GetBytes(16)).ToString("D"), UserId = user.UserId, KeyId = user.KeyId, Device = user.Device, Place = place, NameKey = NameKey.Of(name), FileId = fileId, Owner = owner,
            Seconds = duration, MadeCheckout = madeCheckout, CreatedAt = clock.Now, ExpiresAt = clock.Now.AddSeconds(duration),
        };
        await db.WriteAsync(async tx =>
        {
            if (fileId is not null) await FileService.LockAsync(tx, fileId); // zwei Anfragen zugleich: nur eine bekommt die Sperre
            else await tx.ExecuteAsync("UPDATE security_users SET version = version WHERE id = @UserId", new { user.UserId });
            if ((fileId is null ? await OfPlaceAsync(tx, user.UserId, place, name) : await OfFileAsync(tx, fileId)) is not null) throw ClientErrors.Locked.With(("name", name));
            await tx.ExecuteAsync("DELETE FROM clients_locks WHERE (file_id IS NOT NULL AND file_id = @FileId) OR (file_id IS NULL AND user_id = @UserId AND place = @Place AND name_key = @NameKey)", new { row.FileId, row.UserId, row.Place, row.NameKey });
            await tx.ExecuteAsync(
                """
                INSERT INTO clients_locks (token, user_id, key_id, device, place, name_key, file_id, owner, seconds, made_checkout, created_at, expires_at)
                VALUES (@Token, @UserId, @KeyId, @Device, @Place, @NameKey, @FileId, @Owner, @Seconds, @made, @CreatedAt, @ExpiresAt)
                """, new { row.Token, row.UserId, row.KeyId, row.Device, row.Place, row.NameKey, row.FileId, row.Owner, row.Seconds, made = madeCheckout ? 1 : 0, row.CreatedAt, row.ExpiresAt });
        }, ct);
        return row;
    }

    /// <summary>Verlängert eine Sperre.</summary>
    public Task<LockRow> RefreshAsync(LockRow row, int? seconds, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        row.Seconds = Math.Clamp(seconds ?? row.Seconds, MinSeconds, MaxSeconds);
        row.ExpiresAt = clock.Now.AddSeconds(row.Seconds);
        if (await tx.ExecuteAsync("UPDATE clients_locks SET seconds = @Seconds, expires_at = @ExpiresAt WHERE token = @Token", new { row.Seconds, row.ExpiresAt, row.Token }) == 0) throw new DrivePreconditionException();
        return row;
    }, ct);

    /// <summary>Aus dem angekündigten Eintrag ist eine Datei geworden: Die Sperre gilt jetzt ihr, und sie ist ausgecheckt.</summary>
    public async Task AttachAsync(DriveUser user, LockRow row, string fileId, CancellationToken ct)
    {
        await files.CheckOutAsync(user.Access, fileId, ct);
        await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE clients_locks SET file_id = @fileId, made_checkout = 1, created_at = @now WHERE token = @Token", new { fileId, row.Token, now = clock.UnixMs }), ct);
        (row.FileId, row.MadeCheckout) = (fileId, true);
    }

    /// <summary>
    /// Beendet eine Sperre. Hat erst sie die Datei ausgecheckt, wird jetzt eingecheckt. Geht das nicht, bleibt der Zwischenstand ausgecheckt liegen;
    /// die Person findet ihn mit dem Grund auf ihrer Seite.
    /// </summary>
    public async Task EndAsync(IAccess access, LockRow row, CancellationToken ct)
    {
        // Die Sperre zuerst: Scheitert danach etwas, hält sie wenigstens niemanden mehr auf.
        if (await db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM clients_locks WHERE token = @Token", new { row.Token }), ct) == 0 || !row.MadeCheckout || row.FileId is not { } fileId) return;
        var held = await db.ReadAsync(r => FileService.CheckoutAsync(r, fileId), ct);
        if (held is null || held.OwnerId != row.UserId) return;
        if (held.SavedAt is not null && (await settings.GetAsync<LibrarySettings>(ct)).CommentRequired) return; // den Kommentar kann nur die Person schreiben
        var drive = await settings.GetAsync<DriveSettings>(ct);
        try
        {
            await files.CheckInAsync(access, fileId, null, null, ct, new ProgramSave(row.Device, TimeSpan.FromMinutes(drive.MergeMinutes)));
        }
        catch (ApiException ex)
        {
            LogNotCheckedIn(ex.Code, fileId);
            var path = await db.ReadAsync(async r => (await r.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @fileId", new { fileId })) is { } file ? await files.PathAsync(r, file) : null, ct);
            if (path is not null) await refusals.AddAsync(row.UserId, row.Device, path, "checkIn", DriveRefusals.Cause(ex), ct);
        }
    }

    /// <summary>Checkt ein, was Programme gesperrt zurückgelassen haben (abgestürzt, Netz weg, Rechner aus).</summary>
    public async Task ExpireAsync(CancellationToken ct)
    {
        var rows = await db.ReadAsync(r => r.QueryAsync<LockRow>($"SELECT k.* FROM clients_locks k WHERE NOT ({Valid}) ORDER BY k.expires_at", new { now = clock.UnixMs }), ct);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (await accounts.ForUserAsync(row.UserId, ct) is { } access) await EndAsync(access, row, ct);
            else await db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM clients_locks WHERE token = @Token", new { row.Token }), ct);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Nach dem Entsperren konnte Datei {File} nicht eingecheckt werden ({Code}); sie bleibt ausgecheckt.")]
    private partial void LogNotCheckedIn(string code, string file);
}

/// <summary>Merkt sich je Person, welches Speichern der Server abgelehnt hat.</summary>
internal sealed class DriveRefusals(Db db, IEventHub events, Clock clock)
{
    public const string Topic = "drive";

    private const int Kept = 20;

    /// <summary>„Eingaben prüfen“ und „so nicht zu benutzen“ helfen hier niemandem; gemeint ist der erste Grund dahinter.</summary>
    public static ErrorInfo Cause(ApiException ex) => ex.Fields?.Values.SelectMany(f => f).FirstOrDefault() is { } field ? new ErrorInfo(ex.Code, field.Key, field.Args) : ex.ToInfo();

    public Task AddAsync(string userId, string device, string path, string action, ErrorInfo error, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        // Programme versuchen es gern mehrmals; einmal genügt.
        await tx.ExecuteAsync("DELETE FROM clients_refusals WHERE user_id = @userId AND path = @path AND action = @action", new { userId, path, action });
        await tx.ExecuteAsync("INSERT INTO clients_refusals (id, user_id, at, device, path, action, error) VALUES (@id, @userId, @now, @device, @path, @action, @error)",
            new { id = Ids.New(), userId, now = clock.UnixMs, device, path, action, error = SetzereiJson.Write(error) });
        await tx.ExecuteAsync($"DELETE FROM clients_refusals WHERE user_id = @userId AND id NOT IN (SELECT id FROM clients_refusals WHERE user_id = @userId ORDER BY at DESC, id DESC LIMIT {Kept})", new { userId });
        events.PublishAfter(tx, Topic, new { change = "refused" }, new EventScope { PrincipalId = userId });
    }, ct);

    public async Task<IReadOnlyList<DriveRefusal>> ListAsync(DbSession session, string userId) =>
        [.. (await session.QueryAsync<Row>("SELECT * FROM clients_refusals WHERE user_id = @userId ORDER BY at DESC, id DESC", new { userId }))
            .Select(r => new DriveRefusal(r.At, r.Device, r.Path, r.Action, SetzereiJson.Read<ErrorInfo>(r.Error)!))];

    public Task ClearAsync(string userId, CancellationToken ct) => db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM clients_refusals WHERE user_id = @userId", new { userId }), ct);

    private sealed class Row
    {
        public DateTimeOffset At { get; set; }
        public string Device { get; set; } = "";
        public string Path { get; set; } = "";
        public string Action { get; set; } = "";
        public string Error { get; set; } = "";
    }
}
