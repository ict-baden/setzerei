// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Plakette.Core.Data;
using Plakette.Core.Data.Databases;
using Plakette.Core.Extensibility;
using Plakette.Core.Model;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using DatabaseKind = Plakette.Core.Data.DatabaseKind;

namespace Setzerei.Core.Variables;

/// <summary>Anmeldung einer Datenverbindung.</summary>
public enum ConnectionLogin
{
    /// <summary>Ohne Anmeldung.</summary>
    None,

    /// <summary>Dienstkonto des Servers.</summary>
    Integrated,

    /// <summary>Benutzername und Kennwort, verschlüsselt gespeichert.</summary>
    Password,
}

/// <summary>Umgebung, für die ein Ziel gilt. Die Vorgabe gilt, wenn für die Umgebung des Servers nichts eingetragen ist.</summary>
public enum TargetEnvironment
{
    /// <summary>Alle Umgebungen ohne eigenes Ziel.</summary>
    Default,

    /// <summary>Produktion.</summary>
    Production,

    /// <summary>Test.</summary>
    Test,

    /// <summary>Entwicklung.</summary>
    Development,

    /// <summary>Etwas anderes.</summary>
    Other,
}

/// <summary>Ziel einer Datenverbindung, ohne Kennwort.</summary>
public sealed record ConnectionTarget
{
    /// <summary>Umgebung.</summary>
    public required TargetEnvironment Environment { get; init; }

    /// <summary>Server, auch <c>Server\Instanz</c>.</summary>
    public string? Server { get; init; }

    /// <summary>Port; <c>null</c> = üblicher.</summary>
    public int? Port { get; init; }

    /// <summary>Datenbank.</summary>
    public string? Database { get; init; }

    /// <summary>ODBC-Datenquelle auf dem Server.</summary>
    public string? Dsn { get; init; }

    /// <summary>Datendatei der Ablage.</summary>
    public string? FileId { get; init; }

    /// <summary>Pfad der Datendatei zum Zeitpunkt des Speicherns.</summary>
    public string? FilePath { get; init; }

    /// <summary>Anmeldung.</summary>
    public required ConnectionLogin Authentication { get; init; }

    /// <summary>Benutzername.</summary>
    public string? UserName { get; init; }

    /// <summary>Ein Kennwort ist gespeichert.</summary>
    public required bool HasPassword { get; init; }

    /// <summary>Weitere Parameter des Treibers.</summary>
    public required IReadOnlyDictionary<string, string> Parameters { get; init; }
}

/// <summary>Ziel beim Speichern und Prüfen.</summary>
public sealed record ConnectionTargetInput
{
    /// <summary>Umgebung.</summary>
    public TargetEnvironment Environment { get; init; }

    /// <summary>Server.</summary>
    public string? Server { get; init; }

    /// <summary>Port.</summary>
    public int? Port { get; init; }

    /// <summary>Datenbank.</summary>
    public string? Database { get; init; }

    /// <summary>ODBC-Datenquelle auf dem Server.</summary>
    public string? Dsn { get; init; }

    /// <summary>Datendatei der Ablage: Kennung oder Pfad.</summary>
    public string? File { get; init; }

    /// <summary>Anmeldung.</summary>
    public ConnectionLogin Authentication { get; init; }

    /// <summary>Benutzername.</summary>
    public string? UserName { get; init; }

    /// <summary>Neues Kennwort. Fehlt es, bleibt das gespeicherte – aber nur, solange Server und Benutzer gleich bleiben.</summary>
    public string? Password { get; init; }

    /// <summary>Weitere Parameter des Treibers.</summary>
    public IReadOnlyDictionary<string, string>? Parameters { get; init; }
}

/// <summary>Aufbau einer Textdatei.</summary>
public sealed record TextFileOptions
{
    /// <summary>Zeichensatz.</summary>
    public FileEncoding Encoding { get; init; } = FileEncoding.Auto;

    /// <summary>Trennzeichen; <c>\t</c> für den Tabulator.</summary>
    public string Delimiter { get; init; } = ";";

    /// <summary>Anführungszeichen; leer = keins.</summary>
    public string Qualifier { get; init; } = "\"";

    /// <summary>Erste Zeile nennt die Spalten.</summary>
    public bool HeaderRow { get; init; } = true;

    /// <summary>Erste gelesene Zeile.</summary>
    public int StartRow { get; init; } = 1;
}

/// <summary>Letzte Prüfung einer Verbindung.</summary>
public sealed record ConnectionCheck(DateTimeOffset At, bool Ok, ErrorInfo? Error);

/// <summary>Datenverbindung.</summary>
public sealed record ConnectionItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name, unter dem Vorlagen sie ansprechen.</summary>
    public required string Name { get; init; }

    /// <summary>Beschreibung.</summary>
    public string? Description { get; init; }

    /// <summary>Art.</summary>
    public required DatabaseKind Kind { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Vorlagen dürfen eigene, nur lesende SQL-Abfragen mitbringen.</summary>
    public required bool AllowQueries { get; init; }

    /// <summary>Automatiken dürfen in Tabellen schreiben.</summary>
    public required bool AllowWrites { get; init; }

    /// <summary>Unverschlüsselt zu anderen Rechnern, oder ohne Prüfung des Zertifikats.</summary>
    public required bool AllowUnencrypted { get; init; }

    /// <summary>Zeitlimit; <c>null</c> = Vorgabe des Servers.</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>Aufbau der Textdatei.</summary>
    public TextFileOptions? TextFile { get; init; }

    /// <summary>Umgebungen mit eigenem Ziel.</summary>
    public required IReadOnlyList<TargetEnvironment> Environments { get; init; }

    /// <summary>Umgebung, deren Ziel auf diesem Server gilt; <c>null</c>, wenn keines passt.</summary>
    public TargetEnvironment? ActiveEnvironment { get; init; }

    /// <summary>Kurzform des geltenden Ziels; nur mit dem Recht für Datenverbindungen.</summary>
    public string? Target { get; init; }

    /// <summary>Alle Ziele; nur in der Einzelansicht und mit dem Recht für Datenverbindungen.</summary>
    public IReadOnlyList<ConnectionTarget>? Targets { get; init; }

    /// <summary>Letzte Prüfung; nur mit dem Recht für Datenverbindungen.</summary>
    public ConnectionCheck? LastCheck { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Zuletzt geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Zuletzt geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Angaben beim Anlegen, Ändern und Prüfen einer Datenverbindung.</summary>
public sealed record ConnectionInput
{
    /// <summary>Name.</summary>
    public Optional<string?> Name { get; init; }

    /// <summary>Beschreibung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Art; nach dem Anlegen fest.</summary>
    public Optional<DatabaseKind> Kind { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public Optional<bool> Enabled { get; init; }

    /// <summary>Eigene Abfragen erlauben.</summary>
    public Optional<bool> AllowQueries { get; init; }

    /// <summary>Automatiken dürfen in Tabellen schreiben.</summary>
    public Optional<bool> AllowWrites { get; init; }

    /// <summary>Unverschlüsselt erlauben.</summary>
    public Optional<bool> AllowUnencrypted { get; init; }

    /// <summary>Zeitlimit.</summary>
    public Optional<int?> TimeoutSeconds { get; init; }

    /// <summary>Aufbau der Textdatei.</summary>
    public Optional<TextFileOptions?> TextFile { get; init; }

    /// <summary>Alle Ziele; ersetzt die bisherigen.</summary>
    public Optional<IReadOnlyList<ConnectionTargetInput>> Targets { get; init; }

    /// <summary>Fassung, auf der die Änderung beruht.</summary>
    public int? Version { get; init; }
}

/// <summary>Probe einer Verbindung, gespeichert oder nicht.</summary>
public sealed record ConnectionTestRequest
{
    /// <summary>Vorhandene Verbindung, deren gespeicherte Kennwörter gelten.</summary>
    public string? Id { get; init; }

    /// <summary>Angaben aus dem Formular; ohne sie gilt die gespeicherte Verbindung.</summary>
    public ConnectionInput? Connection { get; init; }

    /// <summary>Umgebung, deren Ziel geprüft wird; ohne Angabe das geltende.</summary>
    public TargetEnvironment? Environment { get; init; }
}

/// <summary>Ergebnis einer Probe.</summary>
/// <param name="Ok">Verbindung steht.</param>
/// <param name="Milliseconds">Dauer.</param>
/// <param name="Tables">Anzahl der Tabellen; <c>null</c>, wenn die Art keine kennt.</param>
/// <param name="Error">Was gescheitert ist.</param>
public sealed record ConnectionTestResult(bool Ok, long Milliseconds, int? Tables, ErrorInfo? Error);

/// <summary>Tabelle oder Arbeitsblatt.</summary>
public sealed record ConnectionTable(string Name);

/// <summary>Spalte.</summary>
/// <param name="Name">Name in der Datenbank.</param>
/// <param name="Type">Datentyp.</param>
/// <param name="NativeType">Datentyp, wie ihn der Treiber nennt.</param>
public sealed record ConnectionColumn(string Name, DatabaseFieldType Type, string? NativeType);

/// <summary>Beispieldaten.</summary>
/// <param name="Columns">Spalten.</param>
/// <param name="Rows">Zeilen; lange Werte gekürzt.</param>
/// <param name="Truncated">Es gibt mehr Zeilen.</param>
public sealed record ConnectionSample(IReadOnlyList<ConnectionColumn> Columns, IReadOnlyList<IReadOnlyList<string?>> Rows, bool Truncated);

/// <summary>Art der Datenverbindung, wie dieser Server sie anbietet.</summary>
/// <param name="Kind">Art.</param>
/// <param name="Source"><c>server</c>, <c>dsn</c> oder <c>file</c>.</param>
/// <param name="DefaultPort">Üblicher Port.</param>
/// <param name="Logins">Mögliche Anmeldungen.</param>
public sealed record ConnectionKindInfo(DatabaseKind Kind, string Source, int? DefaultPort, IReadOnlyList<ConnectionLogin> Logins);

/// <summary>Datenverbindungen: Pflege, Probe, Ansicht und Übergabe an Plakette.</summary>
internal sealed partial class ConnectionService(
    Db db, ISecretProtector secrets, ISettings settings, ReplacementService replacements, DataFolder folder, IAuditLog audit, IEventHub events, Clock clock, IServiceProvider services) : IDataConnections
{
    private const string Purpose = "variables.connection";
    private const int MaxTables = 5000;
    private const int MaxCell = 200;

    /// <summary>Gleichzeitige Proben; der Treiber wartet synchron und hielte sonst zu viele Threads.</summary>
    private readonly SemaphoreSlim _probes = new(8);

    /// <summary>Angebotene Arten.</summary>
    public static IReadOnlyList<ConnectionKindInfo> Kinds { get; } =
    [
        new(DatabaseKind.SqlServer, "server", 1433, [ConnectionLogin.Password, ConnectionLogin.Integrated]),
        new(DatabaseKind.PostgreSql, "server", 5432, [ConnectionLogin.Password, ConnectionLogin.None]),
        new(DatabaseKind.MySql, "server", 3306, [ConnectionLogin.Password, ConnectionLogin.None]),
        new(DatabaseKind.Odbc, "dsn", null, [ConnectionLogin.None, ConnectionLogin.Password, ConnectionLogin.Integrated]),
        new(DatabaseKind.Sqlite, "file", null, [ConnectionLogin.None]),
        new(DatabaseKind.Csv, "file", null, [ConnectionLogin.None]),
        new(DatabaseKind.Excel, "file", null, [ConnectionLogin.None]),
    ];

    private static readonly ListDefinition Connections = new ListDefinition("c.*", "variables_connections c", "c.id")
        .Text("name", "c.name", "c.name_key").Token("kind", "c.kind", sortable: true).Flag("enabled", "c.enabled").Time("updatedAt", "c.updated_at").Time("lastCheckAt", "c.last_check_at", nullable: true).Flag("lastCheckOk", "COALESCE(c.last_check_ok, 0)")
        .Search("c.name", "COALESCE(c.description, '')").DefaultSort("name");

    // ---- Vertrag für andere Module ----

    public async Task<IReadOnlyDictionary<string, DataConnectionInfo>> FindAsync(IReadOnlyCollection<string> idsOrNames, CancellationToken ct = default)
    {
        var result = new Dictionary<string, DataConnectionInfo>(StringComparer.OrdinalIgnoreCase);
        if (idsOrNames.Count == 0) return result;
        var keys = idsOrNames.Select(NameKey.Of).Distinct().ToList();
        var rows = await db.ReadAsync(r => r.QueryAsync<Row>("SELECT * FROM variables_connections WHERE enabled = 1 AND (id {IN keys} OR name_key {IN keys})", new { keys = JsonList.Of(keys) }), ct);
        foreach (var name in idsOrNames)
        {
            var key = NameKey.Of(name);
            var row = rows.FirstOrDefault(r => r.Id == key) ?? rows.FirstOrDefault(r => r.NameKey == key);
            if (row is not null) result[name] = new DataConnectionInfo(row.Id, row.Name, row.Kind, row.Enabled);
        }
        return result;
    }

    public async Task<IDataConnectionScope> OpenAsync(IReadOnlyCollection<string> connectionIds, int maxRecords, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        var (definitions, replace) = await db.SnapshotAsync(async r =>
        {
            var environment = await EnvironmentAsync(r);
            var found = new List<Definition>();
            foreach (var id in connectionIds.Distinct(StringComparer.Ordinal))
            {
                var row = await r.FirstAsync<Row>("SELECT * FROM variables_connections WHERE id = @id AND enabled = 1", new { id }) ?? throw VariablesErrors.ConnectionUnknown.With(("name", id));
                found.Add(new Definition(row, Active(row, await TargetsAsync(r, id), environment)));
            }
            return (found, await replacements.ForConnectionsAsync(r));
        }, ct);
        return await BuildAsync(definitions, replace, maxRecords, ct);
    }

    // ---- Pflege ----

    public async Task<Page<ConnectionItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        VariablesAccess.RequireAny(access, Permissions.VariablesView, Permissions.ClientConnect);
        return await db.ReadAsync(async r =>
        {
            var page = await Connections.PageAsync<Row>(r, query);
            var targets = (await r.QueryAsync<TargetRow>("SELECT * FROM variables_connection_targets WHERE connection_id {IN ids}", new { ids = JsonList.Of(page.Items.Select(c => c.Id)) })).ToLookup(t => t.ConnectionId);
            var environment = await EnvironmentAsync(r);
            return page.Select(c => Item(c, [.. targets[c.Id]], environment, access, detail: false));
        }, ct);
    }

    public async Task<ConnectionItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        VariablesAccess.RequireAny(access, Permissions.VariablesView, Permissions.ClientConnect);
        return await db.ReadAsync(r => DetailAsync(r, id, access), ct);
    }

    public async Task<ConnectionItem> CreateAsync(IAccess access, ConnectionInput input, CancellationToken ct = default, Func<DbTx, string, Task>? also = null)
    {
        access.Require(Permissions.VariablesConnections);
        var (row, targets) = await ApplyAsync(access, new Row { Id = Ids.New(), Enabled = true }, [], input, creating: true, ct);
        return await db.WriteAsync(async tx =>
        {
            await RequireFreeNameAsync(tx, row);
            var now = clock.UnixMs;
            var by = access.Actor.ToRef().ToColumn();
            await tx.ExecuteAsync(
                """
                INSERT INTO variables_connections (id, name, name_key, description, kind, enabled, allow_queries, allow_writes, allow_unencrypted, timeout_seconds, text_file, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Description, @Kind, @Enabled, @AllowQueries, @AllowWrites, @AllowUnencrypted, @TimeoutSeconds, @TextFile, @now, @by, @now, @by, 1)
                """, new { row.Id, row.Name, nameKey = NameKey.Of(row.Name), row.Description, row.Kind, row.Enabled, row.AllowQueries, row.AllowWrites, row.AllowUnencrypted, row.TimeoutSeconds, row.TextFile, now, by });
            await StoreTargetsAsync(tx, row, targets);
            await RecordAsync(tx, access, "connection.created", row, Difference(new Row(), [], row, targets).Add("kind", null, row.Kind), "created");
            if (also is not null) await also(tx, row.Id);
            return await DetailAsync(tx, row.Id, access);
        }, ct);
    }

    public async Task<ConnectionItem> UpdateAsync(IAccess access, string id, ConnectionInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesConnections);
        // Dateien der Ablage werden vor der Schreibtransaktion gesucht; die Fassung sichert ab, dass sich dazwischen nichts geändert hat.
        var (old, before) = await db.ReadAsync(async r => (await LoadAsync(r, id, version), await TargetsAsync(r, id)), ct);
        var (row, targets) = await ApplyAsync(access, old, before, input, creating: false, ct);
        return await db.WriteAsync(async tx =>
        {
            await LoadAsync(tx, id, version);
            if (NameKey.Of(row.Name) != NameKey.Of(old.Name)) await RequireFreeNameAsync(tx, row);
            var changes = Difference(old, before, row, targets);
            if (!changes.Any) return await DetailAsync(tx, id, access);
            await tx.ExecuteOneAsync(
                """
                UPDATE variables_connections SET name = @Name, name_key = @nameKey, description = @Description, enabled = @Enabled, allow_queries = @AllowQueries, allow_writes = @AllowWrites, allow_unencrypted = @AllowUnencrypted,
                    timeout_seconds = @TimeoutSeconds, text_file = @TextFile, last_check_at = NULL, last_check_ok = NULL, last_check_error = NULL, updated_at = @now, updated_by = @by, version = version + 1
                WHERE id = @Id AND version = @Version
                """,
                new { row.Id, row.Name, nameKey = NameKey.Of(row.Name), row.Description, row.Enabled, row.AllowQueries, row.AllowWrites, row.AllowUnencrypted, row.TimeoutSeconds, row.TextFile, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), old.Version });
            if (input.Targets.HasValue) await StoreTargetsAsync(tx, row, targets);
            await RecordAsync(tx, access, "connection.updated", row, changes, "updated");
            return await DetailAsync(tx, id, access);
        }, ct);
    }

    public Task DeleteAsync(IAccess access, string id, int? version, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesConnections);
        return db.WriteAsync(async tx =>
        {
            var row = await LoadAsync(tx, id, version);
            await tx.ExecuteOneAsync("DELETE FROM variables_connections WHERE id = @id", new { id });
            await RecordAsync(tx, access, "connection.deleted", row, new AuditChanges(), "deleted");
        }, ct);
    }

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesConnections);
        return action switch
        {
            "delete" => BulkResult.RunAsync(ids, id => DeleteAsync(access, id, null, ct)),
            "enable" or "disable" => BulkResult.RunAsync(ids, async id =>
            {
                var version = (await db.ReadAsync(r => LoadAsync(r, id, null), ct)).Version;
                await UpdateAsync(access, id, new ConnectionInput { Enabled = action == "enable" }, version, ct);
            }),
            _ => throw BulkInput.UnknownAction(),
        };
    }

    /// <summary>Vorlagen, Web-Anwendungen und Automatiken, die eine der Verbindungen benutzen.</summary>
    public async Task<UsageInfo> UsageAsync(IAccess access, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesView);
        var known = await db.ReadAsync(r => r.QueryAsync<NamedRef>("SELECT id, name FROM variables_connections WHERE id {IN ids}", new { ids = JsonList.Of(ids) }), ct);
        return await services.GetRequiredService<UsageService>().OfAsync(access, [.. known.Select(c => new UsageSubject(UsageKind.Connection, c.Id, c.Name))], "connection", [.. known.Select(c => c.Name), .. known.Select(c => c.Id)], ct);
    }

    // ---- Probe und Ansicht ----

    /// <summary>Prüft eine gespeicherte oder eine eben eingegebene Verbindung. Ein Fehlschlag ist ein Ergebnis, kein Fehler der Anfrage.</summary>
    public async Task<ConnectionTestResult> TestAsync(IAccess access, ConnectionTestRequest input, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesConnections);
        if (input.Id is null && input.Connection is null) throw new Validation().Add("connection", "common.required").ToException();
        var (old, before) = input.Id is { } id
            ? await db.ReadAsync(async r => (await LoadAsync(r, id, null), await TargetsAsync(r, id)), ct)
            : (new Row { Id = "test", Enabled = true }, []);
        var (row, targets) = input.Connection is { } draft
            ? await ApplyAsync(access, old, before, draft with { Name = draft.Name.Value ?? "test" }, creating: input.Id is null, ct)
            : (old, before);
        var started = clock.Time.GetTimestamp();
        ConnectionTestResult result;
        try
        {
            var (environment, replace) = await db.ReadAsync(async r => (await EnvironmentAsync(r), await replacements.ForConnectionsAsync(r)), ct);
            var target = input.Environment is { } wanted
                ? targets.FirstOrDefault(t => t.Environment == EnumText.Of(wanted)) ?? throw VariablesErrors.ConnectionNoTarget.With(("name", row.Name))
                : Active(row, targets, environment);
            var tables = await ProbeAsync(new Definition(row, target), replace, 1, (source, context, token) =>
            {
                DatabaseReader.Test(source, context, token);
                return source.Kind == DatabaseKind.Csv ? (int?)null : DatabaseReader.Tables(source, context, token).Count;
            }, ct);
            result = new ConnectionTestResult(true, Elapsed(started), tables, null);
        }
        catch (ApiException ex) when (ex.Status != 422 || ex.Fields is null)
        {
            result = new ConnectionTestResult(false, Elapsed(started), null, ex.ToInfo());
        }
        // Nur die unveränderte Verbindung bekommt einen Vermerk: Was im Formular steht, gilt noch nicht.
        if (input.Id is not null && input.Connection is null && input.Environment is null)
        {
            await db.WriteAsync(async tx =>
            {
                await tx.ExecuteAsync("UPDATE variables_connections SET last_check_at = @now, last_check_ok = @Ok, last_check_error = @error WHERE id = @Id AND version = @Version",
                    new { now = clock.UnixMs, result.Ok, error = result.Error is null ? null : SetzereiJson.Write(result.Error), row.Id, row.Version });
                events.PublishAfter(tx, VariablesTopics.Connections, new { id = row.Id, change = "checked" });
            }, ct);
        }
        await audit.WriteAsync(access.Actor, new AuditEntry("variables", "connection.tested")
        {
            Target = new AuditTarget("connection", input.Id, input.Id is null ? null : row.Name), Success = result.Ok, Details = new { kind = row.Kind, error = result.Error?.Code },
        }, ct);
        return result;
    }

    public Task<IReadOnlyList<ConnectionTable>> TablesAsync(IAccess access, string id, CancellationToken ct = default) =>
        ViewAsync<IReadOnlyList<ConnectionTable>>(access, id, 1, (source, context, token) =>
            source.Kind == DatabaseKind.Csv ? [] : [.. DatabaseReader.Tables(source, context, token).Take(MaxTables).Select(t => new ConnectionTable(t))], ct);

    public Task<IReadOnlyList<ConnectionColumn>> ColumnsAsync(IAccess access, string id, string? table, CancellationToken ct = default) =>
        ViewAsync<IReadOnlyList<ConnectionColumn>>(access, id, 1, (source, context, token) => Columns(source, table, context, token), ct);

    public Task<ConnectionSample> SampleAsync(IAccess access, string id, string? table, int limit, CancellationToken ct = default)
    {
        if (limit is < 1 or > 100) throw CommonErrors.BadRequest.With(("name", "limit"));
        return ViewAsync(access, id, limit + 1, (source, context, token) =>
        {
            var columns = Columns(source, table, context, token);
            if (source.Kind != DatabaseKind.Csv) source.Tables = [new DatabaseTable { Name = table! }];
            var records = DatabaseReader.ReadRaw(source, context, new Dictionary<string, string>(), limit + 1, token);
            var types = columns.DistinctBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
            return new ConnectionSample(
                [.. records.Columns.Select(c => types.GetValueOrDefault(c) ?? new ConnectionColumn(c, DatabaseFieldType.Text, null))],
                [.. records.Rows.Take(limit).Select(r => (IReadOnlyList<string?>)[.. r.Select(Shorten)])], records.Rows.Count > limit);
        }, ct);

        static string? Shorten(string? value) => value?.Length > MaxCell ? value[..MaxCell] + "…" : value;
    }

    private static IReadOnlyList<ConnectionColumn> Columns(DatabaseSource source, string? table, DatabaseContext context, CancellationToken ct)
    {
        if (source.Kind != DatabaseKind.Csv && string.IsNullOrWhiteSpace(table)) throw CommonErrors.BadRequest.With(("name", "table"));
        return [.. DatabaseReader.Fields(source, source.Kind == DatabaseKind.Csv ? null : table, context, new Dictionary<string, string>(), ct).Select(f => new ConnectionColumn(f.Column ?? f.Name, f.Type, f.NativeType))];
    }

    private async Task<T> ViewAsync<T>(IAccess access, string id, int maxRecords, Func<DatabaseSource, DatabaseContext, CancellationToken, T> read, CancellationToken ct)
    {
        access.Require(Permissions.VariablesConnections);
        var (definition, replace) = await db.ReadAsync(async r =>
        {
            var row = await LoadAsync(r, id, null);
            return (new Definition(row, Active(row, await TargetsAsync(r, id), await EnvironmentAsync(r))), await replacements.ForConnectionsAsync(r));
        }, ct);
        return await ProbeAsync(definition, replace, maxRecords, read, ct);
    }

    // ---- Übergabe an Plakette ----

    /// <summary>Öffnet eine Verbindung für einen Aufruf außerhalb jeder Transaktion und übersetzt Fehler des Treibers.</summary>
    private async Task<T> ProbeAsync<T>(Definition definition, ConnectionReplacements replace, int maxRecords, Func<DatabaseSource, DatabaseContext, CancellationToken, T> read, CancellationToken ct, SemaphoreSlim? gate = null)
    {
        gate ??= _probes;
        await gate.WaitAsync(ct);
        try
        {
            using var scope = await BuildAsync([definition], replace, maxRecords, ct);
            var (source, context, _) = scope.Context.Effective(new DatabaseSource { Name = "Daten", SavedSource = new DataSourceReference { Id = definition.Row.Id, Name = definition.Row.Name } });
            return await Task.Run(() =>
            {
                using var budget = new SqliteBudget(source.Connection?.TimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : context.CommandTimeout, ct);
                try
                {
                    return read(source, context, ct);
                }
                catch (DatabaseException ex) when (budget.Expired)
                {
                    throw new DatabaseException(DatabaseErrorKind.Timeout, ex.Message, ex);
                }
            }, ct);
        }
        catch (DatabaseException ex)
        {
            throw VariablesErrors.ConnectionFailed.With(("name", definition.Row.Name), ("reason", EnumText.Of(ex.Kind)), ("detail", replace.Mask(Clean(ex.Message))));
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Scope> BuildAsync(IReadOnlyList<Definition> definitions, ConnectionReplacements replace, int maxRecords, CancellationToken ct)
    {
        var limits = await settings.GetAsync<ConnectionSettings>(ct);
        var sources = new SavedDataSources(null, []);
        var store = new MemorySecretStore();
        var logins = new DatabaseLogins(store);
        var scope = new Scope(sources, store);
        try
        {
            foreach (var (row, target) in definitions)
            {
                var kind = EnumText.Parse<DatabaseKind>(row.Kind);
                // Vor dem Entschlüsseln: Eine Ersetzung darf das Kennwort nicht zu einem Server bringen, für den es niemand eingegeben hat.
                if (target.Password is not null && target.PasswordTarget is { } sealedFor && sealedFor != Seal(target, replace)) throw VariablesErrors.TargetMoved.With(("name", row.Name));
                var password = target.Password is null ? null : replace.Apply(secrets.Unprotect(Purpose, target.Password));
                var source = new DatabaseSource
                {
                    Kind = kind,
                    Connection = new DatabaseConnection
                    {
                        Server = replace.Apply(target.Server), Port = target.Port, Database = replace.Apply(target.DatabaseName), Dsn = replace.Apply(target.Dsn), UserName = replace.Apply(target.UserName),
                        Authentication = EnumText.Parse<ConnectionLogin>(target.Authentication) switch
                        {
                            ConnectionLogin.Integrated => DatabaseAuthentication.Integrated,
                            ConnectionLogin.Password => DatabaseAuthentication.CredentialStore,
                            _ => DatabaseAuthentication.None,
                        },
                        CredentialKey = target.Authentication == EnumText.Of(ConnectionLogin.Password) ? $"setzerei/{row.Id}" : null,
                        TimeoutSeconds = row.TimeoutSeconds ?? limits.TimeoutSeconds,
                        Parameters = new SortedDictionary<string, string>(ReadParameters(target.Parameters).ToDictionary(p => p.Key, p => replace.Apply(p.Value)!), StringComparer.Ordinal),
                    },
                    TextFile = kind == DatabaseKind.Csv ? Text(row.TextFile) : null,
                };
                if (target.FileId is { } fileId) source.Connection.FilePath = await CopyAsync(scope, row, fileId, target.FilePath, limits, ct);
                if (source.Connection.Authentication == DatabaseAuthentication.CredentialStore) logins.Save(source, password ?? "");
                sources.Save(new SavedDataSource { Id = row.Id, Name = row.Name, Definition = source });
                scope.Add(row);
            }
            scope.Open(new DatabaseContext
            {
                LabelFolder = scope.Folder(folder),
                Logins = logins,
                DataSources = sources,
                ConfirmedTargets = scope.Confirmed,
                // Der Schalter gilt für die ganze Umgebung: Eine nachlässige Verbindung darf die anderen nicht mitziehen.
                AllowUnencrypted = definitions.Where(d => d.Target.Server is not null).All(d => d.Row.AllowUnencrypted),
                MaxRecords = maxRecords,
                MaxFileBytes = limits.MaxFileMegabytes * 1024L * 1024,
                MaxUnpackedBytes = limits.MaxFileMegabytes * 8L * 1024 * 1024,
                Culture = CultureInfo.InvariantCulture,
            });
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Legt die Datei der Ablage in einen eigenen Arbeitsordner: Der Leser von Plakette braucht einen Pfad, und die Ablage liegt in der Datenbank.
    /// </summary>
    private async Task<string> CopyAsync(Scope scope, Row row, string fileId, string? path, ConnectionSettings limits, CancellationToken ct)
    {
        var content = services.GetService(typeof(ILibraryContent)) is ILibraryContent library ? await library.ReadAsync(fileId, ct) : null;
        if (content is null) throw VariablesErrors.DataFileMissing.With(("name", row.Name), ("file", path ?? fileId));
        if (content.Bytes.LongLength > limits.MaxFileMegabytes * 1024L * 1024) throw VariablesErrors.ConnectionFailed.With(("name", row.Name), ("reason", EnumText.Of(DatabaseErrorKind.TooLarge)), ("detail", ""));
        // Eigener Name: Der aus der Ablage könnte Zeichen enthalten, die das Dateisystem nicht kennt.
        var copy = Path.Combine(scope.Folder(folder), row.Id + Extension(content.File.Path));
        await File.WriteAllBytesAsync(copy, content.Bytes, ct);
        return copy;
    }

    private static string Extension(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return DatabasePaths.KindFor("x" + extension) is null ? ".dat" : extension;
    }

    private static TextFileSettings Text(string? json)
    {
        var options = SetzereiJson.Read<TextFileOptions>(json) ?? new TextFileOptions();
        return new TextFileSettings { Encoding = options.Encoding, Delimiter = options.Delimiter, Qualifier = options.Qualifier, HeaderRow = options.HeaderRow, StartRow = options.StartRow };
    }

    /// <summary>Einzeilig und kurz: Manche Treiber hängen den ganzen Aufrufstapel des Servers an.</summary>
    private static string Clean(string message)
    {
        var text = string.Join(' ', message.Split(default(char[]), StringSplitOptions.RemoveEmptyEntries));
        return text.Length > 500 ? text[..500] + "…" : text;
    }

    private long Elapsed(long started) => (long)clock.Time.GetElapsedTime(started).TotalMilliseconds;

    // ---- Prüfen und Speichern ----

    private async Task<(Row Row, IReadOnlyList<TargetRow> Targets)> ApplyAsync(IAccess access, Row old, IReadOnlyList<TargetRow> before, ConnectionInput input, bool creating, CancellationToken ct)
    {
        var validation = new Validation();
        var row = old with
        {
            Name = input.Name.HasValue || creating ? validation.Required("name", input.Name.Value, SavedDataSources.MaxNameLength) : old.Name,
            Description = input.Description.HasValue ? validation.Text("description", input.Description.Value, 1000, multiline: true) : old.Description,
            Kind = creating && input.Kind.HasValue ? EnumText.Of(input.Kind.Value) : old.Kind,
            Enabled = input.Enabled.Or(old.Enabled),
            AllowQueries = input.AllowQueries.Or(old.AllowQueries),
            AllowWrites = input.AllowWrites.Or(old.AllowWrites),
            AllowUnencrypted = input.AllowUnencrypted.Or(old.AllowUnencrypted),
            TimeoutSeconds = input.TimeoutSeconds.Or(old.TimeoutSeconds),
        };
        var info = Kinds.FirstOrDefault(k => EnumText.Of(k.Kind) == row.Kind);
        if (info is null) validation.Add("kind", input.Kind.HasValue ? "common.unknownValue" : "common.required");
        else if (!creating && input.Kind.HasValue && EnumText.Of(input.Kind.Value) != old.Kind) validation.Add("kind", "variables.kindFixed");
        if (row.TimeoutSeconds is { } timeout) validation.Range("timeoutSeconds", timeout, 1, 600);
        validation.ThrowIfInvalid();
        if (info!.Source != "server") row.AllowUnencrypted = false;
        if (info.Kind is DatabaseKind.Csv or DatabaseKind.Excel) row.AllowQueries = false;
        if (info.Source == "file") row.AllowWrites = false;
        row.TextFile = info.Kind != DatabaseKind.Csv ? null : !input.TextFile.HasValue ? old.TextFile ?? SetzereiJson.Write(new TextFileOptions()) : SetzereiJson.Write(CheckText(input.TextFile.Value ?? new TextFileOptions(), validation));

        var targets = before;
        if (input.Targets.HasValue || creating)
        {
            var replace = await db.ReadAsync(replacements.ForConnectionsAsync, ct);
            var given = input.Targets.Value ?? [];
            if (given.Count == 0) validation.Add("targets", "common.required");
            var result = new List<TargetRow>();
            for (var i = 0; i < given.Count; i++)
            {
                var environment = EnumText.Of(given[i].Environment);
                if (given.Take(i).Any(t => t.Environment == given[i].Environment)) validation.Add($"targets[{i}].environment", "variables.duplicateEnvironment");
                else result.Add(await ApplyTargetAsync(access, info, row.Id, before.FirstOrDefault(t => t.Environment == environment), given[i], $"targets[{i}]", replace, validation, ct));
            }
            targets = result;
        }
        validation.ThrowIfInvalid();
        return (row, targets);
    }

    private async Task<TargetRow> ApplyTargetAsync(IAccess access, ConnectionKindInfo info, string id, TargetRow? old, ConnectionTargetInput input, string field, ConnectionReplacements replace, Validation validation, CancellationToken ct)
    {
        var target = new TargetRow { ConnectionId = id, Environment = EnumText.Of(input.Environment), Authentication = EnumText.Of(ConnectionLogin.None), Parameters = "{}" };
        if (info.Source == "file")
        {
            var file = validation.Required($"{field}.file", input.File, 1000);
            if (file.Length > 0) (target.FileId, target.FilePath) = await FileAsync(access, info.Kind, old, file, $"{field}.file", validation, ct);
            return target;
        }
        if (info.Source == "dsn") target.Dsn = validation.Required($"{field}.dsn", input.Dsn, 200);
        else
        {
            target.Server = validation.Required($"{field}.server", input.Server, 500);
            if (input.Port is { } port) target.Port = (int)validation.Range($"{field}.port", port, 1, 65535);
            target.DatabaseName = validation.Text($"{field}.database", input.Database, 200);
            if (target.DatabaseName is null && info.Kind != DatabaseKind.SqlServer) validation.Add($"{field}.database", "common.required");
        }
        target.Authentication = EnumText.Of(input.Authentication);
        if (!info.Logins.Contains(input.Authentication)) validation.Add($"{field}.authentication", "common.unknownValue");
        if (input.Authentication != ConnectionLogin.Integrated) target.UserName = validation.Text($"{field}.userName", input.UserName, 200);
        if (input.Authentication == ConnectionLogin.Password)
        {
            if (target.UserName is null) validation.Add($"{field}.userName", "common.required");
            if (input.Password is { } password)
            {
                if (password.Length > 1000) validation.Add($"{field}.password", "common.tooLong", ("max", 1000));
                else (target.Password, target.PasswordTarget) = (secrets.Protect(Purpose, password), Seal(target, replace));
            }
            else if (old?.Password is null) validation.Add($"{field}.password", "common.required");
            // Sonst ließe sich ein gespeichertes Kennwort an einen fremden Server schicken, ohne es zu kennen.
            else if (!SameTarget(old, target) || (old.PasswordTarget is { } sealedFor && sealedFor != Seal(target, replace))) validation.Add($"{field}.password", "variables.passwordAgain");
            else (target.Password, target.PasswordTarget) = (old.Password, old.PasswordTarget);
        }
        var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in input.Parameters ?? new Dictionary<string, string>())
        {
            var key = name.Trim();
            if (key.Length is 0 or > 60 || value is null || value.Length > 200 || (key + value).Any(char.IsControl)) validation.Add($"{field}.parameters", "variables.parameterInvalid", ("name", name));
            else if (DatabaseConnector.IsSecretName(key)) validation.Add($"{field}.parameters", "variables.parameterSecret", ("name", name));
            else parameters[key] = value;
        }
        if (parameters.Count > 20) validation.Add($"{field}.parameters", "common.tooMany", ("max", 20));
        target.Parameters = SetzereiJson.Write(parameters);
        return target;
    }

    private async Task<(string? Id, string? Path)> FileAsync(IAccess access, DatabaseKind kind, TargetRow? old, string file, string field, Validation validation, CancellationToken ct)
    {
        if (old?.FileId is not null && (file == old.FileId || file == old.FilePath)) return (old.FileId, old.FilePath);
        if (services.GetService(typeof(ILibrary)) is not ILibrary library)
        {
            validation.Add(field, "variables.libraryMissing");
            return default;
        }
        try
        {
            var found = await library.FindAsync(access, file, ct);
            if (DatabasePaths.KindFor(found.Path) != kind)
            {
                validation.Add(field, "variables.fileKindWrong", ("path", found.Path));
                return default;
            }
            // Die Verbindung liest künftig ohne Rechteprüfung; wer sie anlegt, muss die Datei selbst lesen dürfen.
            access.RequireFolder(found.FolderId, FolderRight.Read);
            return (found.Id, found.Path);
        }
        catch (ApiException ex) when (ex.Status is 403 or 404)
        {
            validation.Add(field, "common.unknownReference");
            return default;
        }
    }

    private static TextFileOptions CheckText(TextFileOptions options, Validation validation)
    {
        if (options.Delimiter is not ("," or ";" or "\\t" or "|") && (options.Delimiter.Length != 1 || char.IsControl(options.Delimiter[0]))) validation.Add("textFile.delimiter", "variables.delimiterInvalid");
        if (options.Qualifier.Length > 1) validation.Add("textFile.qualifier", "variables.delimiterInvalid");
        validation.Range("textFile.startRow", options.StartRow, 1, 100_000);
        return options;
    }

    private static bool SameTarget(TargetRow a, TargetRow b) =>
        string.Equals(a.Server, b.Server, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port && string.Equals(a.Dsn, b.Dsn, StringComparison.OrdinalIgnoreCase) && a.UserName == b.UserName;

    /// <summary>
    /// Prüfsumme über Server, Port, Datenquelle und Benutzer nach allen Ersetzungen. Sie hält fest, wohin das Kennwort beim Eingeben ging; die
    /// Ersetzungen pflegen andere, und wer sie ändern darf, darf damit noch kein Kennwort umlenken.
    /// </summary>
    private static string Seal(TargetRow target, ConnectionReplacements replace)
    {
        var parts = new[] { replace.Apply(target.Server)?.Trim().ToLowerInvariant(), target.Port?.ToString(CultureInfo.InvariantCulture), replace.Apply(target.Dsn)?.Trim().ToLowerInvariant(), replace.Apply(target.UserName)?.Trim() };
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(SetzereiJson.Write(parts))));
    }

    private static AuditChanges Difference(Row old, IReadOnlyList<TargetRow> before, Row current, IReadOnlyList<TargetRow> after)
    {
        var changes = new AuditChanges().Add("name", old.Name.Length == 0 ? null : old.Name, current.Name).Add("description", old.Description, current.Description).Add("enabled", old.Enabled, current.Enabled)
            .Add("allowQueries", old.AllowQueries, current.AllowQueries).Add("allowWrites", old.AllowWrites, current.AllowWrites).Add("allowUnencrypted", old.AllowUnencrypted, current.AllowUnencrypted).Add("timeoutSeconds", old.TimeoutSeconds, current.TimeoutSeconds)
            .Add("textFile", SetzereiJson.Read<TextFileOptions>(old.TextFile), SetzereiJson.Read<TextFileOptions>(current.TextFile));
        foreach (var environment in before.Concat(after).Select(t => t.Environment).Distinct().Order(StringComparer.Ordinal))
        {
            var a = before.FirstOrDefault(t => t.Environment == environment);
            var b = after.FirstOrDefault(t => t.Environment == environment);
            changes.Add($"target.{environment}", a is null ? null : Describe(a), b is null ? null : Describe(b));
            changes.Secret($"password.{environment}", b is not null && a?.Password != b.Password);
        }
        return changes;

        static object Describe(TargetRow t) => new { t.Server, t.Port, database = t.DatabaseName, t.Dsn, file = t.FilePath, t.Authentication, t.UserName, parameters = ReadParameters(t.Parameters) };
    }

    private static async Task StoreTargetsAsync(DbTx tx, Row row, IReadOnlyList<TargetRow> targets)
    {
        await tx.ExecuteAsync("DELETE FROM variables_connection_targets WHERE connection_id = @Id", new { row.Id });
        foreach (var t in targets)
        {
            await tx.ExecuteAsync(
                """
                INSERT INTO variables_connection_targets (connection_id, environment, server, port, database_name, dsn, file_id, file_path, authentication, user_name, password, password_target, parameters)
                VALUES (@connection, @Environment, @Server, @Port, @DatabaseName, @Dsn, @FileId, @FilePath, @Authentication, @UserName, @Password, @PasswordTarget, @Parameters)
                """, new { connection = row.Id, t.Environment, t.Server, t.Port, t.DatabaseName, t.Dsn, t.FileId, t.FilePath, t.Authentication, t.UserName, t.Password, t.PasswordTarget, t.Parameters });
        }
    }

    private static async Task RequireFreeNameAsync(DbTx tx, Row row)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM variables_connections WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(row.Name), row.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    private static async Task<Row> LoadAsync(DbSession session, string id, int? version)
    {
        var row = await session.FirstAsync<Row>("SELECT * FROM variables_connections WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || row.Version == version ? row : throw CommonErrors.Changed.With(("version", row.Version));
    }

    private static Task<IReadOnlyList<TargetRow>> TargetsAsync(DbSession session, string id) =>
        session.QueryAsync<TargetRow>("SELECT * FROM variables_connection_targets WHERE connection_id = @id ORDER BY environment", new { id });

    private async Task<TargetEnvironment> EnvironmentAsync(DbSession session) => (await settings.GetAsync<GeneralSettings>(session)).EnvironmentKind switch
    {
        EnvironmentKind.Production => TargetEnvironment.Production,
        EnvironmentKind.Test => TargetEnvironment.Test,
        EnvironmentKind.Development => TargetEnvironment.Development,
        _ => TargetEnvironment.Other,
    };

    private static TargetRow? ActiveOrNull(IReadOnlyList<TargetRow> targets, TargetEnvironment environment) =>
        targets.FirstOrDefault(t => t.Environment == EnumText.Of(environment)) ?? targets.FirstOrDefault(t => t.Environment == EnumText.Of(TargetEnvironment.Default));

    private static TargetRow Active(Row row, IReadOnlyList<TargetRow> targets, TargetEnvironment environment) =>
        ActiveOrNull(targets, environment) ?? throw VariablesErrors.ConnectionNoTarget.With(("name", row.Name));

    private async Task RecordAsync(DbTx tx, IAccess access, string action, Row row, AuditChanges changes, string change)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("variables", action) { Target = new AuditTarget("connection", row.Id, row.Name), Changes = changes.Items });
        events.PublishAfter(tx, VariablesTopics.Connections, new { id = row.Id, change });
    }

    /// <summary>Alle Verbindungen mit ihren Zielen, ohne Kennwörter; für den Abgleich mit anderen Servern.</summary>
    internal async Task<IReadOnlyList<ConnectionItem>> AllAsync(DbSession session, IAccess access)
    {
        access.Require(Permissions.VariablesConnections);
        var targets = (await session.QueryAsync<TargetRow>("SELECT * FROM variables_connection_targets")).ToLookup(t => t.ConnectionId);
        var environment = await EnvironmentAsync(session);
        return [.. (await session.QueryAsync<Row>("SELECT * FROM variables_connections ORDER BY name_key")).Select(c => Item(c, [.. targets[c.Id]], environment, access, detail: true))];
    }

    private async Task<ConnectionItem> DetailAsync(DbSession session, string id, IAccess access) =>
        Item(await LoadAsync(session, id, null), await TargetsAsync(session, id), await EnvironmentAsync(session), access, detail: true);

    private static ConnectionItem Item(Row row, IReadOnlyList<TargetRow> targets, TargetEnvironment environment, IAccess access, bool detail)
    {
        var manages = access.Has(Permissions.VariablesConnections);
        var active = ActiveOrNull(targets, environment);
        return new ConnectionItem
        {
            Id = row.Id, Name = row.Name, Description = row.Description, Kind = EnumText.Parse<DatabaseKind>(row.Kind), Enabled = row.Enabled, AllowQueries = row.AllowQueries, AllowWrites = row.AllowWrites, AllowUnencrypted = row.AllowUnencrypted,
            TimeoutSeconds = row.TimeoutSeconds, TextFile = SetzereiJson.Read<TextFileOptions>(row.TextFile),
            Environments = [.. targets.Select(t => EnumText.Parse<TargetEnvironment>(t.Environment)).Order()],
            ActiveEnvironment = active is null ? null : EnumText.Parse<TargetEnvironment>(active.Environment),
            Target = !manages || active is null ? null : active.FilePath ?? active.Dsn ?? $"{active.Server}{(active.Port is { } port ? ":" + port.ToString(CultureInfo.InvariantCulture) : "")}{(active.DatabaseName is { } name ? " / " + name : "")}",
            Targets = !manages || !detail ? null :
            [
                .. targets.OrderBy(t => EnumText.Parse<TargetEnvironment>(t.Environment)).Select(t => new ConnectionTarget
                {
                    Environment = EnumText.Parse<TargetEnvironment>(t.Environment), Server = t.Server, Port = t.Port, Database = t.DatabaseName, Dsn = t.Dsn, FileId = t.FileId, FilePath = t.FilePath,
                    Authentication = EnumText.Parse<ConnectionLogin>(t.Authentication), UserName = t.UserName, HasPassword = t.Password is not null, Parameters = ReadParameters(t.Parameters),
                }),
            ],
            LastCheck = manages && row.LastCheckAt is { } at ? new ConnectionCheck(at, row.LastCheckOk == true, SetzereiJson.Read<ErrorInfo>(row.LastCheckError)) : null,
            CreatedAt = row.CreatedAt, CreatedBy = PrincipalRef.FromColumn(row.CreatedBy), UpdatedAt = row.UpdatedAt, UpdatedBy = PrincipalRef.FromColumn(row.UpdatedBy), Version = row.Version,
        };
    }

    private static Dictionary<string, string> ReadParameters(string json) => SetzereiJson.Read<Dictionary<string, string>>(json) ?? [];

    private sealed record Definition(Row Row, TargetRow Target);

    private sealed record Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string NameKey { get; set; } = "";
        public string? Description { get; set; }
        public string Kind { get; set; } = "";
        public bool Enabled { get; set; }
        public bool AllowQueries { get; set; }
        public bool AllowWrites { get; set; }
        public bool AllowUnencrypted { get; set; }
        public int? TimeoutSeconds { get; set; }
        public string? TextFile { get; set; }
        public DateTimeOffset? LastCheckAt { get; set; }
        public bool? LastCheckOk { get; set; }
        public string? LastCheckError { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public string CreatedBy { get; set; } = "";
        public DateTimeOffset UpdatedAt { get; set; }
        public string UpdatedBy { get; set; } = "";
        public int Version { get; set; }
    }

    private sealed class TargetRow
    {
        public string ConnectionId { get; set; } = "";
        public string Environment { get; set; } = "";
        public string? Server { get; set; }
        public int? Port { get; set; }
        public string? DatabaseName { get; set; }
        public string? Dsn { get; set; }
        public string? FileId { get; set; }
        public string? FilePath { get; set; }
        public string Authentication { get; set; } = "";
        public string? UserName { get; set; }
        public string? Password { get; set; }
        public string? PasswordTarget { get; set; }
        public string Parameters { get; set; } = "{}";
    }

    /// <summary>Umgebung für einen Vorgang; löscht Anmeldedaten und Arbeitsdateien beim Freigeben.</summary>
    private sealed class Scope(SavedDataSources sources, MemorySecretStore store) : IDataConnectionScope
    {
        private readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);
        private string? _folder;
        private DatabaseContext? _context;

        /// <summary>Bestätigte Abfragen; <see cref="Check"/> ergänzt sie, und die Umgebung hält dieselbe Menge.</summary>
        public HashSet<string> Confirmed { get; } = new(StringComparer.OrdinalIgnoreCase);

        public DatabaseContext Context => _context ?? throw new ObjectDisposedException(nameof(IDataConnectionScope));

        public void Add(Row row) => _rows[row.Id] = row;

        public void Open(DatabaseContext context) => _context = context;

        public string Folder(DataFolder data)
        {
            if (_folder is null) DataFolder.CreatePrivateFolder(_folder = Path.Combine(data.Temp, $"daten-{Guid.NewGuid():N}"));
            return _folder;
        }

        public void Check(LabelDocument document)
        {
            ArgumentNullException.ThrowIfNull(document);
            foreach (var source in (document.Labels ?? []).SelectMany(l => l?.Databases ?? []).Where(d => d is not null))
            {
                var resolution = sources.Resolve(source);
                if (resolution.Entry is not { } entry || !_rows.TryGetValue(entry.Source.Id, out var row)) throw VariablesErrors.SourceNotAllowed.With(("name", source.SavedSource?.Name ?? source.Name));
                if (DatabaseConnector.QueryKey(resolution.Effective) is not { } key) continue;
                if (!row.AllowQueries) throw VariablesErrors.QueryNotAllowed.With(("name", row.Name), ("source", source.Name));
                Confirmed.Add(key);
            }
        }

        public void Dispose()
        {
            _context = null;
            foreach (var row in _rows.Values)
            {
                if (sources.Find(row.Id) is not { } entry) continue;
                store.Remove(DatabaseLogins.ModuleId, DatabaseLogins.StoreKey(entry.Source.Definition));
            }
            _rows.Clear();
            if (_folder is null) return;
            try
            {
                Directory.Delete(_folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Bleibt liegen, wenn ein Treiber die Datei noch hält; der nächste Start räumt den Ordner auf.
            }
        }
    }
}
