// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.History;

/// <summary>Gespeicherte Ansicht einer Liste oder Auswertung: Filter, Sortierung und Spalten unter einem Namen.</summary>
public sealed record HistoryView
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Liste, zu der sie gehört, z. B. <c>history.jobs</c>.</summary>
    public required string List { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Für alle sichtbar, die die Liste öffnen dürfen.</summary>
    public required bool Shared { get; init; }

    /// <summary>Gehört dem Aufrufer.</summary>
    public required bool Own { get; init; }

    /// <summary>Darf der Aufrufer ändern und löschen.</summary>
    public required bool Editable { get; init; }

    /// <summary>Angaben der Adresse: Suchtext, Filter, Sortierung.</summary>
    public required IReadOnlyDictionary<string, string> Query { get; init; }

    /// <summary>Sichtbare Spalten; leer = Vorgabe.</summary>
    public required IReadOnlyList<string> Columns { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Angaben zum Speichern einer Ansicht.</summary>
public sealed record HistoryViewInput
{
    /// <summary>Liste.</summary>
    public required string List { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Für alle.</summary>
    public bool Shared { get; init; }

    /// <summary>Angaben der Adresse.</summary>
    public IReadOnlyDictionary<string, string> Query { get; init; } = new Dictionary<string, string>();

    /// <summary>Sichtbare Spalten.</summary>
    public IReadOnlyList<string> Columns { get; init; } = [];

    /// <summary>Fassung beim Ändern.</summary>
    public int? Version { get; init; }
}

/// <summary>
/// Gespeicherte Ansichten. Eine geteilte Ansicht gibt nur Filter weiter, keine Daten: Was jemand darin sieht, entscheiden seine eigenen Rechte.
/// </summary>
internal sealed class HistoryViews(Db db, IAuditLog audit, Clock clock)
{
    private const int MaxPerUser = 100;

    /// <summary>Listen mit Ansichten: Recht zum Öffnen und Recht zum Teilen.</summary>
    private static readonly Dictionary<string, (string Open, string Share)> Lists = new(StringComparer.Ordinal)
    {
        ["history.jobs"] = (Permissions.HistoryViewOwn, Permissions.HistoryViewAll),
        ["history.events"] = (Permissions.HistoryViewAlerts, Permissions.OperationsAlerts),
        ["reports"] = (Permissions.ReportsView, Permissions.ReportsManage),
    };

    public async Task<IReadOnlyList<HistoryView>> ListAsync(IAccess access, string list, CancellationToken ct = default)
    {
        var rights = RightsOf(access, list);
        var rows = await db.ReadAsync(r => r.QueryAsync<Row>("SELECT * FROM history_views WHERE list = @list AND (owner_id = @me OR shared = 1) ORDER BY name_key, id", new { list, me = access.Actor.Id }), ct);
        return [.. rows.Select(row => Map(row, access, rights.Share))];
    }

    public Task<HistoryView> CreateAsync(IAccess access, HistoryViewInput input, CancellationToken ct = default)
    {
        var rights = RightsOf(access, input.List);
        var row = Check(access, input, rights.Share, new Row { Id = Ids.New(), List = input.List, OwnerId = access.Actor.Id!, CreatedAt = clock.Now, CreatedBy = access.Actor.ToRef().ToColumn(), Version = 1 });
        return db.WriteAsync(async tx =>
        {
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM history_views WHERE owner_id = @OwnerId", new { row.OwnerId }) >= MaxPerUser)
            {
                throw new Validation().Add("name", "history.view.tooMany", ("max", MaxPerUser)).ToException();
            }
            await tx.ExecuteAsync(
                """
                INSERT INTO history_views (id, list, name, name_key, owner_id, shared, query, columns, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @List, @Name, @NameKey, @OwnerId, @Shared, @Query, @Columns, @CreatedAt, @CreatedBy, @UpdatedAt, @UpdatedBy, @Version)
                """, row);
            if (row.Shared) await audit.AppendAsync(tx, access.Actor, new AuditEntry("history", "history.viewShared") { Target = new AuditTarget("view", row.Id, row.Name) });
            return Map(row, access, rights.Share);
        }, ct);
    }

    public Task<HistoryView> UpdateAsync(IAccess access, string id, HistoryViewInput input, int version, CancellationToken ct = default)
    {
        var rights = RightsOf(access, input.List);
        return db.WriteAsync(async tx =>
        {
            var current = await FindAsync(tx, access, id, rights.Share);
            if (current.List != input.List) throw CommonErrors.NotFound.Error();
            if (current.Version != version) throw CommonErrors.Changed.Error();
            var wasShared = current.Shared;
            var row = Check(access, input, rights.Share, current);
            await tx.ExecuteOneAsync(
                """
                UPDATE history_views SET name = @Name, name_key = @NameKey, shared = @Shared, query = @Query, columns = @Columns, updated_at = @UpdatedAt, updated_by = @UpdatedBy, version = version + 1
                WHERE id = @Id AND version = @Version
                """, row);
            row.Version++;
            if (row.Shared != wasShared) await audit.AppendAsync(tx, access.Actor, new AuditEntry("history", row.Shared ? "history.viewShared" : "history.viewUnshared") { Target = new AuditTarget("view", row.Id, row.Name) });
            return Map(row, access, rights.Share);
        }, ct);
    }

    public Task DeleteAsync(IAccess access, string id, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        var row = await tx.FirstAsync<Row>("SELECT * FROM history_views WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        var rights = RightsOf(access, row.List);
        await FindAsync(tx, access, id, rights.Share);
        await tx.ExecuteAsync("DELETE FROM history_views WHERE id = @id", new { id });
        if (row.Shared) await audit.AppendAsync(tx, access.Actor, new AuditEntry("history", "history.viewDeleted") { Target = new AuditTarget("view", row.Id, row.Name) });
    }, ct);

    private static (string Open, string Share) RightsOf(IAccess access, string list)
    {
        if (!Lists.TryGetValue(list, out var rights)) throw CommonErrors.BadRequest.With(("part", "query"), ("name", "list"));
        access.Require(rights.Open);
        return rights;
    }

    private static async Task<Row> FindAsync(DbTx tx, IAccess access, string id, string share)
    {
        var row = await tx.FirstAsync<Row>("SELECT * FROM history_views WHERE id = @id", new { id });
        if (row is null || (row.OwnerId != access.Actor.Id && !row.Shared)) throw CommonErrors.NotFound.Error();
        return row.OwnerId == access.Actor.Id || access.Has(share) ? row : throw CommonErrors.Forbidden.Error();
    }

    private Row Check(IAccess access, HistoryViewInput input, string share, Row row)
    {
        if (input.Shared && !row.Shared) access.Require(share);
        var checks = new Validation();
        row.Name = checks.Required("name", input.Name, 100);
        row.NameKey = NameKey.Of(row.Name);
        row.Shared = input.Shared;
        if (input.Query.Count > 50 || input.Query.Any(q => q.Key.Length > 100 || q.Value is null || q.Value.Length > 2000)) checks.Add("query", "history.view.invalid");
        if (input.Columns.Count > 60 || input.Columns.Any(c => c is null || c.Length > 100)) checks.Add("columns", "history.view.invalid");
        checks.ThrowIfInvalid();
        row.Query = SetzereiJson.Write(input.Query);
        row.Columns = SetzereiJson.Write(input.Columns);
        row.UpdatedAt = clock.Now;
        row.UpdatedBy = access.Actor.ToRef().ToColumn();
        return row;
    }

    private static HistoryView Map(Row row, IAccess access, string share) => new()
    {
        Id = row.Id, List = row.List, Name = row.Name, Shared = row.Shared, Own = row.OwnerId == access.Actor.Id, Editable = row.OwnerId == access.Actor.Id || access.Has(share),
        Query = SetzereiJson.Read<Dictionary<string, string>>(row.Query) ?? [], Columns = SetzereiJson.ReadList(row.Columns), UpdatedAt = row.UpdatedAt, Version = row.Version,
    };

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string List { get; set; } = "";
        public string Name { get; set; } = "";
        public string NameKey { get; set; } = "";
        public string OwnerId { get; set; } = "";
        public bool Shared { get; set; }
        public string Query { get; set; } = "{}";
        public string Columns { get; set; } = "[]";
        public DateTimeOffset CreatedAt { get; set; }
        public string CreatedBy { get; set; } = "";
        public DateTimeOffset UpdatedAt { get; set; }
        public string UpdatedBy { get; set; } = "";
        public int Version { get; set; }
    }
}
