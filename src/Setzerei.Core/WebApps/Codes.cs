// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.WebApps;

/// <summary>Kurzcode oder Ausweis einer Person, ohne den Wert selbst: Den kennt der Server nicht mehr.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Kind"><c>code</c> oder <c>badge</c>.</param>
/// <param name="Label">Bezeichnung eines Ausweises.</param>
/// <param name="CreatedAt">Vergeben.</param>
/// <param name="LastUsedAt">Zuletzt benutzt.</param>
public sealed record WebAppCode(string Id, string Kind, string? Label, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

/// <summary>Neuer Kurzcode; er wird nur dieses eine Mal gezeigt.</summary>
public sealed record WebAppNewCode(string Code);

/// <summary>Verbrauchter Kurzcode oder Ausweis.</summary>
internal sealed record UsedCode(string UserId, string Kind);

/// <summary>
/// Kurzcodes und Ausweise für die Anmeldung an Arbeitsplätzen. In der Datenbank steht nur ein mit dem Hauptschlüssel gebildeter Prüfwert: Sechs
/// Ziffern ließen sich aus einem gewöhnlichen Hash in Sekunden zurückrechnen.
/// </summary>
internal sealed class WebAppCodes(Db db, MasterKey master, RightsGuard guard, SessionService sessions, IAuditLog audit, ISettings settings, Clock clock)
{
    private const int MinBadge = 6;
    private const int MaxBadge = 200;
    private const int MaxBadges = 5;
    private const long UsedEveryMs = 60_000;

    /// <summary>Abgelehnte Ausweise je Person in 15 Minuten. Jede Ablehnung verrät, dass es einen Ausweis gibt; ausprobieren soll das niemand.</summary>
    public const int MaxRefusedBadges = 10;
    private readonly Throttle _refused = new(clock, TimeSpan.FromMinutes(15));
    private readonly byte[] _key = master.Derive("webapps.codes");

    /// <summary>Prüfwert eines kurzen Codes.</summary>
    public string Hash(string purpose, string value) => Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{purpose}\n{value}")));

    public Task<IReadOnlyList<WebAppCode>> ListAsync(IAccess access, string userId, CancellationToken ct = default)
    {
        if (access.Actor.UserId != userId) access.Require(Permissions.WebAppsStations);
        return db.ReadAsync(async r =>
        {
            _ = await AccountStore.FindAsync(r, userId) ?? throw CommonErrors.NotFound.Error();
            return (IReadOnlyList<WebAppCode>)[.. (await r.QueryAsync<Row>("SELECT * FROM webapps_codes WHERE user_id = @userId ORDER BY kind DESC, created_at, id", new { userId })).Select(c => c.ToCode())];
        }, ct);
    }

    /// <summary>Vergibt einen neuen Kurzcode; der alte gilt nicht mehr. Der Server würfelt: Selbst gewählte sind oft Geburtstage oder 123456.</summary>
    public async Task<WebAppNewCode> RenewAsync(IAccess access, string userId, CancellationToken ct = default)
    {
        var digits = (await settings.GetAsync<StationSettings>(ct)).CodeDigits;
        return await db.WriteAsync(async tx =>
        {
            var user = await RequireAsync(tx, access, userId);
            await tx.ExecuteAsync("DELETE FROM webapps_codes WHERE user_id = @userId AND kind = 'code'", new { userId });
            while (true)
            {
                var code = RandomNumberGenerator.GetString("0123456789", digits);
                if (code.Distinct().Count() < 3 || await ExistsAsync(tx, "badge", code) || !await AddAsync(tx, access, userId, "code", code, null)) continue;
                await RecordAsync(tx, access, "code.created", user, "code", null);
                return new WebAppNewCode(code);
            }
        }, ct);
    }

    /// <summary>Hinterlegt einen Ausweis, so wie ihn der Scanner liest.</summary>
    public async Task<IReadOnlyList<WebAppCode>> AddBadgeAsync(IAccess access, string userId, string? value, string? label, CancellationToken ct = default)
    {
        var v = new Validation();
        var badge = Normalized(value);
        if (badge.Length == 0) v.Add("value", "common.required");
        else if (badge.Length < MinBadge) v.Add("value", "webapps.badgeTooShort", ("min", MinBadge));
        else if (badge.Length > MaxBadge) v.Add("value", "common.tooLong", ("max", MaxBadge));
        label = v.Text("label", label, 100);
        v.ThrowIfInvalid();
        var attempt = _refused.Enter(access.Actor.UserId ?? access.Actor.ToRef().ToColumn(), MaxRefusedBadges);
        var digits = badge.All(char.IsAsciiDigit) ? (await settings.GetAsync<StationSettings>(ct)).CodeDigits : 0;
        await db.WriteAsync(async tx =>
        {
            var user = await RequireAsync(tx, access, userId);
            // Nur die Länge entscheidet, nie ob es den Code gibt: Sonst ließen sich über Ausweise die Kurzcodes anderer erfragen.
            if (digits > 0 && (badge.Length == digits || await tx.ScalarAsync<long>("SELECT COUNT(*) FROM webapps_codes WHERE kind = 'code' AND digits = @Length", new { badge.Length }) > 0))
                throw new Validation().Add("value", "webapps.badgeLikeCode", ("digits", badge.Length)).ToException();
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM webapps_codes WHERE user_id = @userId AND kind = 'badge'", new { userId }) >= MaxBadges) throw new Validation().Add("value", "common.tooMany", ("max", MaxBadges)).ToException();
            // Wem er gehört, steht nicht in der Meldung: Wer es wissen darf, sieht es an der Person.
            if (!await AddAsync(tx, access, userId, "badge", badge, label)) throw WebAppsErrors.BadgeTaken.ForField("value");
            await RecordAsync(tx, access, "code.created", user, "badge", label);
        }, ct);
        attempt.Succeeded();
        return await ListAsync(access, userId, ct);
    }

    public async Task DeleteAsync(IAccess access, string userId, string id, CancellationToken ct = default) => await db.WriteAsync(async tx =>
    {
        var user = await RequireAsync(tx, access, userId);
        var row = await tx.FirstAsync<Row>("DELETE FROM webapps_codes WHERE id = @id AND user_id = @userId RETURNING *", new { id, userId }) ?? throw CommonErrors.NotFound.Error();
        // Ein verlorener Ausweis soll sofort nichts mehr nützen, auch dort nicht, wo gerade jemand damit angemeldet ist.
        await sessions.EndAtDevicesAsync(tx, userId);
        await RecordAsync(tx, access, "code.deleted", user, row.Kind, row.Label);
    }, ct);

    /// <summary>Person zu einem eingegebenen Kurzcode oder gescannten Ausweis.</summary>
    public async Task<UsedCode?> TakeAsync(DbTx tx, string? text)
    {
        var value = Normalized(text);
        if (value.Length is < 4 or > MaxBadge) return null;
        // Ein Ausweis, der wie ein Kurzcode aussieht, wird nie angelegt; sollte es doch beide geben, meldet sich niemand als der andere an.
        if (await tx.QueryAsync<Row>("SELECT * FROM webapps_codes WHERE code_hash = @hash", new { hash = Hash("sign-in", value) }) is not [var row]) return null;
        if (row.LastUsedAt is not { } used || clock.UnixMs - used.ToUnixTimeMilliseconds() >= UsedEveryMs) await tx.ExecuteAsync("UPDATE webapps_codes SET last_used_at = @now WHERE id = @Id", new { row.Id, now = clock.UnixMs });
        return new UsedCode(row.UserId, row.Kind);
    }

    /// <summary>Scanner hängen gern Zeilenende oder Tabulator an.</summary>
    private static string Normalized(string? text) => new string([.. (text ?? "").Where(c => !char.IsControl(c))]).Trim();

    private async Task<bool> AddAsync(DbTx tx, IAccess access, string userId, string kind, string value, string? label)
    {
        if (await ExistsAsync(tx, kind, value)) return false;
        await tx.ExecuteAsync("INSERT INTO webapps_codes (id, user_id, kind, code_hash, digits, label, created_at, created_by) VALUES (@id, @userId, @kind, @hash, @digits, @label, @now, @by)",
            new { id = Ids.New(), userId, kind, hash = Hash("sign-in", value), digits = kind == "code" ? value.Length : (int?)null, label, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
        return true;
    }

    private async Task<bool> ExistsAsync(DbTx tx, string kind, string value) =>
        await tx.ScalarAsync<long>("SELECT COUNT(*) FROM webapps_codes WHERE kind = @kind AND code_hash = @hash", new { kind, hash = Hash("sign-in", value) }) > 0;

    /// <summary>Eigene Codes darf jeder erneuern; fremde nur, wer die Person auch sonst verwalten dürfte.</summary>
    private async Task<UserRow> RequireAsync(DbTx tx, IAccess access, string userId)
    {
        if (access.Actor.UserId != userId) access.Require(Permissions.WebAppsStations);
        var user = await AccountStore.FindAsync(tx, userId) ?? throw CommonErrors.NotFound.Error();
        if (access.Actor.UserId != userId) await guard.RequireCoversAsync(tx, access, PrincipalKind.User, userId);
        return user;
    }

    private Task RecordAsync(DbTx tx, IAccess access, string action, UserRow user, string kind, string? label) =>
        audit.AppendAsync(tx, access.Actor, new AuditEntry("webapps", action) { Target = new AuditTarget("user", user.Id, user.UserName), Details = new { kind, label } });

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string UserId { get; set; } = "";
        public string Kind { get; set; } = "";
        public string? Label { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? LastUsedAt { get; set; }

        public WebAppCode ToCode() => new(Id, Kind, Label, CreatedAt, LastUsedAt);
    }
}

/// <summary>Einmal-Link in eine Anwendung.</summary>
/// <param name="Path">Adresse relativ zum Server; der Schlüssel steht hinter der Raute und damit in keinem Protokoll.</param>
/// <param name="ExpiresAt">Gültig bis.</param>
public sealed record WebAppLink(string Path, DateTimeOffset ExpiresAt);

/// <summary>
/// Übergabe aus einem anderen Programm: Es fordert für eine Person und eine Anwendung einen Link an, der einmal und nur kurz gilt. Die Sitzung
/// dahinter reicht nur für diese Anwendung.
/// </summary>
internal sealed class WebAppLinks(Db db, SignInService signIn, WebAppGate gate, IAccessFactory factory, IAuditLog audit, Clock clock)
{
    private static readonly TimeSpan Age = TimeSpan.FromSeconds(60);
    private readonly Throttle _redeem = new(clock, TimeSpan.FromMinutes(15));

    public async Task<WebAppLink> CreateAsync(IAccess access, string? user, string? appId, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsHandOver);
        var v = new Validation();
        user = v.Required("user", user);
        appId = v.Required("appId", appId, 100);
        v.ThrowIfInvalid();
        var person = await db.ReadAsync(async r => await AccountStore.FindAsync(r, user) ?? await AccountStore.FindByNameAsync(r, user), ct);
        var rights = person is null ? null : await factory.ForUserAsync(person.Id, ct);
        var app = rights is null ? null : await gate.FindAsync(rights, appId, ct);
        // Ob die Person, die Anwendung oder die Berechtigung fehlt, erfährt der Aufrufer nicht einzeln.
        if (person is null || app is null) throw CommonErrors.NotFound.Error();
        var key = SecretKeys.NewSessionKey();
        var expires = clock.Now + Age;
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("INSERT INTO webapps_links (id, key_hash, user_id, app_id, created_by, expires_at) VALUES (@id, @hash, @userId, @appId, @by, @expires)",
                new { id = Ids.New(), hash = SecretKeys.Hash(key), userId = person.Id, appId, by = access.Actor.ToRef().ToColumn(), expires });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("webapps", "webApp.handedOver") { Target = WebAppService.TargetOf(app), Details = new { user = person.UserName } });
        }, ct);
        return new WebAppLink($"/#/drucken/{appId}?link={key}", expires);
    }

    /// <summary>Löst einen Link ein; danach ist er verbraucht, auch wenn die Anmeldung scheitert.</summary>
    public async Task<(StartedSession Session, string AppId)> RedeemAsync(string? key, ClientInfo client, CancellationToken ct = default)
    {
        var attempt = _redeem.Enter(Networks.CountingKey(client.Address), 20);
        var result = await db.WriteAsync(async tx =>
        {
            var link = await tx.FirstAsync<LinkRow>("DELETE FROM webapps_links WHERE key_hash = @hash RETURNING *", new { hash = SecretKeys.Hash(key ?? "") });
            if (link is null || link.ExpiresAt <= clock.Now) return default;
            var started = await signIn.StartLimitedAsync(tx, link.UserId, "link", new SessionLimit(SessionLimit.WebApps, null, link.AppId, null), client);
            return (Session: started, link.AppId);
        }, ct);
        if (result.Session is null) throw WebAppsErrors.LinkInvalid.Error();
        attempt.Succeeded();
        return (result.Session, result.AppId);
    }

    private sealed class LinkRow
    {
        public string UserId { get; set; } = "";
        public string AppId { get; set; } = "";
        public DateTimeOffset ExpiresAt { get; set; }
    }
}
