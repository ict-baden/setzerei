// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Library;

namespace Setzerei.Core.Clients;

/// <summary>
/// Vorübergehende Einträge des Netzlaufwerks: Hilfsdateien, angekündigte leere Dateien und beiseitegelegte Dateien. Jede Person sieht nur ihre
/// eigenen, und sie verschwinden von selbst.
/// </summary>
internal sealed class DriveScratch(Clock clock)
{
    public const int MaxEntries = 300;

    /// <summary>So lange bleiben Hilfsdateien.</summary>
    public static readonly TimeSpan HelperKept = TimeSpan.FromHours(24);

    /// <summary>So lange wartet eine leer angelegte Datei auf ihren Inhalt.</summary>
    public static readonly TimeSpan BlankKept = TimeSpan.FromHours(1);

    /// <summary>So lange darf ein Programm eine Datei beiseitelegen, bis sie wieder erscheint.</summary>
    public static readonly TimeSpan GoneKept = TimeSpan.FromMinutes(10);

    public Task<ScratchRow?> FindAsync(DbSession session, string userId, string place, string name) =>
        session.FirstAsync<ScratchRow>("SELECT * FROM clients_scratch WHERE user_id = @userId AND place = @place AND name_key = @key AND expires_at > @now", new { userId, place, key = NameKey.Of(name), now = clock.UnixMs });

    public Task<IReadOnlyList<ScratchRow>> InAsync(DbSession session, string userId, string place) =>
        session.QueryAsync<ScratchRow>("SELECT * FROM clients_scratch WHERE user_id = @userId AND place = @place AND expires_at > @now ORDER BY name_key", new { userId, place, now = clock.UnixMs });

    /// <summary>Legt einen Eintrag an oder ersetzt den an derselben Stelle.</summary>
    public async Task<ScratchRow> PutAsync(DbTx tx, ScratchRow row, long maxBytes)
    {
        var now = clock.Now;
        row.NameKey = NameKey.Of(row.Name);
        await tx.ExecuteAsync("UPDATE security_users SET version = version WHERE id = @UserId", new { row.UserId }); // die Grenze zählt nacheinander
        var used = (await tx.FirstAsync<Used>("SELECT COUNT(*) AS entries, COALESCE(SUM(size), 0) AS bytes FROM clients_scratch WHERE user_id = @UserId AND NOT (place = @Place AND name_key = @NameKey)", new { row.UserId, row.Place, row.NameKey }))!;
        if (used.Entries >= MaxEntries || (row.Size > 0 && used.Bytes + row.Size > maxBytes)) throw ClientErrors.DriveFull.With(("max", maxBytes / (1024 * 1024)), ("count", MaxEntries));
        var before = await tx.FirstAsync<ScratchRow>("SELECT * FROM clients_scratch WHERE user_id = @UserId AND place = @Place AND name_key = @NameKey", new { row.UserId, row.Place, row.NameKey });
        (row.Id, row.CreatedAt, row.UpdatedAt, row.ExpiresAt) = (before?.Id ?? Ids.New(), before?.CreatedAt ?? now, now, now + row.Kind switch { ScratchRow.Gone => GoneKept, ScratchRow.Blank => BlankKept, _ => HelperKept });
        await tx.ExecuteAsync("DELETE FROM clients_scratch WHERE id = @Id", new { row.Id });
        await tx.ExecuteAsync(
            """
            INSERT INTO clients_scratch (id, user_id, place, name, name_key, kind, content_sha256, size, file_id, revision_id, draft, created_at, updated_at, expires_at)
            VALUES (@Id, @UserId, @Place, @Name, @NameKey, @Kind, @ContentSha256, @Size, @FileId, @RevisionId, @draft, @CreatedAt, @UpdatedAt, @ExpiresAt)
            """, new { row.Id, row.UserId, row.Place, row.Name, row.NameKey, row.Kind, row.ContentSha256, row.Size, row.FileId, row.RevisionId, draft = row.Draft ? 1 : 0, row.CreatedAt, row.UpdatedAt, row.ExpiresAt });
        await tx.ExecuteAsync("UPDATE clients_scratch SET expires_at = @ExpiresAt WHERE id = @Place AND expires_at < @ExpiresAt", new { row.Place, row.ExpiresAt }); // der Hilfsordner bleibt so lange wie sein Inhalt
        return row;
    }

    /// <summary>Entfernt einen Eintrag, bei einem Hilfsordner auch, was darin liegt.</summary>
    public static async Task RemoveAsync(DbTx tx, string userId, string id)
    {
        foreach (var child in await tx.QueryAsync<string>("SELECT id FROM clients_scratch WHERE user_id = @userId AND place = @id", new { userId, id })) await RemoveAsync(tx, userId, child);
        await tx.ExecuteAsync("DELETE FROM clients_locks WHERE user_id = @userId AND (place = @id OR EXISTS (SELECT 1 FROM clients_scratch s WHERE s.id = @id AND s.place = clients_locks.place AND s.name_key = clients_locks.name_key AND clients_locks.file_id IS NULL))", new { userId, id });
        await tx.ExecuteAsync("DELETE FROM clients_scratch WHERE id = @id AND user_id = @userId", new { id, userId });
    }

    /// <summary>Verschiebt einen Eintrag an eine andere Stelle; was dort vorübergehend lag, weicht.</summary>
    public async Task MoveAsync(DbTx tx, ScratchRow row, string place, string name)
    {
        var key = NameKey.Of(name);
        if (await tx.ScalarAsync<string>("SELECT id FROM clients_scratch WHERE user_id = @UserId AND place = @place AND name_key = @key AND id <> @Id", new { row.UserId, place, key, row.Id }) is { } other) await RemoveAsync(tx, row.UserId, other);
        await tx.ExecuteAsync("UPDATE clients_scratch SET place = @place, name = @name, name_key = @key, updated_at = @now WHERE id = @Id", new { row.Id, place, name, key, now = clock.UnixMs });
    }

    private sealed class Used
    {
        public long Entries { get; set; }
        public long Bytes { get; set; }
    }
}
