// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Security;

/// <summary>Zugänge einzelner Geräte zum Netzlaufwerk (Einstellung <c>security.devices</c>).</summary>
public sealed record DeviceKeySettings
{
    /// <summary>Ende nach so vielen Tagen ohne Benutzung.</summary>
    public int IdleDays { get; init; } = 90;

    /// <summary>Ende spätestens nach so vielen Tagen.</summary>
    public int MaxDays { get; init; } = 365;
}

/// <summary>Angaben zu einem neuen Gerätezugang.</summary>
/// <param name="Name">Name des Geräts.</param>
public sealed record DeviceKeyInput(string? Name);

/// <summary>Neuer Gerätezugang; <paramref name="Key"/> gibt es nur in dieser Antwort.</summary>
/// <param name="Device">Zugang.</param>
/// <param name="UserName">Benutzername für die Anmeldung.</param>
/// <param name="Key">Kennwort für die Anmeldung.</param>
public sealed record DeviceKeyCreated(DeviceKeyInfo Device, string UserName, string Key);

/// <summary>Gerätezugang.</summary>
public sealed record DeviceKeyInfo
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Person.</summary>
    public required PrincipalRef User { get; init; }

    /// <summary>Name des Geräts.</summary>
    public required string Name { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Zuletzt benutzt, auf eine Minute genau; <c>null</c> = noch nie.</summary>
    public DateTimeOffset? LastUsedAt { get; init; }

    /// <summary>Letzte Adresse.</summary>
    public string? Address { get; init; }

    /// <summary>Programm, das sich zuletzt so angemeldet hat, wie es sich selbst nennt.</summary>
    public string? Client { get; init; }

    /// <summary>Ende ohne weitere Benutzung.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>
/// Zugänge einer Person für einzelne Geräte: ein eigenes, erzeugtes Kennwort statt dem des Kontos, für Programme, die sich nur mit Name und
/// Kennwort anmelden können (Netzlaufwerk). Es gilt nur dort, trägt nie weitreichende Rechte und lässt sich einzeln entziehen.
/// </summary>
internal sealed class DeviceKeyService(Db db, RightsLoader loader, RightsGuard guard, LoginThrottle throttle, IAuditLog audit, IEventHub events, ISettings settings, Clock clock)
{
    private const string Letters = "ABCDEFGHJKMNPQRSTUVWXYZ23456789"; // ohne I, L, O, 0 und 1: Man tippt den Schlüssel womöglich ab
    private const int Length = 25; // gut 123 Bit
    private const int MaxPerUser = 20;
    private const long UsedEveryMs = 60_000;

    private readonly Throttle _denied = new(clock, TimeSpan.FromMinutes(10));

    private static readonly ListDefinition Keys = new ListDefinition("k.*, u.display_name", "security_device_keys k JOIN security_users u ON u.id = k.user_id", "k.id")
        .Text("name", "k.name").Time("createdAt", "k.created_at").Time("lastUsedAt", "COALESCE(k.last_used_at, k.created_at)").Token("user", "k.user_id", sortable: false)
        .Search("u.user_name", "u.display_name", "k.name", "COALESCE(k.address, '')").DefaultSort("-lastUsedAt");

    /// <summary>Legt einen Zugang für das eigene Konto an. Das kann nur, wer selbst vor dem Browser sitzt.</summary>
    public async Task<DeviceKeyCreated> CreateAsync(IAccess access, DeviceKeyInput input, CancellationToken ct = default)
    {
        if (access.Actor.UserId is not { } userId || access is Access { ProgramId: not null }) throw SecurityErrors.BrowserOnly.Error();
        access.Require(Permissions.ClientConnect);
        var validation = new Validation();
        var name = validation.Required("name", input.Name, 100);
        validation.ThrowIfInvalid();
        var limits = await settings.GetAsync<DeviceKeySettings>(ct);
        var key = RandomNumberGenerator.GetString(Letters, Length);
        var (row, userName) = await db.WriteAsync(async tx =>
        {
            var owner = await AccountStore.FindAsync(tx, userId) ?? throw CommonErrors.NotFound.Error();
            await tx.ExecuteAsync("UPDATE security_users SET version = version WHERE id = @userId", new { userId }); // zwei gleichzeitige zählen nacheinander
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM security_device_keys WHERE user_id = @userId", new { userId }) >= MaxPerUser) throw SecurityErrors.TooManyDevices.With(("max", MaxPerUser));
            var created = new Row { Id = Ids.New(), UserId = userId, DisplayName = owner.DisplayName, Name = name, CreatedAt = clock.Now };
            await tx.ExecuteAsync("INSERT INTO security_device_keys (id, user_id, name, secret_hash, created_at) VALUES (@Id, @UserId, @Name, @hash, @now)",
                new { created.Id, created.UserId, created.Name, hash = SecretKeys.Hash(key), now = clock.UnixMs });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", "device.created") { Target = Target(created) });
            Changed(tx, userId);
            return (created, owner.UserName);
        }, ct);
        return new DeviceKeyCreated(Map(row, limits), userName, Show(key));
    }

    /// <summary>
    /// Prüft Name und Schlüssel einer Anfrage. Es gelten die Rechte der Person ohne die, mit denen sich der Server verändern lässt. Der Name
    /// darf einen Rechner- oder Domänennamen davor haben, wie Windows ihn ergänzt; bei Groß- und Kleinschreibung und Bindestrichen des
    /// Schlüssels ist nur wichtig, was gemeint ist.
    /// </summary>
    public async Task<DeviceSignIn> AuthenticateAsync(string userName, string key, string? address, string? client, CancellationToken ct = default)
    {
        var limits = await settings.GetAsync<DeviceKeySettings>(ct);
        var rules = await settings.GetAsync<PasswordSettings>(ct);
        var normal = Normalize(key);
        var name = userName[(userName.LastIndexOf('\\') + 1)..];
        var (row, rights) = normal.Length != Length ? default : await db.ReadAsync(async r =>
        {
            var found = await r.FirstAsync<AuthRow>(
                $"""
                SELECT k.id, k.name, k.created_at, k.last_used_at, k.address, k.client, u.id AS user_id, u.user_name, u.display_name, u.status, u.source, u.password_changed_at, u.password_change_required, u.language,
                {RightsLoader.VersionColumns}
                FROM security_device_keys k JOIN security_users u ON u.id = k.user_id WHERE k.secret_hash = @hash
                """, new { hash = SecretKeys.Hash(normal) });
            return found is null || NameKey.Of(found.UserName) != NameKey.Of(name) ? default : (found, await loader.LoadAsync(r, PrincipalKind.User, found.UserId, found.ToVersion()));
        }, ct);
        if (row is null) await throttle.CountWrongKeyAsync(address, ct);
        var now = clock.Now;
        var user = row is null ? null : new UserRow { Source = row.Source, PasswordChangedAt = row.PasswordChangedAt, PasswordChangeRequired = row.PasswordChangeRequired };
        var reason = row is null ? "unknown" : row.Status != "active" ? "disabled" : EndOf(row.CreatedAt, row.LastUsedAt, limits) <= now ? "expired" : user!.MustChangePassword(rules, now) ? "passwordChange" : !rights!.Has(Permissions.ClientConnect) ? "permission" : null;
        if (reason is not null)
        {
            // Ein eingebundenes Laufwerk fragt mit dem alten Kennwort alle paar Sekunden weiter; einmal je Adresse und Grund genügt für eine Weile.
            if (_denied.TryEnter($"{Networks.CountingKey(address)} {row?.Id} {reason}", 1))
            {
                await audit.WriteAsync(Actor.Anonymous(address), new AuditEntry("security", "session.denied")
                {
                    Success = false, Target = row is null ? null : new AuditTarget("device", row.Id, row.Name), Details = new { reason, userName = name.Length > 100 ? name[..100] : name },
                }, ct);
            }
            throw SecurityErrors.DeviceKeyInvalid.Error();
        }
        client = client is { Length: > 200 } ? client[..200] : client;
        if (row!.LastUsedAt is not { } last || now.ToUnixTimeMilliseconds() - last.ToUnixTimeMilliseconds() >= UsedEveryMs || row.Address != address)
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE security_device_keys SET last_used_at = @now, address = @address, client = COALESCE(@client, client) WHERE id = @Id", new { row.Id, now, address, client }), ct);
        return new DeviceSignIn(new Access(new Actor(row.UserId, row.DisplayName, ActorKind.User, address, null), rights!.ForProgram(), programId: "device:" + row.Id), row.Id, row.Name, row.Language);
    }

    public async Task<Page<DeviceKeyInfo>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersSessions);
        var limits = await settings.GetAsync<DeviceKeySettings>(ct);
        return (await db.ReadAsync(r => Keys.PageAsync<Row>(r, query, Alive, Oldest(limits)), ct)).Select(k => Map(k, limits));
    }

    /// <summary>Zugänge einer Person, die eigenen ohne besonderes Recht.</summary>
    public async Task<IReadOnlyList<DeviceKeyInfo>> OfUserAsync(IAccess access, string userId, CancellationToken ct = default)
    {
        if (access.Actor.UserId != userId) access.Require(Permissions.UsersSessions);
        var limits = await settings.GetAsync<DeviceKeySettings>(ct);
        var (idle, oldest) = Oldest(limits);
        var rows = await db.ReadAsync(r => r.QueryAsync<Row>(
            $"SELECT k.*, u.display_name FROM security_device_keys k JOIN security_users u ON u.id = k.user_id WHERE k.user_id = @userId AND {Alive} ORDER BY k.created_at DESC, k.id", new { userId, Idle = idle, Oldest = oldest }), ct);
        return [.. rows.Select(k => Map(k, limits))];
    }

    /// <summary>Entzieht einem Gerät den Zugang: den eigenen jeder, fremde nur mit Recht und nur bei Konten, die nicht mehr dürfen als der Handelnde.</summary>
    public Task RevokeAsync(IAccess access, string id, bool ownOnly = false, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        var row = await tx.FirstAsync<Row>("SELECT * FROM security_device_keys WHERE id = @id", new { id });
        var own = row is not null && row.UserId == access.Actor.UserId;
        if (!own && !ownOnly) access.Require(Permissions.UsersSessions);
        if (row is null || (!own && ownOnly)) throw CommonErrors.NotFound.Error();
        if (!own) await guard.RequireCoversAsync(tx, access, PrincipalKind.User, row.UserId);
        await tx.ExecuteAsync("DELETE FROM security_device_keys WHERE id = @id", new { id });
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", "device.revoked") { Target = Target(row) });
        Changed(tx, row.UserId);
    }, ct);

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersSessions);
        return action == "revoke" ? BulkResult.RunAsync(ids, id => RevokeAsync(access, id, ct: ct)) : throw BulkInput.UnknownAction();
    }

    /// <summary>Entfernt abgelaufene Zugänge.</summary>
    public static Task CleanupAsync(DbTx tx, DeviceKeySettings limits, DateTimeOffset now) =>
        tx.ExecuteAsync("DELETE FROM security_device_keys WHERE COALESCE(last_used_at, created_at) < @idle OR created_at < @oldest", new { idle = now.AddDays(-limits.IdleDays), oldest = now.AddDays(-limits.MaxDays) });

    private const string Alive = "COALESCE(k.last_used_at, k.created_at) > @Idle AND k.created_at > @Oldest";

    private static string Show(string key) => string.Join('-', key.Chunk(5).Select(c => new string(c)));

    private static string Normalize(string key) => key.Length > 100 ? "" : new string([.. key.Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant)]);

    private static AuditTarget Target(Row row) => new("device", row.Id, row.Name);

    private static DateTimeOffset EndOf(DateTimeOffset created, DateTimeOffset? used, DeviceKeySettings limits)
    {
        var (idle, end) = ((used ?? created).AddDays(limits.IdleDays), created.AddDays(limits.MaxDays));
        return idle < end ? idle : end;
    }

    private LimitArgs Oldest(DeviceKeySettings limits) => new(clock.Now.AddDays(-limits.IdleDays), clock.Now.AddDays(-limits.MaxDays));

    private void Changed(DbTx tx, string userId)
    {
        events.PublishAfter(tx, SecurityTopics.Programs, new { userId });
        events.PublishAfter(tx, SecurityTopics.Me, new { change = "devices" }, new EventScope { PrincipalId = userId });
    }

    private static DeviceKeyInfo Map(Row row, DeviceKeySettings limits) => new()
    {
        Id = row.Id, User = new PrincipalRef(row.UserId, row.DisplayName, ActorKind.User), Name = row.Name, CreatedAt = row.CreatedAt, LastUsedAt = row.LastUsedAt, Address = row.Address, Client = row.Client,
        ExpiresAt = EndOf(row.CreatedAt, row.LastUsedAt, limits),
    };

    private sealed record LimitArgs(DateTimeOffset Idle, DateTimeOffset Oldest);

    private class Row
    {
        public string Id { get; set; } = "";
        public string UserId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? LastUsedAt { get; set; }
        public string? Address { get; set; }
        public string? Client { get; set; }
    }

    private sealed class AuthRow : RightsLoader.VersionRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? LastUsedAt { get; set; }
        public string? Address { get; set; }
        public string? Client { get; set; }
        public string UserId { get; set; } = "";
        public string UserName { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Status { get; set; } = "";
        public string Source { get; set; } = "";
        public DateTimeOffset? PasswordChangedAt { get; set; }
        public bool PasswordChangeRequired { get; set; }
        public string? Language { get; set; }
    }
}

/// <summary>Mit einem Gerätezugang angemeldet.</summary>
/// <param name="Access">Rechte.</param>
/// <param name="KeyId">Kennung des Zugangs.</param>
/// <param name="Device">Name des Geräts.</param>
/// <param name="Language">Sprache der Person, wenn sie eine gewählt hat; die Programme selbst nennen keine.</param>
internal sealed record DeviceSignIn(Access Access, string KeyId, string Device, string? Language);

/// <summary>Gerätezugänge.</summary>
public sealed class M006DeviceKeys() : Migration("security", 6, "device-keys", """
    CREATE TABLE security_device_keys (
        id           TEXT   NOT NULL PRIMARY KEY,
        user_id      TEXT   NOT NULL REFERENCES security_users (id) ON DELETE CASCADE,
        name         TEXT   NOT NULL,
        secret_hash  TEXT   NOT NULL,
        created_at   BIGINT NOT NULL,
        last_used_at BIGINT,
        address      TEXT,
        client       TEXT
    );
    CREATE UNIQUE INDEX ux_security_device_keys_secret ON security_device_keys (secret_hash);
    CREATE INDEX ix_security_device_keys_user ON security_device_keys (user_id);
    """);
