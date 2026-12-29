// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Security;

/// <summary>Ein Programm möchte sich anmelden.</summary>
public sealed record ProgramSignIn
{
    /// <summary>Name des Programms, z. B. <c>Plakette</c>.</summary>
    public string? Program { get; init; }

    /// <summary>Fassung des Programms.</summary>
    public string? Version { get; init; }

    /// <summary>Name des Rechners.</summary>
    public string? Device { get; init; }
}

/// <summary>Begonnene Anmeldung: Der Code gehört in den Browser, der Gerätecode bleibt im Programm.</summary>
/// <param name="DeviceCode">Geheimer Code zum Abholen.</param>
/// <param name="UserCode">Code zum Vergleichen und Eintippen, z. B. <c>BCDF-GHJK</c>.</param>
/// <param name="VerificationUrl">Seite, auf der die Person den Code eingibt.</param>
/// <param name="VerificationUrlComplete">Dieselbe Seite mit dem Code; das Programm öffnet sie im Browser.</param>
/// <param name="ExpiresIn">Gültigkeit in Sekunden.</param>
/// <param name="Interval">Abstand der Nachfragen in Sekunden.</param>
public sealed record ProgramSignInStarted(string DeviceCode, string UserCode, string VerificationUrl, string VerificationUrlComplete, int ExpiresIn, int Interval);

/// <summary>Antwort auf eine Nachfrage. Ohne Bestätigung nur <c>pending</c>.</summary>
public sealed record ProgramToken
{
    /// <summary><c>pending</c> oder <c>approved</c>.</summary>
    public required string Status { get; init; }

    /// <summary>Schlüssel für <c>Authorization: Bearer</c>.</summary>
    public string? AccessToken { get; init; }

    /// <summary>Gültigkeit in Sekunden.</summary>
    public int? ExpiresIn { get; init; }

    /// <summary>Holt den nächsten Schlüssel; gilt einmal.</summary>
    public string? RefreshToken { get; init; }

    /// <summary>Angemeldete Person.</summary>
    public PrincipalRef? User { get; init; }
}

/// <summary>Wartendes Programm, wie die Person es vor der Bestätigung sieht.</summary>
public sealed record ProgramRequestInfo(string UserCode, string Program, string? Version, string Device, string? Address, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <summary>Angemeldetes Programm.</summary>
public sealed record ProgramInfo
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Person.</summary>
    public required PrincipalRef User { get; init; }

    /// <summary>Programm.</summary>
    public required string Program { get; init; }

    /// <summary>Fassung.</summary>
    public string? Version { get; init; }

    /// <summary>Rechner.</summary>
    public required string Device { get; init; }

    /// <summary>Letzte Adresse.</summary>
    public string? Address { get; init; }

    /// <summary>Angemeldet seit.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Zuletzt benutzt, auf eine Minute genau.</summary>
    public required DateTimeOffset LastUsedAt { get; init; }

    /// <summary>Ende ohne weitere Benutzung.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Ist das Programm dieser Anfrage.</summary>
    public required bool Current { get; init; }
}

/// <summary>
/// Anmeldung von Programmen mit dem Konto einer Person, ohne dass sie das Kennwort sehen (Ablauf nach RFC 8628): Das Programm holt einen Code,
/// die Person bestätigt ihn im Browser, wo sie auf jedem eingerichteten Weg angemeldet ist, und das Programm bekommt einen eigenen Zugang.
/// </summary>
internal sealed class ProgramService(Db db, RightsLoader loader, RightsGuard guard, SessionService sessions, LoginThrottle throttle, IAuditLog audit, IEventHub events, ISettings settings, Clock clock)
{
    private const string CodeLetters = "BCDFGHJKLMNPQRSTVWXZ"; // ohne Vokale: keine Wörter, keine Verwechslung mit 0 und 1
    private const int MaxWaiting = 2000;
    private const long UsedEveryMs = 60_000;
    private static readonly TimeSpan RequestTime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan AccessTime = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);

    private static readonly ListDefinition Programs = new ListDefinition("p.*, u.display_name", "security_programs p JOIN security_users u ON u.id = p.user_id", "p.id")
        .Text("program", "p.program").Text("device", "p.device").Time("createdAt", "p.created_at").Time("lastUsedAt", "p.last_used_at").Token("user", "p.user_id", sortable: false)
        .Search("u.user_name", "u.display_name", "p.program", "p.device", "COALESCE(p.address, '')").DefaultSort("-lastUsedAt");

    // ---- Vom Programm aus ----

    public async Task<ProgramSignInStarted> StartAsync(ProgramSignIn input, string? address, string baseAddress, CancellationToken ct = default)
    {
        await RequireEnabledAsync(ct);
        var validation = new Validation();
        var program = validation.Required("program", input.Program, 60);
        var version = validation.Text("version", input.Version, 40);
        var device = validation.Required("device", input.Device, 100);
        validation.ThrowIfInvalid();
        await throttle.EnterProgramAsync(address, ct);
        var deviceCode = SecretKeys.New(SecretKeys.DevicePrefix);
        var userCode = RandomNumberGenerator.GetString(CodeLetters, 8);
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("DELETE FROM security_program_requests WHERE expires_at < @now", new { now = clock.UnixMs });
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM security_program_requests") >= MaxWaiting) throw CommonErrors.TooManyRequests.With(("retryAfter", 60));
            await tx.ExecuteAsync(
                """
                INSERT INTO security_program_requests (id, user_code, program, program_version, device, address, status, created_at, expires_at)
                VALUES (@id, @userCode, @program, @version, @device, @address, 'pending', @now, @expires)
                """, new { id = SecretKeys.Hash(deviceCode), userCode, program, version, device, address, now = clock.Now, expires = clock.Now + RequestTime });
        }, ct);
        var page = $"{baseAddress.TrimEnd('/')}/#/geraet";
        return new ProgramSignInStarted(deviceCode, Show(userCode), page, $"{page}/{Show(userCode)}", (int)RequestTime.TotalSeconds, 3);
    }

    /// <summary>Holt nach der Bestätigung den Zugang ab; das geht genau einmal.</summary>
    public async Task<ProgramToken> CollectAsync(string? deviceCode, string? address, CancellationToken ct = default)
    {
        await RequireEnabledAsync(ct);
        var id = IsKey(deviceCode, SecretKeys.DevicePrefix) ? SecretKeys.Hash(deviceCode!) : "";
        var request = await db.ReadAsync(r => r.FirstAsync<RequestRow>("SELECT * FROM security_program_requests WHERE id = @id", new { id }), ct);
        if (request is null) await throttle.CountWrongKeyAsync(address, ct);
        if (request is null || request.ExpiresAt <= clock.Now) throw SecurityErrors.ProgramExpired.Error();
        if (request.Status == "pending") return new ProgramToken { Status = "pending" };
        var (access, refresh) = (SecretKeys.New(SecretKeys.ProgramPrefix), SecretKeys.New(SecretKeys.RefreshPrefix));
        // Eine Ablehnung wird in derselben Transaktion abgeräumt; der Fehler darf sie nicht zurückrollen.
        var user = await db.WriteAsync(async tx =>
        {
            var row = await tx.FirstAsync<RequestRow>("DELETE FROM security_program_requests WHERE id = @id RETURNING *", new { id });
            if (row is not { Status: "approved", UserId: { } userId }) return null;
            var owner = await AccountStore.FindAsync(tx, userId);
            if (owner is not { IsLocked: false }) return null;
            // Je Person, Programm und Rechner gibt es einen Zugang; eine neue Anmeldung löst die alte ab.
            await tx.ExecuteAsync("DELETE FROM security_programs WHERE user_id = @userId AND program = @Program AND device = @Device", new { userId, row.Program, row.Device });
            var programId = Ids.New();
            await tx.ExecuteAsync(
                """
                INSERT INTO security_programs (id, user_id, program, program_version, device, access_hash, access_expires_at, refresh_hash, confirmed, rotated_at, address, created_at, last_used_at)
                VALUES (@programId, @userId, @Program, @ProgramVersion, @Device, @access, @expires, @refresh, 0, @now, @address, @now, @now)
                """, new { programId, userId, row.Program, row.ProgramVersion, row.Device, access = SecretKeys.Hash(access), expires = clock.Now + AccessTime, refresh = SecretKeys.Hash(refresh), address, now = clock.Now });
            await audit.AppendAsync(tx, new Actor(owner.Id, owner.DisplayName, ActorKind.User, address, null),
                new AuditEntry("security", "program.signedIn") { Target = new AuditTarget("program", programId, $"{row.Program} · {row.Device}"), Details = new { program = row.Program, device = row.Device } });
            Changed(tx, owner.Id);
            return owner;
        }, ct);
        if (user is null) throw SecurityErrors.ProgramDenied.Error();
        return new ProgramToken { Status = "approved", AccessToken = access, RefreshToken = refresh, ExpiresIn = (int)AccessTime.TotalSeconds, User = user.ToRef() };
    }

    /// <summary>
    /// Tauscht den Schlüssel zum Erneuern gegen neue. Kommt ein schon getauschter noch einmal, hat ihn jemand kopiert, und der Zugang endet –
    /// außer die Antwort ging offenbar verloren: Dann sind die neuen Schlüssel noch unbenutzt oder der Tausch ist keine zwei Minuten her.
    /// </summary>
    public async Task<ProgramToken> RefreshAsync(string? refreshToken, string? address, CancellationToken ct = default)
    {
        await RequireEnabledAsync(ct);
        var limits = await settings.GetAsync<ProgramSettings>(ct);
        var hash = IsKey(refreshToken, SecretKeys.RefreshPrefix) ? SecretKeys.Hash(refreshToken!) : "";
        var (access, refresh) = (SecretKeys.New(SecretKeys.ProgramPrefix), SecretKeys.New(SecretKeys.RefreshPrefix));
        var user = await db.WriteAsync(async tx =>
        {
            var now = clock.Now;
            // Die Zeile gehört ab hier dieser Transaktion: Zwei gleichzeitige Tausche laufen nacheinander.
            var row = await tx.FirstAsync<Row>("UPDATE security_programs SET rotated_at = rotated_at WHERE refresh_hash = @hash OR previous_hash = @hash RETURNING *", new { hash });
            if (row is null) return null;
            var owner = await AccountStore.FindAsync(tx, row.UserId);
            if (owner is not { IsLocked: false } || IsOver(row, limits)) return null;
            if (row.RefreshHash != hash && row.Confirmed && now - row.RotatedAt > Grace)
            {
                await tx.ExecuteAsync("DELETE FROM security_programs WHERE id = @Id", new { row.Id });
                await audit.AppendAsync(tx, Actor.Anonymous(address), new AuditEntry("security", "program.revoked") { Success = false, Target = Target(row), Details = new { reason = "reused", user = owner.UserName } });
                Changed(tx, owner.Id);
                return null;
            }
            await tx.ExecuteAsync(
                """
                UPDATE security_programs SET access_hash = @access, access_expires_at = @expires, refresh_hash = @refresh, previous_hash = @hash, confirmed = 0, rotated_at = @now, last_used_at = @now, address = @address
                WHERE id = @Id
                """, new { row.Id, access = SecretKeys.Hash(access), expires = now + AccessTime, refresh = SecretKeys.Hash(refresh), hash, now, address });
            return owner;
        }, ct);
        if (user is null)
        {
            await throttle.CountWrongKeyAsync(address, ct);
            throw SecurityErrors.ProgramSignInRequired.Error();
        }
        return new ProgramToken { Status = "approved", AccessToken = access, RefreshToken = refresh, ExpiresIn = (int)AccessTime.TotalSeconds, User = user.ToRef() };
    }

    /// <summary>Prüft den Schlüssel einer Anfrage. Es gelten die Rechte der Person ohne die, mit denen sich der Server verändern lässt.</summary>
    public async Task<SignedIn> AuthenticateAsync(string key, string? address, CancellationToken ct = default)
    {
        var limits = await settings.GetAsync<ProgramSettings>(ct);
        var rules = await settings.GetAsync<PasswordSettings>(ct);
        var (row, rights) = IsKey(key, SecretKeys.ProgramPrefix) ? await db.ReadAsync(async r =>
        {
            var found = await r.FirstAsync<AuthRow>(
                $"""
                SELECT p.id, p.created_at, p.last_used_at, p.access_expires_at, p.confirmed, u.id AS user_id, u.display_name, u.status, u.source, u.password_changed_at, u.password_change_required,
                {RightsLoader.VersionColumns}
                FROM security_programs p JOIN security_users u ON u.id = p.user_id WHERE p.access_hash = @hash
                """, new { hash = SecretKeys.Hash(key) });
            return found is null ? default : (found, await loader.LoadAsync(r, PrincipalKind.User, found.UserId, found.ToVersion()));
        }, ct) : default;
        if (row is null) await throttle.CountWrongKeyAsync(address, ct);
        var now = clock.Now;
        if (row is null || !limits.Enabled || row.Status != "active" || row.AccessExpiresAt <= now || row.LastUsedAt.AddDays(limits.IdleDays) <= now || row.CreatedAt.AddDays(limits.MaxDays) <= now || !rights!.Has(Permissions.ClientConnect))
            throw SecurityErrors.ProgramSignInRequired.Error();
        if (!row.Confirmed || now.ToUnixTimeMilliseconds() - row.LastUsedAt.ToUnixTimeMilliseconds() >= UsedEveryMs)
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE security_programs SET last_used_at = @now, address = @address, confirmed = 1 WHERE id = @Id", new { row.Id, now, address }), ct);
        var user = new UserRow { Source = row.Source, PasswordChangedAt = row.PasswordChangedAt, PasswordChangeRequired = row.PasswordChangeRequired };
        return new SignedIn(new Access(new Actor(row.UserId, row.DisplayName, ActorKind.User, address, null), rights.ForProgram(), programId: row.Id), null, user.MustChangePassword(rules, now));
    }

    /// <summary>Meldet das Programm dieser Anfrage ab.</summary>
    public Task SignOutAsync(IAccess access, CancellationToken ct = default) =>
        access is Access { ProgramId: { } id } ? RevokeAsync(access, id, ownOnly: true, ct) : throw CommonErrors.NotFound.Error();

    // ---- Im Browser ----

    public async Task<ProgramRequestInfo> RequestAsync(IAccess access, string userCode, CancellationToken ct = default)
    {
        await RequireBrowserAsync(access, ct);
        var row = await db.ReadAsync(r => FindRequestAsync(r, userCode), ct);
        return new ProgramRequestInfo(Show(row.UserCode), row.Program, row.ProgramVersion, row.Device, row.Address, row.CreatedAt, row.ExpiresAt);
    }

    /// <summary>Bestätigt oder verweigert die Anmeldung.</summary>
    public async Task DecideAsync(IAccess access, string userCode, bool approve, CancellationToken ct = default)
    {
        await RequireBrowserAsync(access, ct);
        await db.WriteAsync(async tx =>
        {
            var row = await FindRequestAsync(tx, userCode);
            await tx.ExecuteOneAsync("UPDATE security_program_requests SET status = @status, user_id = @userId WHERE id = @Id AND status = 'pending'",
                new { row.Id, status = approve ? "approved" : "denied", userId = access.Actor.UserId });
            if (!approve) await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", "program.denied") { Details = new { program = row.Program, device = row.Device, address = row.Address } });
        }, ct);
    }

    public async Task<Page<ProgramInfo>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersSessions);
        var limits = await settings.GetAsync<ProgramSettings>(ct);
        return (await db.ReadAsync(r => Programs.PageAsync<Row>(r, query, "p.last_used_at > @Idle AND p.created_at > @Oldest", Oldest(limits)), ct)).Select(p => Map(p, limits, access));
    }

    /// <summary>Programme einer Person, die eigenen ohne besonderes Recht.</summary>
    public async Task<IReadOnlyList<ProgramInfo>> OfUserAsync(IAccess access, string userId, CancellationToken ct = default)
    {
        if (access.Actor.UserId != userId) access.Require(Permissions.UsersSessions);
        var limits = await settings.GetAsync<ProgramSettings>(ct);
        var (idle, oldest) = Oldest(limits);
        var rows = await db.ReadAsync(r => r.QueryAsync<Row>(
            "SELECT p.*, u.display_name FROM security_programs p JOIN security_users u ON u.id = p.user_id WHERE p.user_id = @userId AND p.last_used_at > @idle AND p.created_at > @oldest ORDER BY p.last_used_at DESC, p.id",
            new { userId, idle, oldest }), ct);
        return [.. rows.Select(p => Map(p, limits, access))];
    }

    /// <summary>Entzieht einem Programm den Zugang: den eigenen jeder, fremde nur mit Recht und nur bei Konten, die nicht mehr dürfen als der Handelnde.</summary>
    public Task RevokeAsync(IAccess access, string id, bool ownOnly = false, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        var row = await tx.FirstAsync<Row>("SELECT * FROM security_programs WHERE id = @id", new { id });
        var own = row is not null && row.UserId == access.Actor.UserId;
        if (!own && !ownOnly) access.Require(Permissions.UsersSessions);
        if (row is null || (!own && ownOnly)) throw CommonErrors.NotFound.Error();
        if (!own) await guard.RequireCoversAsync(tx, access, PrincipalKind.User, row.UserId);
        await tx.ExecuteAsync("DELETE FROM security_programs WHERE id = @id", new { id });
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", "program.revoked") { Target = Target(row) });
        Changed(tx, row.UserId);
    }, ct);

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersSessions);
        return action == "revoke" ? BulkResult.RunAsync(ids, id => RevokeAsync(access, id, ct: ct)) : throw BulkInput.UnknownAction();
    }

    /// <summary>Setzt den Bindestrich.</summary>
    private static string Show(string code) => $"{code[..4]}-{code[4..]}";

    private static bool IsKey(string? key, string prefix) => key is { Length: > 40 and < 100 } && key.StartsWith(prefix, StringComparison.Ordinal);

    private static AuditTarget Target(Row row) => new("program", row.Id, $"{row.Program} · {row.Device}");

    private bool IsOver(Row row, ProgramSettings limits) => row.LastUsedAt.AddDays(limits.IdleDays) <= clock.Now || row.CreatedAt.AddDays(limits.MaxDays) <= clock.Now;

    private LimitArgs Oldest(ProgramSettings limits) => new(clock.Now.AddDays(-limits.IdleDays), clock.Now.AddDays(-limits.MaxDays));

    private async Task RequireEnabledAsync(CancellationToken ct)
    {
        if (!(await settings.GetAsync<ProgramSettings>(ct)).Enabled) throw SecurityErrors.ProgramsDisabled.Error();
    }

    /// <summary>Bestätigen kann nur, wer selbst vor dem Browser sitzt; sonst könnte ein Programm sich weitere Zugänge holen.</summary>
    private async Task RequireBrowserAsync(IAccess access, CancellationToken ct)
    {
        if (access.Actor.UserId is not { } userId || access is Access { ProgramId: not null }) throw SecurityErrors.BrowserOnly.Error();
        access.Require(Permissions.ClientConnect);
        await RequireEnabledAsync(ct);
        await throttle.EnterCodeAsync(userId, ct);
    }

    private async Task<RequestRow> FindRequestAsync(DbSession session, string userCode)
    {
        var code = new string([.. userCode.Where(char.IsAsciiLetter).Select(char.ToUpperInvariant)]);
        return await session.FirstAsync<RequestRow>("SELECT * FROM security_program_requests WHERE user_code = @code AND status = 'pending' AND expires_at > @now", new { code, now = clock.UnixMs })
            ?? throw SecurityErrors.ProgramCodeUnknown.Error();
    }

    private void Changed(DbTx tx, string userId)
    {
        sessions.NotifyEnded(tx, userId); // offene Ereignisverbindungen des Programms prüfen sich neu
        events.PublishAfter(tx, SecurityTopics.Programs, new { userId });
    }

    private static ProgramInfo Map(Row row, ProgramSettings limits, IAccess access)
    {
        var (idle, end) = (row.LastUsedAt.AddDays(limits.IdleDays), row.CreatedAt.AddDays(limits.MaxDays));
        return new ProgramInfo
        {
            Id = row.Id, User = new PrincipalRef(row.UserId, row.DisplayName, ActorKind.User), Program = row.Program, Version = row.ProgramVersion, Device = row.Device, Address = row.Address,
            CreatedAt = row.CreatedAt, LastUsedAt = row.LastUsedAt, ExpiresAt = idle < end ? idle : end, Current = access is Access { ProgramId: { } own } && own == row.Id,
        };
    }

    private sealed record LimitArgs(DateTimeOffset Idle, DateTimeOffset Oldest);

    private sealed class RequestRow
    {
        public string Id { get; set; } = "";
        public string UserCode { get; set; } = "";
        public string Program { get; set; } = "";
        public string? ProgramVersion { get; set; }
        public string Device { get; set; } = "";
        public string? Address { get; set; }
        public string Status { get; set; } = "";
        public string? UserId { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string UserId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Program { get; set; } = "";
        public string? ProgramVersion { get; set; }
        public string Device { get; set; } = "";
        public string RefreshHash { get; set; } = "";
        public bool Confirmed { get; set; }
        public DateTimeOffset RotatedAt { get; set; }
        public string? Address { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset LastUsedAt { get; set; }
    }

    private sealed class AuthRow : RightsLoader.VersionRow
    {
        public string Id { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset LastUsedAt { get; set; }
        public DateTimeOffset AccessExpiresAt { get; set; }
        public bool Confirmed { get; set; }
        public string UserId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Status { get; set; } = "";
        public string Source { get; set; } = "";
        public DateTimeOffset? PasswordChangedAt { get; set; }
        public bool PasswordChangeRequired { get; set; }
    }
}
