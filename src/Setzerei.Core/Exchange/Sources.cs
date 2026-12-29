// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Exchange;

/// <summary>Was ein Abgleich holt und wie er sich hier verhält.</summary>
public sealed record SyncDefinition
{
    /// <summary>Kennungen von Ordnern der Quelle, samt Unterordnern; <c>null</c> = alles, was sie zeigt.</summary>
    public IReadOnlyList<string>? Folders { get; init; }

    /// <summary>Was außer Dateien geholt wird.</summary>
    public ExchangeParts Parts { get; init; } = new();

    /// <summary>Ordner hier, unter dem die Ordner der Quelle entstehen; <c>null</c> = die Wurzel.</summary>
    public string? TargetFolderId { get; init; }

    /// <summary>Geholte Ordner und Dateien hier gegen Änderungen von Hand sperren.</summary>
    public bool Protect { get; init; } = true;

    /// <summary>Was an der Quelle stillgelegt wird, auch hier stilllegen.</summary>
    public bool Retire { get; init; } = true;

    /// <summary>Was geschieht, wenn eine Datei hier geändert wurde oder ihr Name vergeben ist und niemand gefragt werden kann.</summary>
    public ConflictPolicy OnConflict { get; init; } = ConflictPolicy.Ask;

    /// <summary>Zeitplan; <c>null</c> = nur von Hand.</summary>
    public SyncSchedule? Schedule { get; init; }
}

/// <summary>Umgang mit Konflikten.</summary>
public enum ConflictPolicy
{
    /// <summary>Nichts ändern und auf eine Entscheidung warten.</summary>
    Ask,

    /// <summary>Der Stand der Quelle gewinnt; der hiesige bleibt als ältere Fassung erhalten.</summary>
    Take,
}

/// <summary>Zeitplan eines Abgleichs.</summary>
public sealed record SyncSchedule
{
    /// <summary>In Abständen oder zu festen Zeiten.</summary>
    public ScheduleKind Kind { get; init; } = ScheduleKind.Times;

    /// <summary>Abstand in Minuten.</summary>
    public int Minutes { get; init; } = 60;

    /// <summary>Uhrzeiten <c>HH:mm</c> in der Zeitzone des Servers.</summary>
    public IReadOnlyList<string> Times { get; init; } = [];

    /// <summary>Wochentage; leer = jeden Tag.</summary>
    public IReadOnlyList<DayOfWeek> Days { get; init; } = [];

    internal DateTimeOffset? Next(DateTimeOffset after, TimeZoneInfo zone) => Schedules.Next(new ScheduleSource { Kind = Kind, Minutes = Minutes, Times = Times, Days = Days }, after, zone);
}

/// <summary>Eine Quelle, von der dieser Server Freigegebenes holt.</summary>
public sealed record SourceItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Adresse.</summary>
    public required string Url { get; init; }

    /// <summary>Fingerabdruck (SHA-256) eines Zertifikats, dem ausdrücklich vertraut wird.</summary>
    public string? Certificate { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Was geholt wird.</summary>
    public required SyncDefinition Definition { get; init; }

    /// <summary>Pfad des Zielordners; <c>null</c>, wenn es ihn nicht mehr gibt.</summary>
    public string? TargetPath { get; init; }

    /// <summary>Wie sich die Quelle zuletzt gemeldet hat.</summary>
    public FeedHello? Remote { get; init; }

    /// <summary>Nächster geplanter Lauf.</summary>
    public DateTimeOffset? NextRunAt { get; init; }

    /// <summary>Zuletzt erreicht oder versucht.</summary>
    public DateTimeOffset? LastCheckAt { get; init; }

    /// <summary>Warum es zuletzt nicht ging.</summary>
    public ErrorInfo? LastError { get; init; }

    /// <summary>Letzter abgeschlossener Lauf.</summary>
    public SyncRunItem? LastRun { get; init; }

    /// <summary>Offener Lauf oder offene Vorschau.</summary>
    public SyncRunItem? OpenRun { get; init; }

    /// <summary>Dateien hier, die von dieser Quelle stammen.</summary>
    public required int Files { get; init; }

    /// <summary>Dateien, die es an der Quelle nicht mehr gibt.</summary>
    public required int Gone { get; init; }

    /// <summary>Dateien, deren Freigabe die Quelle zurückgenommen hat und die hier noch in Betrieb sind.</summary>
    public required int Withdrawn { get; init; }

    /// <summary>Verweise ohne Zuordnung.</summary>
    public required int Unmapped { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Neue oder geänderte Quelle.</summary>
public sealed record SourceInput
{
    /// <summary>Name; leer = Name, mit dem sich die Quelle meldet.</summary>
    public Optional<string?> Name { get; init; }

    /// <summary>Adresse, z. B. <c>https://etiketten-test.example.com</c>.</summary>
    public Optional<string?> Url { get; init; }

    /// <summary>Schlüssel, den die Quelle für diesen Server ausgestellt hat; wird nie wieder ausgegeben.</summary>
    public Optional<string?> Key { get; init; }

    /// <summary>Fingerabdruck eines Zertifikats, dem ausdrücklich vertraut wird; <c>null</c> = übliche Prüfung.</summary>
    public Optional<string?> Certificate { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public Optional<bool> Enabled { get; init; }

    /// <summary>Was geholt wird.</summary>
    public Optional<SyncDefinition?> Definition { get; init; }

    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }
}

/// <summary>Probe einer Quelle; ohne Angaben gilt, was gespeichert ist.</summary>
public sealed record SourceProbeInput
{
    /// <summary>Gespeicherte Quelle, deren Schlüssel gilt, wenn keiner angegeben ist.</summary>
    public string? Id { get; init; }

    /// <summary>Adresse.</summary>
    public string? Url { get; init; }

    /// <summary>Schlüssel.</summary>
    public string? Key { get; init; }

    /// <summary>Fingerabdruck des Zertifikats.</summary>
    public string? Certificate { get; init; }
}

/// <summary>Was eine Quelle zeigt: für die Auswahl der Ordner.</summary>
public sealed record SourceProbe(FeedHello Source, IReadOnlyList<SourceFolder> Folders, int RootFiles, IReadOnlyDictionary<string, int> Objects);

/// <summary>Ordner einer Quelle mit der Zahl der Dateien darin, ohne Unterordner.</summary>
public sealed record SourceFolder(string Id, string? ParentId, string Name, bool Passage, int Files);

/// <summary>Zuordnung eines Verweises der Quelle zu etwas hier.</summary>
public sealed record MappingItem
{
    /// <summary>Art.</summary>
    public required ExchangeReferenceKind Kind { get; init; }

    /// <summary>Kennung an der Quelle.</summary>
    public required string RemoteId { get; init; }

    /// <summary>Name an der Quelle.</summary>
    public required string RemoteName { get; init; }

    /// <summary>Kennung hier.</summary>
    public string? LocalId { get; init; }

    /// <summary>Name hier; <c>null</c>, wenn nichts zugeordnet ist oder es das nicht mehr gibt.</summary>
    public string? LocalName { get; init; }
}

/// <summary>Neue Zuordnung; ohne Kennung hier wird sie gelöst.</summary>
public sealed record MappingInput(ExchangeReferenceKind Kind, string RemoteId, string? LocalId);

/// <summary>Zeile aus <c>exchange_sources</c>.</summary>
internal sealed record SourceRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Secret { get; set; } = "";
    public string? Certificate { get; set; }
    public bool Enabled { get; set; }
    public string Definition { get; set; } = "{}";
    public bool Protect { get; set; }
    public string? RemoteId { get; set; }
    public string? Remote { get; set; }
    public DateTimeOffset? NextRunAt { get; set; }
    public DateTimeOffset? LastCheckAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int Version { get; set; }

    public SyncDefinition Plan => SetzereiJson.Read<SyncDefinition>(Definition) ?? new SyncDefinition();

    public static async Task<SourceRow> LoadAsync(DbSession session, string id, int? version = null)
    {
        var row = await session.FirstAsync<SourceRow>("SELECT * FROM exchange_sources WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || row.Version == version ? row : throw CommonErrors.Changed.With(("version", row.Version));
    }
}

/// <summary>Quellen des Abgleichs: Adresse, Schlüssel, Umfang, Zeitplan und Zuordnungen.</summary>
internal sealed class SourceService(
    Db db, LibraryTrees trees, FeedClient client, ISecretProtector secrets, ISettings settings, ExchangeInstance instance, ExchangeSignal signal, IAuditLog audit, IEventHub events, Clock clock)
{
    public const string Purpose = "exchange.source";

    /// <summary>Kürzester Abstand zweier Läufe in Minuten.</summary>
    public const int MinInterval = 15;

    private const int MaxSources = 50;

    private static readonly ListDefinition Sources = new ListDefinition("s.*", "exchange_sources s", "s.id")
        .Text("name", "s.name", "s.name_key").Text("url", "s.url").Flag("enabled", "s.enabled").Time("nextRunAt", "s.next_run_at", nullable: true).Time("createdAt", "s.created_at").Search("s.name", "s.url").DefaultSort("name");

    public async Task<Page<SourceItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await db.ReadAsync(async r =>
        {
            var page = await Sources.PageAsync<SourceRow>(r, query);
            return new Page<SourceItem>(await MapAsync(r, page.Items), page.Next, page.Total);
        }, ct);
    }

    public async Task<SourceItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await db.ReadAsync(r => DetailAsync(r, id), ct);
    }

    /// <summary>Fragt eine Quelle, was sie zeigt. Ändert nichts, prüft aber Adresse, Zertifikat und Schlüssel.</summary>
    public async Task<SourceProbe> ProbeAsync(IAccess access, SourceProbeInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        var old = input.Id is null ? null : await db.ReadAsync(r => SourceRow.LoadAsync(r, input.Id), ct);
        var validation = new Validation();
        var url = input.Url is null && old is not null ? old.Url : UrlOf(validation, input.Url);
        var certificate = input.Certificate is null ? old?.Certificate : CertificateOf(validation, input.Certificate);
        // Ein gespeicherter Schlüssel geht nur an die Adresse, für die er eingetragen wurde.
        var key = !string.IsNullOrWhiteSpace(input.Key) ? KeyOf(validation, input.Key) : old is not null && url == old.Url ? secrets.Unprotect(Purpose, old.Secret) : KeyOf(validation, null);
        validation.ThrowIfInvalid();
        var manifest = await client.ManifestAsync(new FeedAddress(url, key, certificate), ct);
        await RequireOtherAsync(manifest.Source, old, ct);
        var counts = manifest.Files.CountBy(f => f.FolderId ?? "").ToDictionary(c => c.Key, c => c.Value);
        return new SourceProbe(manifest.Source, [.. manifest.Folders.Select(f => new SourceFolder(f.Id, f.ParentId, f.Name, f.Passage, counts.GetValueOrDefault(f.Id)))], counts.GetValueOrDefault(""),
            manifest.Objects.CountBy(o => o.Kind).ToDictionary(c => EnumText.Of(c.Key), c => c.Value));
    }

    public async Task<SourceItem> CreateAsync(IAccess access, SourceInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        var (row, hello, _) = await ApplyAsync(new SourceRow { Id = Ids.New(), Enabled = true }, input, creating: true, ct);
        return await db.WriteAsync(async tx =>
        {
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM exchange_sources") >= MaxSources) throw new Validation().Add("name", "common.tooMany", ("max", MaxSources)).ToException();
            await RequireTargetAsync(tx, row, null);
            await RequireFreeNameAsync(tx, row);
            await tx.ExecuteAsync(
                """
                INSERT INTO exchange_sources (id, name, name_key, url, secret, certificate, enabled, definition, protect, remote_id, remote, next_run_at, last_check_at, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Url, @Secret, @Certificate, @Enabled, @Definition, @Protect, @RemoteId, @Remote, @next, @now, @now, @by, @now, @by, 1)
                """,
                new
                {
                    row.Id, row.Name, nameKey = NameKey.Of(row.Name), row.Url, row.Secret, row.Certificate, row.Enabled, row.Definition, row.Protect, RemoteId = hello!.Instance, Remote = SetzereiJson.Write(hello), next = await NextAsync(tx, row),
                    now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(),
                });
            await RecordAsync(tx, access, "source.created", row, Changes(new SourceRow { Definition = "null" }, row).Secret("key"));
            return await DetailAsync(tx, row.Id);
        }, ct);
    }

    public async Task<SourceItem> UpdateAsync(IAccess access, string id, SourceInput input, int? version, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        var old = await db.ReadAsync(r => SourceRow.LoadAsync(r, id, version), ct);
        var (row, hello, keyChanged) = await ApplyAsync(old, input, creating: false, ct);
        return await db.WriteAsync(async tx =>
        {
            await SourceRow.LoadAsync(tx, id, old.Version);
            await RequireTargetAsync(tx, row, old);
            if (NameKey.Of(row.Name) != NameKey.Of(old.Name)) await RequireFreeNameAsync(tx, row);
            var changes = Changes(old, row).Secret("key", keyChanged);
            if (!changes.Any) return await DetailAsync(tx, id);
            await tx.ExecuteOneAsync(
                """
                UPDATE exchange_sources SET name = @Name, name_key = @nameKey, url = @Url, secret = @Secret, certificate = @Certificate, enabled = @Enabled, definition = @Definition, protect = @Protect,
                    remote_id = COALESCE(@remoteId, remote_id), remote = COALESCE(@remote, remote), last_error = CASE WHEN @remote IS NULL THEN last_error ELSE NULL END,
                    next_run_at = @next, updated_at = @now, updated_by = @by, version = version + 1
                WHERE id = @Id AND version = @Version
                """,
                new
                {
                    row.Id, row.Name, nameKey = NameKey.Of(row.Name), row.Url, row.Secret, row.Certificate, row.Enabled, row.Definition, row.Protect, remoteId = hello?.Instance, remote = hello is null ? null : SetzereiJson.Write(hello),
                    next = row.Definition == old.Definition && row.Enabled == old.Enabled ? row.NextRunAt?.ToUnixTimeMilliseconds() : await NextAsync(tx, row), now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), old.Version,
                });
            // Eine Vorschau zeigt den Stand nach den alten Einstellungen.
            if (row.Definition != old.Definition || row.Url != old.Url) await tx.ExecuteAsync("UPDATE exchange_runs SET state = 'outdated', is_open = 0, finished_at = @now WHERE source_id = @id AND state = 'ready'", new { id, now = clock.UnixMs });
            await RecordAsync(tx, access, "source.updated", row, changes);
            if (row.Protect != old.Protect || row.Name != old.Name) events.PublishAfter(tx, LibraryEvents.Topic, new { type = "folder", id = (string?)null, change = "updated" });
            return await DetailAsync(tx, id);
        }, ct);
    }

    /// <summary>Entfernt die Quelle. Geholte Dateien bleiben mit ihrer Herkunft; der Schreibschutz endet.</summary>
    public async Task DeleteAsync(IAccess access, string id, int? version, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        await db.WriteAsync(async tx =>
        {
            var row = await SourceRow.LoadAsync(tx, id, version);
            await tx.ExecuteOneAsync("DELETE FROM exchange_sources WHERE id = @id", new { id });
            await RecordAsync(tx, access, "source.deleted", row, new AuditChanges());
        }, ct);
    }

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return action switch
        {
            "enable" or "disable" => BulkResult.RunAsync(ids, id => UpdateAsync(access, id, new SourceInput { Enabled = action == "enable" }, null, ct)),
            "delete" => BulkResult.RunAsync(ids, id => DeleteAsync(access, id, null, ct)),
            _ => throw BulkInput.UnknownAction(),
        };
    }

    // ---- Zuordnungen ----

    public async Task<IReadOnlyList<MappingItem>> MappingsAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await db.ReadAsync(async r =>
        {
            await SourceRow.LoadAsync(r, id);
            return await MappingsAsync(r, id);
        }, ct);
    }

    public async Task<IReadOnlyList<MappingItem>> SetMappingsAsync(IAccess access, string id, IReadOnlyList<MappingInput> input, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await db.WriteAsync(async tx =>
        {
            var source = await SourceRow.LoadAsync(tx, id);
            var before = await MappingsAsync(tx, id);
            var changes = new AuditChanges();
            foreach (var map in input)
            {
                if (before.FirstOrDefault(m => m.Kind == map.Kind && m.RemoteId == map.RemoteId) is not { } old) throw CommonErrors.NotFound.Error();
                if (old.LocalId == map.LocalId) continue;
                var name = map.LocalId is null ? null : (await SyncMaps.NamesAsync(tx, map.Kind, [map.LocalId])).GetValueOrDefault(map.LocalId) ?? throw new Validation().Add($"{EnumText.Of(map.Kind)}.{map.RemoteId}", "exchange.targetGone").ToException();
                await tx.ExecuteOneAsync("UPDATE exchange_maps SET local_id = @LocalId WHERE source_id = @id AND kind = @kind AND remote_id = @RemoteId", new { id, kind = EnumText.Of(map.Kind), map.RemoteId, map.LocalId });
                changes.Add($"{EnumText.Of(map.Kind)}: {old.RemoteName}", old.LocalName, name);
            }
            if (changes.Any)
            {
                // Was wegen einer fehlenden Zuordnung liegen blieb, gilt beim nächsten Lauf wieder als neu.
                await tx.ExecuteAsync("UPDATE exchange_items SET remote_hash = NULL WHERE source_id = @id AND kind IN ('webApp', 'automation', 'connection') AND local_id IS NULL", new { id });
                await RecordAsync(tx, access, "source.mapped", source, changes);
            }
            return await MappingsAsync(tx, id);
        }, ct);
    }

    // ---- Eigene Kennung ----

    /// <summary>Kennung dieses Servers im Abgleich.</summary>
    public async Task<string> InstanceAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await instance.IdAsync(ct);
    }

    /// <summary>Neue Kennung: nötig, wenn dieser Server aus der Sicherung eines anderen entstand.</summary>
    public async Task<string> RenewInstanceAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await db.WriteAsync(async tx =>
        {
            var id = await instance.RenewAsync(tx);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("exchange", "instance.renewed"));
            return id;
        }, ct);
    }

    /// <summary>Eine Quelle, die sich als dieser Server ausgibt, ist er selbst oder eine Kopie; eine andere als bisher ist ein Versehen.</summary>
    public async Task RequireOtherAsync(FeedHello hello, SourceRow? known, CancellationToken ct)
    {
        if (hello.Instance == await instance.IdAsync(ct)) throw ExchangeErrors.SameServer.With(("name", hello.Name));
        if (known?.RemoteId is { } id && id != hello.Instance && await db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM exchange_items WHERE source_id = @Id", new { known.Id }), ct) > 0)
            throw ExchangeErrors.OtherServer.With(("name", hello.Name), ("expected", SetzereiJson.Read<FeedHello>(known.Remote)?.Name));
    }

    /// <summary>Nächster Termin ab jetzt.</summary>
    public async Task<long?> NextAsync(DbSession session, SourceRow row) =>
        row.Enabled && row.Plan.Schedule is { } schedule ? schedule.Next(clock.Now, (await settings.GetAsync<GeneralSettings>(session)).Zone())?.ToUnixTimeMilliseconds() : null;

    private async Task<(SourceRow Row, FeedHello? Hello, bool KeyChanged)> ApplyAsync(SourceRow old, SourceInput input, bool creating, CancellationToken ct)
    {
        var validation = new Validation();
        var url = creating || input.Url.HasValue ? UrlOf(validation, input.Url.Value) : old.Url;
        var certificate = input.Certificate.HasValue ? CertificateOf(validation, input.Certificate.Value) : old.Certificate;
        var newKey = input.Key.HasValue && !string.IsNullOrWhiteSpace(input.Key.Value) ? KeyOf(validation, input.Key.Value) : null;
        if (newKey is null && (creating || url != old.Url)) KeyOf(validation, null); // ein Schlüssel gehört zu seiner Adresse
        var definition = input.Definition is { HasValue: true, Value: { } given } ? Clean(given, validation) : old.Plan;
        validation.ThrowIfInvalid();
        FeedHello? hello = null;
        if (creating || newKey is not null || url != old.Url || certificate != old.Certificate)
        {
            hello = await client.HelloAsync(new FeedAddress(url, newKey ?? secrets.Unprotect(Purpose, old.Secret), certificate), ct);
            await RequireOtherAsync(hello, creating ? null : old, ct);
        }
        var name = input.Name.HasValue && !string.IsNullOrWhiteSpace(input.Name.Value) || !creating ? validation.Required("name", input.Name.HasValue ? input.Name.Value : old.Name, 100) : hello!.Name;
        validation.ThrowIfInvalid();
        return (old with
        {
            Name = name, Url = url, Certificate = certificate, Secret = newKey is null ? old.Secret : secrets.Protect(Purpose, newKey), Enabled = input.Enabled.Or(old.Enabled), Definition = SetzereiJson.Write(definition), Protect = definition.Protect,
        }, hello, newKey is not null);
    }

    /// <summary>Adresse ohne Pfad der Schnittstelle. Unverschlüsselt geht nur auf demselben Rechner: Der Schlüssel ginge sonst offen über das Netz.</summary>
    private static string UrlOf(Validation validation, string? text)
    {
        var value = validation.Required("url", text, 500);
        if (value.Length == 0) return value;
        if (!value.Contains("://", StringComparison.Ordinal)) value = "https://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.Host.Length == 0)
        {
            validation.Add("url", "exchange.urlInvalid");
            return value;
        }
        if (uri.Scheme == "http" && !uri.IsLoopback) validation.Add("url", "exchange.urlInsecure");
        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    private static string KeyOf(Validation validation, string? text)
    {
        var key = validation.Required("key", text, 200);
        if (key.Length > 0 && (key.Length is not (> 40 and < 100) || !key.StartsWith(SecretKeys.SyncPrefix, StringComparison.Ordinal) || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))) validation.Add("key", "exchange.keyFormat", ("prefix", SecretKeys.SyncPrefix));
        return key;
    }

    private static string? CertificateOf(Validation validation, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var hex = new string([.. text.Where(char.IsAsciiHexDigit)]).ToLowerInvariant();
        if (hex.Length != 64 || text.Any(c => !char.IsAsciiHexDigit(c) && c is not (':' or ' ' or '-'))) validation.Add("certificate", "exchange.certificateFormat");
        return hex;
    }

    private static SyncDefinition Clean(SyncDefinition input, Validation validation)
    {
        var folders = input.Folders?.Where(Ids.IsValid).Distinct(StringComparer.Ordinal).ToList();
        if (folders?.Count > 500) validation.Add("definition.folders", "common.tooMany", ("max", 500));
        if (folders is { Count: 0 } && input.Parts is not { Any: true }) validation.Add("definition.folders", "exchange.nothingChosen");
        var schedule = input.Schedule;
        if (schedule is { Kind: ScheduleKind.Interval }) validation.Range("definition.schedule.minutes", schedule.Minutes, MinInterval, 60 * 24 * 31);
        if (schedule is { Kind: ScheduleKind.Times })
        {
            var times = (schedule.Times ?? []).Select(t => t?.Trim() ?? "").Where(t => t.Length > 0).Distinct().Order(StringComparer.Ordinal).ToList();
            if (times.Count == 0) validation.Add("definition.schedule.times", "common.required");
            if (times.Count > 48) validation.Add("definition.schedule.times", "common.tooMany", ("max", 48));
            if (times.FirstOrDefault(t => !Schedules.TryTime(t, out _)) is { } wrong) validation.Add("definition.schedule.times", "automation.timeInvalid", ("value", wrong));
            schedule = schedule with { Times = times, Days = [.. (schedule.Days ?? []).Distinct().Order()] };
        }
        return input with { Folders = folders, Parts = input.Parts ?? new ExchangeParts(), TargetFolderId = string.IsNullOrEmpty(input.TargetFolderId) ? null : input.TargetFolderId, Schedule = schedule };
    }

    private async Task RequireTargetAsync(DbTx tx, SourceRow row, SourceRow? old)
    {
        var target = row.Plan.TargetFolderId;
        if (target is not null && target != old?.Plan.TargetFolderId && (await trees.GetAsync(tx)).Find(target) is null) throw new Validation().Add("definition.targetFolderId", "exchange.folderGone").ToException();
    }

    private static async Task RequireFreeNameAsync(DbTx tx, SourceRow row)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM exchange_sources WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(row.Name), row.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    private static AuditChanges Changes(SourceRow old, SourceRow row)
    {
        var (a, b) = (old.Plan, row.Plan);
        return new AuditChanges().Add("name", old.Name, row.Name).Add("url", old.Url, row.Url).Add("certificate", old.Certificate, row.Certificate).Add("enabled", old.Enabled, row.Enabled).Add("folders", a.Folders, b.Folders).Add("parts", a.Parts, b.Parts)
            .Add("targetFolderId", a.TargetFolderId, b.TargetFolderId).Add("protect", a.Protect, b.Protect).Add("retire", a.Retire, b.Retire).Add("onConflict", a.OnConflict, b.OnConflict).Add("schedule", a.Schedule, b.Schedule);
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, SourceRow row, AuditChanges changes)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("exchange", action) { Target = new AuditTarget("source", row.Id, row.Name), Changes = changes.Items });
        events.PublishAfter(tx, ExchangeTopics.Sync, new { type = "source", id = row.Id, change = "changed" });
        tx.AfterCommit(signal.Wake);
    }

    private static async Task<IReadOnlyList<MappingItem>> MappingsAsync(DbSession session, string sourceId)
    {
        var rows = await session.QueryAsync<MapRow>("SELECT * FROM exchange_maps WHERE source_id = @sourceId ORDER BY kind, remote_name, remote_id", new { sourceId });
        var result = new List<MappingItem>();
        foreach (var group in rows.GroupBy(m => m.Kind))
        {
            var kind = EnumText.Parse<ExchangeReferenceKind>(group.Key);
            var names = await SyncMaps.NamesAsync(session, kind, [.. group.Select(m => m.LocalId).OfType<string>()]);
            result.AddRange(group.Select(m => new MappingItem { Kind = kind, RemoteId = m.RemoteId, RemoteName = m.RemoteName, LocalId = m.LocalId, LocalName = m.LocalId is null ? null : names.GetValueOrDefault(m.LocalId) }));
        }
        return result;
    }

    private async Task<SourceItem> DetailAsync(DbSession session, string id) => (await MapAsync(session, [await SourceRow.LoadAsync(session, id)]))[0];

    private async Task<IReadOnlyList<SourceItem>> MapAsync(DbSession session, IReadOnlyList<SourceRow> rows)
    {
        var args = new { ids = JsonList.Of(rows.Select(s => s.Id)) };
        var tree = await trees.GetAsync(session);
        var open = (await session.QueryAsync<RunRow>("SELECT * FROM exchange_runs WHERE source_id {IN ids} AND is_open = 1", args)).ToLookup(r => r.SourceId);
        var last = (await session.QueryAsync<RunRow>(
            "SELECT r.* FROM exchange_runs r WHERE r.id IN (SELECT MAX(x.id) FROM exchange_runs x WHERE x.source_id {IN ids} AND x.state IN ('done', 'partial', 'failed', 'canceled') GROUP BY x.source_id)", args)).ToDictionary(r => r.SourceId);
        var counts = (await session.QueryAsync<CountRow>(
            """
            SELECT i.source_id, COUNT(*) AS files, SUM(CASE WHEN i.gone_at IS NULL THEN 0 ELSE 1 END) AS gone, SUM(CASE WHEN i.withdrawn_at IS NOT NULL AND f.retired = 0 AND f.trash_id IS NULL THEN 1 ELSE 0 END) AS withdrawn
            FROM exchange_items i LEFT JOIN library_files f ON f.id = i.local_id WHERE i.source_id {IN ids} AND i.kind = 'file' AND i.local_id IS NOT NULL GROUP BY i.source_id
            """, args)).ToDictionary(c => c.SourceId);
        var open2 = (await session.QueryAsync<CountRow>("SELECT source_id, COUNT(*) AS files FROM exchange_maps WHERE source_id {IN ids} AND local_id IS NULL GROUP BY source_id", args)).ToDictionary(c => c.SourceId);
        return
        [
            .. rows.Select(s =>
            {
                var plan = s.Plan;
                return new SourceItem
                {
                    Id = s.Id, Name = s.Name, Url = s.Url, Certificate = s.Certificate, Enabled = s.Enabled, Definition = plan, TargetPath = plan.TargetFolderId is null ? "" : tree.Find(plan.TargetFolderId) is null ? null : tree.PathOf(plan.TargetFolderId),
                    Remote = SetzereiJson.Read<FeedHello>(s.Remote), NextRunAt = s.NextRunAt, LastCheckAt = s.LastCheckAt, LastError = SetzereiJson.Read<ErrorInfo>(s.LastError), LastRun = last.GetValueOrDefault(s.Id)?.ToItem(),
                    OpenRun = open[s.Id].FirstOrDefault()?.ToItem(), Files = counts.GetValueOrDefault(s.Id)?.Files ?? 0, Gone = counts.GetValueOrDefault(s.Id)?.Gone ?? 0, Withdrawn = counts.GetValueOrDefault(s.Id)?.Withdrawn ?? 0, Unmapped = open2.GetValueOrDefault(s.Id)?.Files ?? 0,
                    CreatedAt = s.CreatedAt, CreatedBy = PrincipalRef.FromColumn(s.CreatedBy), UpdatedAt = s.UpdatedAt, Version = s.Version,
                };
            }),
        ];
    }

    private sealed class CountRow
    {
        public string SourceId { get; set; } = "";
        public int Files { get; set; }
        public int Gone { get; set; }
        public int Withdrawn { get; set; }
    }
}

/// <summary>Zeile aus <c>exchange_maps</c>.</summary>
internal sealed class MapRow
{
    public string Kind { get; set; } = "";
    public string RemoteId { get; set; } = "";
    public string RemoteName { get; set; } = "";
    public string? LocalId { get; set; }
}
