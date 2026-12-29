// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Exchange;

/// <summary>Ein Server, der hier Freigegebenes abholen darf.</summary>
public sealed record PartnerItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Darf abholen.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Gezeigte Ordner samt Unterordnern; <c>null</c> = die ganze Ablage.</summary>
    public IReadOnlyList<PartnerFolder>? Folders { get; init; }

    /// <summary>Was außer Dateien gezeigt wird.</summary>
    public required ExchangeParts Parts { get; init; }

    /// <summary>Netze, aus denen der Schlüssel gilt; leer = alle.</summary>
    public required IReadOnlyList<string> Networks { get; init; }

    /// <summary>Gilt bis.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Abgelaufen.</summary>
    public required bool Expired { get; init; }

    /// <summary>Anfang des Schlüssels, zum Wiedererkennen.</summary>
    public required string KeyStart { get; init; }

    /// <summary>Schlüssel vom.</summary>
    public required DateTimeOffset KeyCreatedAt { get; init; }

    /// <summary>Zuletzt abgeholt.</summary>
    public DateTimeOffset? LastUsedAt { get; init; }

    /// <summary>Von dieser Adresse.</summary>
    public string? LastUsedAddress { get; init; }

    /// <summary>Name, mit dem sich das Ziel zuletzt gemeldet hat.</summary>
    public string? LastUsedName { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Gezeigter Ordner; ohne Pfad gibt es ihn nicht mehr.</summary>
public sealed record PartnerFolder(string Id, string? Path);

/// <summary>Partner mit seinem neuen Schlüssel; der ist nur dieses eine Mal zu sehen.</summary>
public sealed record PartnerWithKey(PartnerItem Partner, string Key);

/// <summary>Neuer oder geänderter Partner.</summary>
public sealed record PartnerInput
{
    /// <summary>Name.</summary>
    public Optional<string?> Name { get; init; }

    /// <summary>Darf abholen.</summary>
    public Optional<bool> Enabled { get; init; }

    /// <summary>Kennungen gezeigter Ordner; <c>null</c> = die ganze Ablage.</summary>
    public Optional<IReadOnlyList<string>?> FolderIds { get; init; }

    /// <summary>Was außer Dateien gezeigt wird.</summary>
    public Optional<ExchangeParts?> Parts { get; init; }

    /// <summary>Netze, aus denen der Schlüssel gilt.</summary>
    public Optional<IReadOnlyList<string>?> Networks { get; init; }

    /// <summary>Gilt bis.</summary>
    public Optional<DateTimeOffset?> ExpiresAt { get; init; }

    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }
}

/// <summary>Zeile aus <c>exchange_partners</c>.</summary>
internal sealed record PartnerRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; }
    public string KeyHash { get; set; } = "";
    public string KeyPrefix { get; set; } = "";
    public DateTimeOffset KeyCreatedAt { get; set; }
    public string? Folders { get; set; }
    public string Parts { get; set; } = "{}";
    public string Networks { get; set; } = "[]";
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public string? LastUsedAddress { get; set; }
    public string? LastUsedName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int Version { get; set; }

    /// <summary>Gezeigte Ordner oder <c>null</c> für alle.</summary>
    public IReadOnlyList<string>? FolderIds => Folders is null ? null : SetzereiJson.ReadList(Folders);

    public ExchangeParts PartsOrNone => SetzereiJson.Read<ExchangeParts>(Parts) ?? new ExchangeParts();
}

/// <summary>Wer hier abholen darf: Schlüssel je Ziel, nur lesend, jederzeit widerrufbar.</summary>
internal sealed class PartnerService(Db db, LibraryTrees trees, LoginThrottle throttle, IAuditLog audit, IEventHub events, Clock clock)
{
    private const int MaxPartners = 200;
    private const long UsedEveryMs = 60_000;

    private static readonly ListDefinition Partners = new ListDefinition("p.*", "exchange_partners p", "p.id")
        .Text("name", "p.name", "p.name_key").Flag("enabled", "p.enabled").Time("lastUsedAt", "p.last_used_at", nullable: true).Time("expiresAt", "p.expires_at", nullable: true).Time("createdAt", "p.created_at")
        .Search("p.name", "COALESCE(p.last_used_name, '')").DefaultSort("name");

    public async Task<Page<PartnerItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await db.ReadAsync(async r =>
        {
            var tree = await trees.GetAsync(r);
            return (await Partners.PageAsync<PartnerRow>(r, query)).Select(p => Item(p, tree));
        }, ct);
    }

    public async Task<PartnerItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await db.ReadAsync(r => DetailAsync(r, id), ct);
    }

    public async Task<PartnerWithKey> CreateAsync(IAccess access, PartnerInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        var key = SecretKeys.New(SecretKeys.SyncPrefix);
        return await db.WriteAsync(async tx =>
        {
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM exchange_partners") >= MaxPartners) throw new Validation().Add("name", "common.tooMany", ("max", MaxPartners)).ToException();
            var row = await ApplyAsync(tx, new PartnerRow { Id = Ids.New(), Enabled = true }, input);
            await RequireFreeNameAsync(tx, row);
            await tx.ExecuteAsync(
                """
                INSERT INTO exchange_partners (id, name, name_key, enabled, key_hash, key_prefix, key_created_at, folders, parts, networks, expires_at, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Enabled, @hash, @prefix, @now, @Folders, @Parts, @Networks, @ExpiresAt, @now, @by, @now, @by, 1)
                """,
                new { row.Id, row.Name, nameKey = NameKey.Of(row.Name), row.Enabled, hash = SecretKeys.Hash(key), prefix = StartOf(key), now = clock.UnixMs, row.Folders, row.Parts, row.Networks, row.ExpiresAt, by = access.Actor.ToRef().ToColumn() });
            await RecordAsync(tx, access, "partner.created", row, await ChangesAsync(tx, new PartnerRow { Folders = "[]" }, row));
            return new PartnerWithKey(await DetailAsync(tx, row.Id), key);
        }, ct);
    }

    public async Task<PartnerItem> UpdateAsync(IAccess access, string id, PartnerInput input, int? version, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await db.WriteAsync(async tx =>
        {
            var old = await LoadAsync(tx, id, version);
            var row = await ApplyAsync(tx, old, input);
            if (NameKey.Of(row.Name) != NameKey.Of(old.Name)) await RequireFreeNameAsync(tx, row);
            var changes = await ChangesAsync(tx, old, row);
            if (!changes.Any) return await DetailAsync(tx, id);
            await tx.ExecuteOneAsync(
                """
                UPDATE exchange_partners SET name = @Name, name_key = @nameKey, enabled = @Enabled, folders = @Folders, parts = @Parts, networks = @Networks, expires_at = @ExpiresAt, updated_at = @now, updated_by = @by, version = version + 1
                WHERE id = @Id AND version = @Version
                """, new { row.Id, row.Name, nameKey = NameKey.Of(row.Name), row.Enabled, row.Folders, row.Parts, row.Networks, row.ExpiresAt, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), old.Version });
            await RecordAsync(tx, access, "partner.updated", row, changes);
            return await DetailAsync(tx, id);
        }, ct);
    }

    /// <summary>Neuer Schlüssel; der alte gilt sofort nicht mehr.</summary>
    public async Task<PartnerWithKey> RenewKeyAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        var key = SecretKeys.New(SecretKeys.SyncPrefix);
        return await db.WriteAsync(async tx =>
        {
            var row = await LoadAsync(tx, id, null);
            await tx.ExecuteOneAsync("UPDATE exchange_partners SET key_hash = @hash, key_prefix = @prefix, key_created_at = @now, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @id",
                new { id, hash = SecretKeys.Hash(key), prefix = StartOf(key), now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            await RecordAsync(tx, access, "partner.keyRenewed", row, new AuditChanges().Secret("key"));
            return new PartnerWithKey(await DetailAsync(tx, id), key);
        }, ct);
    }

    public async Task DeleteAsync(IAccess access, string id, int? version, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        await db.WriteAsync(async tx =>
        {
            var row = await LoadAsync(tx, id, version);
            await tx.ExecuteOneAsync("DELETE FROM exchange_partners WHERE id = @id", new { id });
            await RecordAsync(tx, access, "partner.deleted", row, new AuditChanges());
        }, ct);
    }

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return action switch
        {
            "enable" or "disable" => BulkResult.RunAsync(ids, id => UpdateAsync(access, id, new PartnerInput { Enabled = action == "enable" }, null, ct)),
            "delete" => BulkResult.RunAsync(ids, id => DeleteAsync(access, id, null, ct)),
            _ => throw BulkInput.UnknownAction(),
        };
    }

    /// <summary>Partner zu einem Schlüssel. Falsche, widerrufene und abgelaufene ergeben dieselbe Antwort und werden gezählt.</summary>
    public async Task<PartnerRow> AuthenticateAsync(string? key, string? address, string? name, CancellationToken ct = default)
    {
        PartnerRow? row = null;
        if (key is { Length: > 40 and < 100 } && key.StartsWith(SecretKeys.SyncPrefix, StringComparison.Ordinal))
        {
            var hash = SecretKeys.Hash(key);
            row = await db.ReadAsync(r => r.FirstAsync<PartnerRow>("SELECT * FROM exchange_partners WHERE key_hash = @hash", new { hash }), ct);
            if (row is not null && !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(row.KeyHash), Encoding.ASCII.GetBytes(hash))) row = null;
        }
        var reason = row is null ? "unknown" : !row.Enabled ? "disabled" : row.ExpiresAt <= clock.Now ? "expired" : !Networks.Allows(SetzereiJson.ReadList(row.Networks), address) ? "address" : null;
        if (reason is not null)
        {
            await throttle.CountWrongKeyAsync(address, ct); // wirft 429
            await audit.WriteAsync(Actor.Anonymous(address), new AuditEntry("exchange", "feed.denied") { Success = false, Target = row is null ? null : TargetOf(row), Details = new { reason } }, ct);
            throw ExchangeErrors.KeyInvalid.Error();
        }
        if (row!.LastUsedAt is null || (clock.Now - row.LastUsedAt.Value).TotalMilliseconds >= UsedEveryMs || row.LastUsedAddress != address)
        {
            var told = string.IsNullOrWhiteSpace(name) ? null : new string([.. name.Trim().Where(c => !char.IsControl(c)).Take(100)]);
            await db.WriteAsync(async tx =>
            {
                await tx.ExecuteAsync("UPDATE exchange_partners SET last_used_at = @now, last_used_address = @address, last_used_name = COALESCE(@told, last_used_name) WHERE id = @Id", new { now = clock.UnixMs, address, told, row.Id });
                Announce(tx, row.Id, "used");
            }, ct);
        }
        return row;
    }

    private static string StartOf(string key) => key[..(SecretKeys.SyncPrefix.Length + 4)];

    private static AuditTarget TargetOf(PartnerRow row) => new("partner", row.Id, row.Name);

    private static async Task<PartnerRow> LoadAsync(DbSession session, string id, int? version)
    {
        var row = await session.FirstAsync<PartnerRow>("SELECT * FROM exchange_partners WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || row.Version == version ? row : throw CommonErrors.Changed.With(("version", row.Version));
    }

    private static async Task RequireFreeNameAsync(DbTx tx, PartnerRow row)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM exchange_partners WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(row.Name), row.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    private async Task<PartnerRow> ApplyAsync(DbSession session, PartnerRow old, PartnerInput input)
    {
        var validation = new Validation();
        var networks = input.Networks.HasValue ? (input.Networks.Value ?? []).Select(n => n?.Trim() ?? "").Where(n => n.Length > 0).Distinct().ToList() : null;
        var folders = input.FolderIds is { HasValue: true, Value: { } chosen } ? chosen.Where(f => !string.IsNullOrEmpty(f)).Distinct(StringComparer.Ordinal).ToList() : null;
        var row = old with
        {
            Name = input.Name.HasValue || old.Name.Length == 0 ? validation.Required("name", input.Name.Value, 100) : old.Name,
            Enabled = input.Enabled.Or(old.Enabled),
            Folders = !input.FolderIds.HasValue ? old.Folders : folders is null ? null : JsonList.Of(folders),
            Parts = input.Parts.HasValue ? SetzereiJson.Write(input.Parts.Value ?? new ExchangeParts()) : old.Parts,
            Networks = networks is null ? old.Networks : JsonList.Of(networks),
            ExpiresAt = input.ExpiresAt.Or(old.ExpiresAt),
        };
        if (row.ExpiresAt != old.ExpiresAt && row.ExpiresAt <= clock.Now) validation.Add("expiresAt", "common.notInFuture");
        if (networks?.Count > 100) validation.Add("networks", "common.tooMany", ("max", 100));
        foreach (var network in networks ?? []) if (!Networks.IsValid(network)) validation.Add("networks", "common.networkInvalid", ("value", network));
        if (folders is not null)
        {
            var tree = await trees.GetAsync(session);
            if (folders.Count == 0 && row.PartsOrNone is { Any: false }) validation.Add("folderIds", "exchange.nothingShown");
            if (folders.Count > 500) validation.Add("folderIds", "common.tooMany", ("max", 500));
            if (folders.Except(old.FolderIds ?? []).Any(f => tree.Find(f) is null)) validation.Add("folderIds", "exchange.folderGone");
        }
        validation.ThrowIfInvalid();
        return row;
    }

    private async Task<AuditChanges> ChangesAsync(DbSession session, PartnerRow old, PartnerRow row)
    {
        var tree = await trees.GetAsync(session);
        return new AuditChanges().Add("name", old.Name, row.Name).Add("enabled", old.Enabled, row.Enabled).Add("folders", Paths(old), Paths(row)).Add("parts", old.PartsOrNone, row.PartsOrNone)
            .Add("networks", SetzereiJson.ReadList(old.Networks), SetzereiJson.ReadList(row.Networks)).Add("expiresAt", old.ExpiresAt, row.ExpiresAt);

        IReadOnlyList<string>? Paths(PartnerRow r) => r.FolderIds?.Select(f => tree.Find(f) is null ? f : tree.PathOf(f)).ToList();
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, PartnerRow row, AuditChanges changes)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("exchange", action) { Target = TargetOf(row), Changes = changes.Items });
        Announce(tx, row.Id, "changed");
    }

    private void Announce(DbTx tx, string id, string change) => events.PublishAfter(tx, ExchangeTopics.Sync, new { type = "partner", id, change });

    private async Task<PartnerItem> DetailAsync(DbSession session, string id) => Item(await LoadAsync(session, id, null), await trees.GetAsync(session));

    private PartnerItem Item(PartnerRow p, LibraryTree tree) => new()
    {
        Id = p.Id, Name = p.Name, Enabled = p.Enabled, Folders = p.FolderIds?.Select(f => new PartnerFolder(f, tree.Find(f) is null ? null : tree.PathOf(f))).ToList(), Parts = p.PartsOrNone, Networks = SetzereiJson.ReadList(p.Networks),
        ExpiresAt = p.ExpiresAt, Expired = p.ExpiresAt <= clock.Now, KeyStart = p.KeyPrefix, KeyCreatedAt = p.KeyCreatedAt, LastUsedAt = p.LastUsedAt, LastUsedAddress = p.LastUsedAddress, LastUsedName = p.LastUsedName,
        CreatedAt = p.CreatedAt, CreatedBy = PrincipalRef.FromColumn(p.CreatedBy), UpdatedAt = p.UpdatedAt, Version = p.Version,
    };
}
