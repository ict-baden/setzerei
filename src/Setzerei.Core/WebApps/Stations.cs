// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.WebApps;

/// <summary>Einstellungen der Arbeitsplätze.</summary>
public sealed record StationSettings
{
    /// <summary>Stellen eines Kurzcodes. Längere Codes sind schwerer zu erraten, kürzere schneller getippt.</summary>
    public int CodeDigits { get; init; } = 6;

    /// <summary>Überschrift der Anmeldung am Arbeitsplatz; leer = Name des Servers.</summary>
    public string? Title { get; init; }

    /// <summary>Hinweis unter der Anmeldung, z. B. wer bei Problemen hilft.</summary>
    public string? Notice { get; init; }
}

/// <summary>Arbeitsplatz: ein gemeinsam benutztes Gerät, an dem sich Bediener mit Kurzcode oder Ausweis anmelden.</summary>
public sealed record WebAppStation
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name; steht als Rechner in den Druckaufträgen.</summary>
    public required string Name { get; init; }

    /// <summary>Beschreibung, z. B. der Standort.</summary>
    public string? Description { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Drucker am Platz, der erste ist vorausgewählt. Was der Betrachter nicht sehen darf, hat keinen Namen.</summary>
    public required IReadOnlyList<NamedRef> Printers { get; init; }

    /// <summary>Nur diese Anwendungen; <c>null</c> = alle, für die sich jemand anmelden darf.</summary>
    public IReadOnlyList<NamedRef>? Apps { get; init; }

    /// <summary>Anmeldung mit Kurzcode oder Ausweis.</summary>
    public required bool CodeSignIn { get; init; }

    /// <summary>Anmeldung mit Name und Kennwort.</summary>
    public required bool PasswordSignIn { get; init; }

    /// <summary>An diesem Gerät darf man sich auch mit allen seinen Rechten an der Verwaltung anmelden.</summary>
    public required bool ManagementSignIn { get; init; }

    /// <summary>Abmeldung nach so vielen Sekunden ohne Bedienung; gilt auch für Anmeldungen an der Verwaltung.</summary>
    public required int IdleSeconds { get; init; }

    /// <summary>Abmeldung nach jedem Druck.</summary>
    public required bool SignOutAfterPrint { get; init; }

    /// <summary>Ein Gerät ist eingerichtet.</summary>
    public required bool Paired { get; init; }

    /// <summary>Seit wann.</summary>
    public DateTimeOffset? PairedAt { get; init; }

    /// <summary>Browser und System des Geräts.</summary>
    public string? PairedClient { get; init; }

    /// <summary>Zuletzt gesehen.</summary>
    public DateTimeOffset? LastSeenAt { get; init; }

    /// <summary>Von welcher Adresse.</summary>
    public string? LastAddress { get; init; }

    /// <summary>Bis dahin nimmt der Arbeitsplatz nach zu vielen falschen Eingaben weder Kurzcode noch Ausweis an; <c>null</c> = nicht gesperrt.</summary>
    public DateTimeOffset? LockedUntil { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Neuer oder geänderter Arbeitsplatz; nur angegebene Felder.</summary>
public sealed record WebAppStationInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Beschreibung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public Optional<bool> Enabled { get; init; }

    /// <summary>Drucker am Platz.</summary>
    public Optional<IReadOnlyList<string>> PrinterIds { get; init; }

    /// <summary>Nur diese Anwendungen; <c>null</c> = alle.</summary>
    public Optional<IReadOnlyList<string>?> AppIds { get; init; }

    /// <summary>Anmeldung mit Kurzcode oder Ausweis.</summary>
    public Optional<bool> CodeSignIn { get; init; }

    /// <summary>Anmeldung mit Name und Kennwort.</summary>
    public Optional<bool> PasswordSignIn { get; init; }

    /// <summary>Anmeldung an der Verwaltung mit allen Rechten.</summary>
    public Optional<bool> ManagementSignIn { get; init; }

    /// <summary>Abmeldung nach so vielen Sekunden ohne Bedienung (30 bis 3600).</summary>
    public Optional<int> IdleSeconds { get; init; }

    /// <summary>Abmeldung nach jedem Druck.</summary>
    public Optional<bool> SignOutAfterPrint { get; init; }
}

/// <summary>Einrichtungscode für ein Gerät.</summary>
public sealed record StationPairing(string Code, DateTimeOffset ExpiresAt);

/// <summary>Zeile von <c>webapps_stations</c>.</summary>
internal sealed record StationRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool Enabled { get; set; }
    public string PrinterIds { get; set; } = "[]";
    public string? AppIds { get; set; }
    public bool CodeSignIn { get; set; }
    public bool PasswordSignIn { get; set; }
    public bool ManagementSignIn { get; set; }
    public int IdleSeconds { get; set; }
    public bool SignOutAfterPrint { get; set; }
    public string? KeyHash { get; set; }
    public DateTimeOffset? PairedAt { get; set; }
    public string? PairedClient { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public string? LastAddress { get; set; }
    public int Version { get; set; }
}

/// <summary>Arbeitsplätze verwalten, Geräte einrichten und Bediener daran anmelden.</summary>
internal sealed class StationService(
    Db db, WebAppChecks checks, SessionService sessions, SignInService signIn, WebAppCodes codes, IAuditLog audit, IEventHub events, ISettings settings, Clock clock, Printers.IPrinterDirectory? directory = null)
{
    private const long SeenEveryMs = 60_000;
    private static readonly TimeSpan PairingAge = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan FailureDay = TimeSpan.FromDays(1);
    private readonly Throttle _pairing = new(clock, TimeSpan.FromMinutes(15));

    /// <summary>Fehlversuche mit Kurzcode je Arbeitsplatz in 15 Minuten.</summary>
    public const int MaxFailures = 5;

    /// <summary>Fehlversuche je Arbeitsplatz am Tag: Sechs Ziffern hielten geduldigem Probieren sonst nicht stand.</summary>
    public const int MaxFailuresPerDay = 50;

    private static readonly ListDefinition Stations = new ListDefinition("s.*", "webapps_stations s", "s.id")
        .Text("name", "s.name", "s.name_key").Time("lastSeenAt", "s.last_seen_at", nullable: true).Token("paired", "(CASE WHEN s.key_hash IS NULL THEN 'no' ELSE 'yes' END)")
        .Search("s.name", "COALESCE(s.description, '')").DefaultSort("name");

    public async Task<Page<WebAppStation>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsStations);
        return await db.ReadAsync(async r =>
        {
            var page = await Stations.PageAsync<StationRow>(r, query);
            var items = await MapAsync(r, access, page.Items);
            return new Page<WebAppStation>(items, page.Next, page.Total);
        }, ct);
    }

    public Task<WebAppStation> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsStations);
        return db.ReadAsync(async r => (await MapAsync(r, access, [await LoadAsync(r, id, null)]))[0], ct);
    }

    public async Task<WebAppStation> CreateAsync(IAccess access, WebAppStationInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsStations);
        var station = Apply(new StationRow { Id = Ids.New(), Enabled = true, CodeSignIn = true, PasswordSignIn = true, ManagementSignIn = true, IdleSeconds = 120 }, input);
        await checks.RequirePrintersAsync(access, SetzereiJson.ReadList(station.PrinterIds), "printerIds", ct);
        await db.WriteAsync(async tx =>
        {
            await RequireValidAsync(tx, station, nameChanged: true);
            await tx.ExecuteAsync(
                """
                INSERT INTO webapps_stations (id, name, name_key, description, enabled, printer_ids, app_ids, code_sign_in, password_sign_in, management_sign_in, idle_seconds, sign_out_after_print, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Description, @Enabled, @PrinterIds, @AppIds, @CodeSignIn, @PasswordSignIn, @ManagementSignIn, @IdleSeconds, @SignOutAfterPrint, @now, @by, @now, @by, 1)
                """, Args(station, access));
            await RecordAsync(tx, access.Actor, "station.created", station, Difference(new StationRow(), station), "created");
        }, ct);
        return await GetAsync(access, station.Id, ct);
    }

    public async Task<WebAppStation> UpdateAsync(IAccess access, string id, WebAppStationInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsStations);
        var known = await db.ReadAsync(r => LoadAsync(r, id, version), ct);
        await checks.RequirePrintersAsync(access, SetzereiJson.ReadList(Apply(known, input).PrinterIds).Except(SetzereiJson.ReadList(known.PrinterIds)), "printerIds", ct);
        await db.WriteAsync(async tx =>
        {
            var old = await LoadAsync(tx, id, version);
            var station = Apply(old, input);
            await RequireValidAsync(tx, station, NameKey.Of(old.Name) != NameKey.Of(station.Name));
            var changes = Difference(old, station);
            if (!changes.Any) return;
            await tx.ExecuteOneAsync(
                """
                UPDATE webapps_stations SET name = @Name, name_key = @nameKey, description = @Description, enabled = @Enabled, printer_ids = @PrinterIds, app_ids = @AppIds, code_sign_in = @CodeSignIn,
                    password_sign_in = @PasswordSignIn, management_sign_in = @ManagementSignIn, idle_seconds = @IdleSeconds, sign_out_after_print = @SignOutAfterPrint, updated_at = @now, updated_by = @by, version = version + 1
                WHERE id = @Id AND version = @Version
                """, Args(station, access));
            // Wer gerade angemeldet ist, arbeitet mit den alten Regeln; eine neue Anmeldung bringt die neuen.
            if (!station.Enabled || station.IdleSeconds != old.IdleSeconds || station.ManagementSignIn != old.ManagementSignIn) await sessions.EndForDeviceAsync(tx, id);
            await RecordAsync(tx, access.Actor, "station.updated", station, changes, "updated");
        }, ct);
        return await GetAsync(access, id, ct);
    }

    public Task DeleteAsync(IAccess access, string id, int? version, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsStations);
        return db.WriteAsync(async tx =>
        {
            var station = await LoadAsync(tx, id, version);
            await tx.ExecuteOneAsync("DELETE FROM webapps_stations WHERE id = @id", new { id });
            await sessions.EndForDeviceAsync(tx, id);
            await RecordAsync(tx, access.Actor, "station.deleted", station, new AuditChanges(), "deleted");
        }, ct);
    }

    // ---- Gerät einrichten ----

    /// <summary>Code, mit dem ein Gerät zu diesem Arbeitsplatz wird. Das bisherige bleibt, bis er benutzt wird.</summary>
    public Task<StationPairing> StartPairingAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsStations);
        return db.WriteAsync(async tx =>
        {
            var station = await LoadAsync(tx, id, null);
            var code = PairingCode();
            var expires = clock.Now + PairingAge;
            await tx.ExecuteAsync("UPDATE webapps_stations SET pairing_hash = @hash, pairing_expires_at = @expires WHERE id = @id", new { id, hash = codes.Hash("pairing", code), expires });
            await RecordAsync(tx, access.Actor, "station.pairingStarted", station, new AuditChanges(), "updated");
            return new StationPairing($"{code[..4]}-{code[4..]}", expires);
        }, ct);
    }

    /// <summary>Trennt das Gerät; dort angemeldete Personen sind sofort abgemeldet.</summary>
    public async Task<WebAppStation> UnpairAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsStations);
        await db.WriteAsync(async tx =>
        {
            var station = await LoadAsync(tx, id, null);
            await tx.ExecuteAsync("UPDATE webapps_stations SET key_hash = NULL, pairing_hash = NULL, pairing_expires_at = NULL, paired_at = NULL, paired_client = NULL WHERE id = @id", new { id });
            await sessions.EndForDeviceAsync(tx, id);
            await RecordAsync(tx, access.Actor, "station.unpaired", station, new AuditChanges(), "updated");
        }, ct);
        return await GetAsync(access, id, ct);
    }

    /// <summary>Macht das aufrufende Gerät zum Arbeitsplatz und liefert seinen Schlüssel.</summary>
    public async Task<(string Key, StationRow Station)> PairAsync(string? code, ClientInfo client, CancellationToken ct = default)
    {
        var attempt = _pairing.Enter(Networks.CountingKey(client.Address), 10);
        var key = SecretKeys.NewSessionKey();
        var hash = codes.Hash("pairing", new string([.. (code ?? "").Where(char.IsAsciiLetterOrDigit)]).ToUpperInvariant());
        var station = await db.WriteAsync(async tx =>
        {
            var found = await tx.FirstAsync<StationRow>("SELECT * FROM webapps_stations WHERE pairing_hash = @hash AND pairing_expires_at > @now AND enabled = 1", new { hash, now = clock.UnixMs })
                ?? throw WebAppsErrors.PairingInvalid.ForField("code");
            await tx.ExecuteOneAsync(
                "UPDATE webapps_stations SET key_hash = @keyHash, pairing_hash = NULL, pairing_expires_at = NULL, paired_at = @now, paired_client = @browser, last_seen_at = @now, last_address = @Address WHERE id = @Id",
                new { found.Id, keyHash = SecretKeys.Hash(key), now = clock.UnixMs, browser = ClientNames.Describe(client.UserAgent), client.Address });
            await sessions.EndForDeviceAsync(tx, found.Id);
            await RecordAsync(tx, Actor.Anonymous(client.Address), "station.paired", found, new AuditChanges(), "updated");
            return found;
        }, ct);
        attempt.Succeeded();
        return (key, station);
    }

    /// <summary>Arbeitsplatz zum Schlüssel eines Geräts; <c>null</c>, wenn getrennt oder ausgeschaltet.</summary>
    public async Task<StationRow?> FindAsync(string? key, string? address, CancellationToken ct = default)
    {
        if (key is not { Length: >= 40 and <= 64 }) return null;
        var station = await db.ReadAsync(r => r.FirstAsync<StationRow>("SELECT * FROM webapps_stations WHERE key_hash = @hash AND enabled = 1", new { hash = SecretKeys.Hash(key) }), ct);
        if (station is not null && (station.LastSeenAt is not { } seen || clock.Now - seen >= TimeSpan.FromMilliseconds(SeenEveryMs)))
        {
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE webapps_stations SET last_seen_at = @now, last_address = @address WHERE id = @Id", new { station.Id, now = clock.UnixMs, address }), ct);
        }
        return station;
    }

    // ---- Anmelden ----

    /// <summary>Meldet eine Person mit Kurzcode oder Ausweis an, beschränkt auf die Anwendungen dieses Arbeitsplatzes.</summary>
    public async Task<StartedSession> SignInAsync(StationRow station, string? code, ClientInfo client, CancellationToken ct = default)
    {
        if (!station.CodeSignIn) throw WebAppsErrors.MethodOff.Error();
        var started = await db.WriteAsync(async tx =>
        {
            // Sperrt die Zeile, damit gleichzeitige Versuche nacheinander zählen, auch wenn sie bei verschiedenen Knoten ankommen.
            await tx.ExecuteOneAsync("UPDATE webapps_stations SET last_seen_at = @now WHERE id = @Id", new { station.Id, now = clock.UnixMs });
            // Eine Eingabe während der Sperre wird nicht geprüft und zählt deshalb auch nicht: Sonst verlängerte jeder richtige Code die Sperre.
            if ((await LockedAsync(tx, [station.Id])).TryGetValue(station.Id, out var until)) throw WebAppsErrors.CodesLocked.With(("retryAfter", Math.Max(1, (int)Math.Ceiling((until - clock.Now).TotalSeconds))), ("until", until), ("password", station.PasswordSignIn));
            if (await codes.TakeAsync(tx, code) is { } found && await signIn.StartLimitedAsync(tx, found.UserId, found.Kind, LimitOf(station), client) is { } session) return session;
            await tx.ExecuteAsync("INSERT INTO webapps_station_failures (id, station_id, failed_at) VALUES (@id, @stationId, @now)", new { id = Ids.New(), stationId = station.Id, now = clock.UnixMs });
            await audit.AppendAsync(tx, Actor.Anonymous(client.Address), new AuditEntry("webapps", "station.signInFailed") { Success = false, Target = TargetOf(station) });
            if ((await LockedAsync(tx, [station.Id])).Count > 0) events.PublishAfter(tx, WebAppsTopics.Stations, new { id = station.Id, change = "locked" });
            return null;
        }, ct);
        return started ?? throw WebAppsErrors.CodeWrong.Error();
    }

    /// <summary>Hebt die Sperre nach falschen Eingaben auf.</summary>
    public async Task<WebAppStation> UnlockAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsStations);
        await db.WriteAsync(async tx =>
        {
            var station = await LoadAsync(tx, id, null);
            if (await tx.ExecuteAsync("DELETE FROM webapps_station_failures WHERE station_id = @id", new { id }) == 0) return;
            await RecordAsync(tx, access.Actor, "station.unlocked", station, new AuditChanges(), "updated");
        }, ct);
        return await GetAsync(access, id, ct);
    }

    /// <summary>Gesperrte unter diesen Arbeitsplätzen und das Ende der Sperre.</summary>
    private async Task<IReadOnlyDictionary<string, DateTimeOffset>> LockedAsync(DbSession session, IReadOnlyList<string> ids)
    {
        var now = clock.Now;
        var rows = await session.QueryAsync<FailureRow>("SELECT station_id, failed_at FROM webapps_station_failures WHERE station_id {IN ids} AND failed_at > @since ORDER BY failed_at DESC", new { ids = JsonList.Of(ids), since = now - FailureDay });
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var station in rows.GroupBy(r => r.StationId))
        {
            var times = station.Select(r => r.FailedAt).ToList();
            // Gesperrt ist, solange der so-und-so-vielte Fehlversuch von hinten noch im Fenster liegt.
            DateTimeOffset?[] ends = [times.Count >= MaxFailures ? times[MaxFailures - 1] + FailureWindow : null, times.Count >= MaxFailuresPerDay ? times[MaxFailuresPerDay - 1] + FailureDay : null];
            if (ends.Max() is { } end && end > now) result[station.Key] = end;
        }
        return result;
    }

    private sealed class FailureRow
    {
        public string StationId { get; set; } = "";
        public DateTimeOffset FailedAt { get; set; }
    }

    /// <summary>Meldet eine Person mit Name und Kennwort an, mit denselben Beschränkungen.</summary>
    public Task<StartedSession> SignInAsync(StationRow station, string? userName, string? password, string? provider, ClientInfo client, CancellationToken ct = default) =>
        station.PasswordSignIn ? signIn.SignInAsync(userName, password, provider, client, ct, LimitOf(station)) : throw WebAppsErrors.MethodOff.Error();

    /// <summary>
    /// Gerät, an dem sich jemand mit allen Rechten anmelden will; <c>null</c>, wenn es kein Arbeitsplatz ist. Auch diese Sitzung endet nach der Zeit des
    /// Arbeitsplatzes: Der Nächste am Gerät soll keine Verwaltung vorfinden.
    /// </summary>
    public static SharedDevice DeviceOf(StationRow station) => station.ManagementSignIn ? new SharedDevice(station.Id, station.IdleSeconds) : throw WebAppsErrors.MethodOff.Error();

    /// <summary>Arbeitsplatz zu einer Kennung; <c>null</c>, wenn getrennt oder ausgeschaltet.</summary>
    public Task<StationRow?> FindByIdAsync(string id, CancellationToken ct = default) => db.ReadAsync(r => r.FirstAsync<StationRow>("SELECT * FROM webapps_stations WHERE id = @id AND key_hash IS NOT NULL AND enabled = 1", new { id }), ct);

    private static SessionLimit LimitOf(StationRow station) => new(SessionLimit.WebApps, station.Id, null, station.IdleSeconds);

    // ---- Hilfen ----

    /// <summary>Acht Zeichen ohne solche, die sich verwechseln lassen.</summary>
    private static string PairingCode() => RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZ23456789", 8);

    private static StationRow Apply(StationRow old, WebAppStationInput input)
    {
        var v = new Validation();
        var printers = input.PrinterIds.HasValue ? WebAppRules.Ids(input.PrinterIds.Value) : null;
        if (printers?.Count > 100) v.Add("printerIds", "common.tooMany", ("max", 100));
        var apps = input.AppIds is { HasValue: true, Value: { } list } ? WebAppRules.Ids(list) : null;
        if (apps?.Count > 200) v.Add("appIds", "common.tooMany", ("max", 200));
        var station = old with
        {
            Name = input.Name.HasValue || old.Name.Length == 0 ? v.Required("name", input.Name.Value, 100) : old.Name,
            Description = input.Description.HasValue ? v.Text("description", input.Description.Value, 500, multiline: true) : old.Description,
            Enabled = input.Enabled.Or(old.Enabled),
            PrinterIds = printers is null ? old.PrinterIds : JsonList.Of(printers),
            AppIds = !input.AppIds.HasValue ? old.AppIds : apps is null ? null : JsonList.Of(apps),
            CodeSignIn = input.CodeSignIn.Or(old.CodeSignIn),
            PasswordSignIn = input.PasswordSignIn.Or(old.PasswordSignIn),
            ManagementSignIn = input.ManagementSignIn.Or(old.ManagementSignIn),
            IdleSeconds = input.IdleSeconds.Or(old.IdleSeconds),
            SignOutAfterPrint = input.SignOutAfterPrint.Or(old.SignOutAfterPrint),
        };
        v.Range("idleSeconds", station.IdleSeconds, 30, 3600);
        if (station is { CodeSignIn: false, PasswordSignIn: false }) v.Add("codeSignIn", "webapps.noSignInMethod");
        v.ThrowIfInvalid();
        return station;
    }

    private static async Task RequireValidAsync(DbTx tx, StationRow station, bool nameChanged)
    {
        if (nameChanged && await tx.ScalarAsync<long>("SELECT COUNT(*) FROM webapps_stations WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(station.Name), station.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
        await AccountStore.ExistingAsync(tx, "webapps_apps", SetzereiJson.ReadList(station.AppIds), "appIds");
    }

    private object Args(StationRow s, IAccess access) => new
    {
        s.Id, s.Name, nameKey = NameKey.Of(s.Name), s.Description, s.Enabled, s.PrinterIds, s.AppIds, s.CodeSignIn, s.PasswordSignIn, s.ManagementSignIn, s.IdleSeconds, s.SignOutAfterPrint, s.Version, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(),
    };

    private static AuditChanges Difference(StationRow old, StationRow current) => new AuditChanges()
        .Add("name", old.Name, current.Name).Add("description", old.Description, current.Description).Add("enabled", old.Enabled, current.Enabled)
        .Add("printers", SetzereiJson.ReadList(old.PrinterIds), SetzereiJson.ReadList(current.PrinterIds)).Add("apps", SetzereiJson.Read<string[]>(old.AppIds), SetzereiJson.Read<string[]>(current.AppIds))
        .Add("codeSignIn", old.CodeSignIn, current.CodeSignIn).Add("passwordSignIn", old.PasswordSignIn, current.PasswordSignIn).Add("managementSignIn", old.ManagementSignIn, current.ManagementSignIn).Add("idleSeconds", old.IdleSeconds, current.IdleSeconds)
        .Add("signOutAfterPrint", old.SignOutAfterPrint, current.SignOutAfterPrint);

    private static async Task<StationRow> LoadAsync(DbSession session, string id, int? version)
    {
        var station = await session.FirstAsync<StationRow>("SELECT * FROM webapps_stations WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || station.Version == version ? station : throw CommonErrors.Changed.With(("version", station.Version));
    }

    private async Task<IReadOnlyList<WebAppStation>> MapAsync(DbSession session, IAccess access, IReadOnlyList<StationRow> rows)
    {
        var printers = directory is null ? new Dictionary<string, Printers.PrinterInfo>() : await directory.GetAsync(session, [.. rows.SelectMany(r => SetzereiJson.ReadList(r.PrinterIds)).Distinct()]);
        var apps = (await session.QueryAsync<AppRow>("SELECT id, name FROM webapps_apps WHERE id {IN ids}", new { ids = JsonList.Of(rows.SelectMany(r => SetzereiJson.ReadList(r.AppIds)).Distinct()) }))
            .ToDictionary(a => a.Id, a => a.Name, StringComparer.Ordinal);
        var locked = await LockedAsync(session, [.. rows.Select(r => r.Id)]);
        return
        [
            .. rows.Select(s => new WebAppStation
            {
                Id = s.Id, Name = s.Name, Description = s.Description, Enabled = s.Enabled, CodeSignIn = s.CodeSignIn, PasswordSignIn = s.PasswordSignIn, ManagementSignIn = s.ManagementSignIn, IdleSeconds = s.IdleSeconds, SignOutAfterPrint = s.SignOutAfterPrint,
                LockedUntil = locked.TryGetValue(s.Id, out var until) ? until : null,
                Printers = [.. SetzereiJson.ReadList(s.PrinterIds).Where(printers.ContainsKey).Select(p => new NamedRef(p, access.HasPrinterGroup(printers[p].GroupId, PrinterRight.See) ? printers[p].Name : ""))],
                Apps = s.AppIds is null ? null : [.. SetzereiJson.ReadList(s.AppIds).Where(apps.ContainsKey).Select(a => new NamedRef(a, apps[a]))],
                Paired = s.KeyHash is not null, PairedAt = s.PairedAt, PairedClient = s.PairedClient, LastSeenAt = s.LastSeenAt, LastAddress = s.LastAddress, Version = s.Version,
            }),
        ];
    }

    private static AuditTarget TargetOf(StationRow station) => new("webAppStation", station.Id, station.Name);

    private async Task RecordAsync(DbTx tx, Actor actor, string action, StationRow station, AuditChanges changes, string change)
    {
        await audit.AppendAsync(tx, actor, new AuditEntry("webapps", action) { Target = TargetOf(station), Changes = changes.Items });
        events.PublishAfter(tx, WebAppsTopics.Stations, new { id = station.Id, change });
    }

    /// <summary>Überschrift und Hinweis der Anmeldung.</summary>
    public Task<StationSettings> SettingsAsync(CancellationToken ct) => settings.GetAsync<StationSettings>(ct);
}
