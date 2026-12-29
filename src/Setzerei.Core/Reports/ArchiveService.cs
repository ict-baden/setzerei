// SPDX-License-Identifier: MIT
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Reports;

/// <summary>Stand eines Archivlaufs.</summary>
public enum ArchiveStatus
{
    /// <summary>Läuft oder wurde unterbrochen und wird beim nächsten Lauf fortgesetzt.</summary>
    Running,

    /// <summary>Vollständig, mit Prüfsumme.</summary>
    Done,

    /// <summary>Gescheitert; der Rest liegt noch im Verlauf und kommt beim nächsten Lauf an die Reihe.</summary>
    Failed,
}

/// <summary>Ob der Inhalt einer Archivdatei gerade im Verlauf steht.</summary>
public enum ArchiveLoad
{
    /// <summary>Nur in der Datei.</summary>
    None,

    /// <summary>Wird zurückgeholt.</summary>
    Loading,

    /// <summary>Steht wieder im Verlauf.</summary>
    Loaded,

    /// <summary>Wird wieder entfernt.</summary>
    Removing,
}

/// <summary>Archivdatei.</summary>
public sealed record ArchiveItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Dateiname.</summary>
    public required string Name { get; init; }

    /// <summary>Stand.</summary>
    public required ArchiveStatus Status { get; init; }

    /// <summary>Beginn des Laufs.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>Ende des Laufs.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>Knoten, auf dem die Datei liegt.</summary>
    public required string Node { get; init; }

    /// <summary>Ältester Eintrag.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Jüngster Eintrag.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>Druckaufträge.</summary>
    public required long Jobs { get; init; }

    /// <summary>Ereignisse.</summary>
    public required long Events { get; init; }

    /// <summary>Größe in Byte.</summary>
    public required long Size { get; init; }

    /// <summary>Prüfsumme der Datei.</summary>
    public string? Sha256 { get; init; }

    /// <summary>Grund des Scheiterns.</summary>
    public string? Error { get; init; }

    /// <summary>Zurückgeholt.</summary>
    public required ArchiveLoad Loaded { get; init; }

    /// <summary>Zurückgeholt am.</summary>
    public DateTimeOffset? LoadedAt { get; init; }

    /// <summary>Die Datei ist von diesem Knoten aus erreichbar.</summary>
    public required bool Available { get; init; }
}

/// <summary>
/// Lagert alten Verlauf in SQLite-Dateien aus und holt ihn auf Wunsch zurück. Reihenfolge je Schritt: in die Datei schreiben und dort bestätigen,
/// dann aus der Datenbank löschen. Bricht der Server dazwischen ab, steht ein Teil an beiden Stellen; Schreiben und Zurückholen übergehen
/// Vorhandenes, darum verdoppelt sich nichts.
/// </summary>
internal sealed class ArchiveService(Db db, DataFolder folder, ISettings settings, ILeases leases, IAuditLog audit, IEventHub events, NodeInfo node, Clock clock, ILogger<ArchiveService> log)
{
    /// <summary>Alleinrecht an allem, was Archive ändert.</summary>
    private const string Lease = "reports.archive";

    /// <summary>Aufgabe, die Zurückholen und Entfernen ausführt.</summary>
    public const string LoadTask = "reports.archive";

    private const int Batch = 200;

    /// <summary>Tabellen eines Auftrags; die erste trägt die Kennung in <c>id</c>, die übrigen in <c>job_id</c>.</summary>
    private static readonly string[] JobTables = ["history_jobs", "history_job_steps", "history_labels", "history_values", "history_metadata", "history_inspections"];

    private static readonly ListDefinition Archives = new ListDefinition("a.*", "report_archives a", "a.id")
        .Time("startedAt", "a.started_at").Time("from", "a.from_at", nullable: true).Time("to", "a.to_at", nullable: true).Token("status", "a.status", sortable: false).Text("name", "a.name").Number("size", "a.size")
        .Number("jobs", "a.jobs").Token("loaded", "a.loaded", sortable: false).Search("a.name").DefaultSort("-startedAt");

    /// <summary>Ordner für neue Dateien.</summary>
    public string FolderOf(HistoryRetentionSettings retention) => string.IsNullOrWhiteSpace(retention.ArchiveFolder) ? folder.Path("archive") : retention.ArchiveFolder.Trim();

    public async Task<Page<ArchiveItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsArchive);
        return (await db.ReadAsync(r => Archives.PageAsync<Row>(r, query), ct)).Select(Map);
    }

    public async Task<ArchiveItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsArchive);
        return Map(await db.ReadAsync(r => FindAsync(r, id), ct));
    }

    /// <summary>Schreibprobe für einen Ordner: anlegen, eine Datei schreiben und wieder löschen.</summary>
    public static bool IsWritable(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, $".setzerei-{Ids.New()}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Lagert alles aus, worauf die Bedingungen zutreffen; <c>null</c>, wenn es nichts gab.</summary>
    public async Task<string?> ArchiveAsync(string? jobs, string? eventCondition, object args, Actor actor, CancellationToken ct)
    {
        await using var lease = await leases.TryAcquireAsync(Lease, ct) ?? throw HistoryErrors.ArchiveBusy.Error();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
        ct = linked.Token;
        await RepairAsync(ct);
        var any = await db.ReadAsync(async r =>
            (jobs is not null && await r.ScalarAsync<string>($"SELECT id FROM history_jobs WHERE {jobs} LIMIT 1", args) is not null)
            || (eventCondition is not null && await r.ScalarAsync<string>($"SELECT id FROM history_events WHERE {eventCondition} LIMIT 1", args) is not null), ct);
        // Ein angefangener Lauf geht weiter, auch nach einem Neustart: Das Alleinrecht haben wir, und den Namen der Datei gibt es nur einmal. Fehlt sie, liegt
        // sie bei einem anderen Knoten oder auf einem Laufwerk, das gerade nicht da ist; abgeschlossen wird sie, sobald jemand sie wieder erreicht.
        var row = await db.ReadAsync(r => r.FirstAsync<Row>("SELECT * FROM report_archives WHERE status = 'running' ORDER BY started_at LIMIT 1"), ct);
        if (row is not null && !File.Exists(PathOf(row)) && (row.Jobs + row.Events > 0 || !IsWritable(row.Folder)))
        {
            await FinishAsync(row, ArchiveStatus.Failed, "history.archive.interrupted", ct);
            row = null;
        }
        if (row is not null && row.Node != node.Id)
        {
            row.Node = node.Id;
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE report_archives SET node = @Node WHERE id = @Id", new { row.Node, row.Id }), ct);
        }
        if (!any && row is null) return null;

        var retention = await settings.GetAsync<HistoryRetentionSettings>(ct);
        var target = row?.Folder ?? FolderOf(retention);
        if (!IsWritable(target)) throw HistoryErrors.ArchiveFolder.With(("folder", target));
        if (row is null)
        {
            var id = Ids.New(clock.Now);
            row = new Row { Id = id, Name = $"setzerei-history-{clock.Now:yyyyMMdd-HHmmss}-{id[^6..]}.db", Folder = target, StartedAt = clock.Now, StartedBy = actor.ToRef().ToColumn(), Node = node.Id };
            await db.WriteAsync(tx => tx.ExecuteAsync(
                """
                INSERT INTO report_archives (id, name, folder, status, started_at, started_by, node, jobs, events, size, loaded)
                VALUES (@Id, @Name, @Folder, 'running', @StartedAt, @StartedBy, @Node, 0, 0, 0, 'none')
                """, row), ct);
        }
        try
        {
            await using (var file = await OpenAsync(PathOf(row), create: true, ct))
            {
                while (jobs is not null && await MoveAsync(file, row, JobTables, jobs, args, ct)) { }
                while (eventCondition is not null && await MoveAsync(file, row, ["history_events"], eventCondition, args, ct)) { }
                await using var info = await file.BeginTransactionAsync(ct);
                await file.ExecuteAsync("CREATE TABLE IF NOT EXISTS archive_info (name TEXT NOT NULL PRIMARY KEY, value TEXT NOT NULL)", transaction: info);
                foreach (var (name, value) in new[] { ("product", ProductInfo.Name), ("format", "1"), ("created", Times.Format(clock.Now)), ("id", row.Id) })
                {
                    await file.ExecuteAsync("INSERT OR REPLACE INTO archive_info (name, value) VALUES (@name, @value)", new { name, value }, info);
                }
                await info.CommitAsync(ct);
            }
            await MeasureAsync(row, ct);
            await FinishAsync(row, ArchiveStatus.Done, null, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Was schon in der Datei steht, ist aus der Datenbank gelöscht: Die Datei zählt also und bekommt trotzdem ihre Prüfsumme.
            await TryMeasureAsync(row, CancellationToken.None);
            await FinishAsync(row, ArchiveStatus.Failed, ex.Message, CancellationToken.None);
            throw;
        }
        await audit.WriteAsync(actor, new AuditEntry("reports", "reports.archived") { Target = new AuditTarget("archive", row.Id, row.Name), Details = new { row.Jobs, row.Events, row.Sha256 } }, CancellationToken.None);
        log.LogInformation("Verlauf ausgelagert: {Jobs} Aufträge und {Events} Ereignisse nach {File}", row.Jobs, row.Events, PathOf(row));
        return row.Id;
    }

    /// <summary>
    /// Schließt Dateien ab, deren Lauf unterbrochen wurde und die wieder erreichbar sind: Was in ihnen steht, ist aus der Datenbank gelöscht, und ohne
    /// Prüfsumme ließe es sich nicht zurückholen. An der Datei selbst ändert sich nichts.
    /// </summary>
    private async Task RepairAsync(CancellationToken ct)
    {
        foreach (var row in await db.ReadAsync(r => r.QueryAsync<Row>("SELECT * FROM report_archives WHERE status = 'failed' AND sha256 IS NULL ORDER BY started_at"), ct)) await RepairAsync(row, ct);
    }

    private async Task<bool> RepairAsync(Row row, CancellationToken ct)
    {
        if (!await TryMeasureAsync(row, ct)) return false;
        await FinishAsync(row, ArchiveStatus.Done, null, ct);
        log.LogInformation("Unterbrochenes Archiv abgeschlossen: {Jobs} Aufträge und {Events} Ereignisse in {File}", row.Jobs, row.Events, PathOf(row));
        return true;
    }

    /// <summary>Holt vor dem Prüfen oder Zurückholen das Abschließen nach, statt auf den nächsten Lauf zu warten.</summary>
    private async Task RepairAsync(string id, CancellationToken ct)
    {
        if (await db.ReadAsync(r => FindAsync(r, id), ct) is not { Status: "failed", Sha256: null } row) return;
        if (!File.Exists(PathOf(row))) throw HistoryErrors.ArchiveMissing.With(("node", row.Node));
        await using var lease = await leases.TryAcquireAsync(Lease, ct) ?? throw HistoryErrors.ArchiveBusy.Error();
        if (!await RepairAsync(row, ct)) throw HistoryErrors.ArchiveDamaged.Error();
    }

    /// <summary>Zählt, was in der Datei steht, und bildet Größe und Prüfsumme.</summary>
    private static async Task MeasureAsync(Row row, CancellationToken ct)
    {
        var path = PathOf(row);
        // Ein liegen gebliebenes Journal nimmt nur eine Verbindung zurück, die schreiben darf.
        await using (var file = await OpenAsync(path, create: File.Exists(path + "-journal"), ct)) (row.Jobs, row.Events, row.FromAt, row.ToAt) = await CountAsync(file);
        row.Size = new FileInfo(path).Length;
        row.Sha256 = await HashAsync(path, ct);
    }

    private async Task<bool> TryMeasureAsync(Row row, CancellationToken ct)
    {
        if (!File.Exists(PathOf(row))) return false;
        try
        {
            await MeasureAsync(row, ct);
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "Archiv {File} lässt sich nicht lesen.", PathOf(row));
            return false;
        }
    }

    /// <summary>Wendet die Aufbewahrungsfristen sofort an, statt auf die Nacht zu warten.</summary>
    public Task RequestRunAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsArchive);
        return db.WriteAsync(async tx =>
        {
            await ScheduledTasks.RequestAsync(tx, History.RetentionTask.TaskName, clock);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", "task.started") { Target = new AuditTarget("task", History.RetentionTask.TaskName, History.RetentionTask.TaskName) });
        }, ct);
    }

    /// <summary>Merkt das Zurückholen vor; die Aufgabe <see cref="LoadTask"/> erledigt es im Hintergrund.</summary>
    public async Task LoadAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsArchive);
        await RepairAsync(id, ct);
        await RequestAsync(access, id, ArchiveLoad.Loading, "reports.archiveLoaded", ct);
    }

    /// <summary>Entfernt zurückgeholte Einträge wieder; die Datei bleibt. Bricht ein laufendes Zurückholen ab.</summary>
    public Task UnloadAsync(IAccess access, string id, CancellationToken ct = default) => RequestAsync(access, id, ArchiveLoad.Removing, "reports.archiveRemoved", ct);

    /// <summary>Prüft die Datei gegen ihre Prüfsumme.</summary>
    public async Task VerifyAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsArchive);
        await RepairAsync(id, ct);
        var row = await db.ReadAsync(r => FindAsync(r, id), ct);
        await CheckFileAsync(row, ct);
    }

    /// <summary>Öffnet die Datei zum Herunterladen. Sie enthält alle Werte und Namen und braucht deshalb auch die Rechte daran.</summary>
    public async Task<(string Name, FileStream Content)> DownloadAsync(IAccess access, string id, CancellationToken ct = default)
    {
        foreach (var permission in (string[])[Permissions.OperationsArchive, Permissions.HistoryExport, Permissions.HistoryViewAll, Permissions.HistoryViewValues]) access.Require(permission);
        var row = await db.ReadAsync(r => FindAsync(r, id), ct);
        if (row.Status == "running") throw HistoryErrors.ArchiveBusy.Error();
        if (!File.Exists(PathOf(row))) throw HistoryErrors.ArchiveMissing.With(("node", row.Node));
        await audit.WriteAsync(access.Actor, new AuditEntry("reports", "reports.archiveDownloaded") { Target = new AuditTarget("archive", row.Id, row.Name) }, ct);
        return (row.Name, new FileStream(PathOf(row), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan));
    }

    /// <summary>Löscht die Datei endgültig.</summary>
    public async Task DeleteAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsArchive);
        await using var lease = await leases.TryAcquireAsync(Lease, ct) ?? throw HistoryErrors.ArchiveBusy.Error();
        var row = await db.ReadAsync(r => FindAsync(r, id), ct);
        if (row.Status == "running" || row.Loaded != "none") throw HistoryErrors.ArchiveBusy.Error();
        // Auf einem anderen Knoten läge die Datei sonst ohne Eintrag herum.
        if (!File.Exists(PathOf(row)) && row.Node != node.Id && Directory.Exists(row.Folder) is false) throw HistoryErrors.ArchiveMissing.With(("node", row.Node));
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("DELETE FROM report_archives WHERE id = @id", new { id });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("reports", "reports.archiveDeleted") { Target = new AuditTarget("archive", row.Id, row.Name), Details = new { row.Jobs, row.Events, row.Sha256 } });
        }, ct);
        File.Delete(PathOf(row));
        Announce(id);
    }

    /// <summary>
    /// Führt vorgemerktes Zurückholen und Entfernen aus. Lagert gerade die Aufbewahrung aus, wartet es darauf: Ein Zusammentreffen, etwa beim ersten
    /// Lauf nach dem Start, ist kein Fehler.
    /// </summary>
    public async Task RunRequestedAsync(CancellationToken ct)
    {
        if ((await RequestedAsync(ct)).Count == 0) return;
        await using var lease = await WaitForLeaseAsync(ct);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
        foreach (var row in await RequestedAsync(linked.Token))
        {
            if (row.Loaded == "loading") await ImportAsync(row, linked.Token);
            if (await StateAsync(row.Id, linked.Token) == "removing") await RemoveAsync(row, linked.Token);
            Announce(row.Id);
        }
    }

    private Task<IReadOnlyList<Row>> RequestedAsync(CancellationToken ct) =>
        db.ReadAsync(r => r.QueryAsync<Row>("SELECT * FROM report_archives WHERE loaded IN ('loading', 'removing') ORDER BY started_at"), ct);

    private async Task<ILease> WaitForLeaseAsync(CancellationToken ct)
    {
        while (true)
        {
            if (await leases.TryAcquireAsync(Lease, ct) is { } lease) return lease;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private async Task ImportAsync(Row row, CancellationToken ct)
    {
        try
        {
            await CheckFileAsync(row, ct);
            var recording = await settings.GetAsync<HistoryRecordingSettings>(ct);
            var anonymous = recording.AnonymizeAfterDays > 0 ? clock.UnixMs - recording.AnonymizeAfterDays * 86_400_000L : long.MinValue;
            await using var file = await OpenAsync(PathOf(row), create: false, ct);
            foreach (var root in (string[])["history_jobs", "history_events"])
            {
                if (await file.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @root", new { root }) == 0) continue;
                for (var last = "";;)
                {
                    if (await StateAsync(row.Id, ct) != "loading") return; // inzwischen abgebrochen
                    var ids = (await file.QueryAsync<string>($"SELECT id FROM {root} WHERE id > @last ORDER BY id LIMIT {Batch}", new { last })).AsList();
                    if (ids.Count == 0) break;
                    last = ids[^1];
                    var tables = new List<(string Table, List<IDictionary<string, object?>> Rows)>();
                    foreach (var table in root == "history_jobs" ? JobTables : [root])
                    {
                        if (await file.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @table", new { table }) == 0) continue;
                        tables.Add((table, await RowsAsync(file, table, table == root ? "id" : "job_id", ids)));
                    }
                    await db.WriteAsync(async tx =>
                    {
                        // Was noch oder schon wieder im Verlauf steht, bleibt unberührt – auch seine Etiketten und Werte.
                        var known = (await tx.QueryAsync<string>($"SELECT id FROM {root} WHERE id {{IN ids}}", new { ids = JsonList.Of(ids) })).ToHashSet(StringComparer.Ordinal);
                        foreach (var (table, rows) in tables)
                        {
                            foreach (var item in rows.Where(i => !known.Contains((string)i[table == root ? "id" : "job_id"]!)))
                            {
                                if (table == root)
                                {
                                    item["archive_id"] = row.Id;
                                    if (Convert.ToInt64(item[root == "history_jobs" ? "created_at" : "at"], CultureInfo.InvariantCulture) < anonymous) Anonymize(item);
                                }
                                var columns = item.Keys.ToList();
                                await tx.ExecuteAsync($"INSERT INTO {table} ({string.Join(", ", columns.Select(Safe))}) VALUES ({string.Join(", ", columns.Select(c => "@" + c))}) ON CONFLICT DO NOTHING", item);
                            }
                        }
                    }, ct);
                }
            }
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE report_archives SET loaded = 'loaded', loaded_at = @now, error = NULL WHERE id = @Id AND loaded = 'loading'", new { now = clock.Now, row.Id }), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE report_archives SET loaded = 'removing', error = @message WHERE id = @Id", new { message = HistoryRules.Cut(ex.Message, 1000), row.Id }), CancellationToken.None);
            log.LogError(ex, "Archiv {File} konnte nicht zurückgeholt werden.", row.Name);
        }
    }

    private async Task RemoveAsync(Row row, CancellationToken ct)
    {
        foreach (var table in (string[])["history_jobs", "history_events"])
        {
            while (await db.WriteAsync(tx => tx.ExecuteAsync($"DELETE FROM {table} WHERE id IN (SELECT id FROM {table} WHERE archive_id = @Id LIMIT {Batch})", new { row.Id }), ct) > 0) { }
        }
        await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE report_archives SET loaded = 'none', loaded_at = NULL, loaded_by = NULL WHERE id = @Id AND loaded = 'removing'", new { row.Id }), ct);
    }

    /// <summary>Überträgt den nächsten Schwung; <c>false</c>, wenn nichts mehr da ist.</summary>
    private async Task<bool> MoveAsync(SqliteConnection file, Row row, string[] tables, string condition, object args, CancellationToken ct)
    {
        var root = tables[0];
        var ids = await db.ReadAsync(r => r.QueryAsync<string>($"SELECT id FROM {root} WHERE {condition} ORDER BY id LIMIT {Batch}", args), ct);
        if (ids.Count == 0) return false;
        await using (var transaction = await file.BeginTransactionAsync(ct))
        {
            foreach (var table in tables)
            {
                var key = table == root ? "id" : "job_id";
                var rows = await db.ReadAsync(async r => (await r.QueryAsync<dynamic>($"SELECT * FROM {table} WHERE {key} {{IN ids}}", new { ids = JsonList.Of(ids) })).Select(i => (IDictionary<string, object?>)i).ToList(), ct);
                if (rows.Count == 0) continue;
                var columns = rows[0].Keys.Select(Safe).ToList();
                await file.ExecuteAsync($"CREATE TABLE IF NOT EXISTS {table} ({string.Join(", ", columns)}{(table == root ? ", PRIMARY KEY (id)" : "")})", transaction: transaction);
                if (table != root)
                {
                    await file.ExecuteAsync($"CREATE INDEX IF NOT EXISTS ix_{table}_job ON {table} (job_id)", transaction: transaction);
                    await file.ExecuteAsync($"DELETE FROM {table} WHERE job_id IN (SELECT value FROM json_each(@ids))", new { ids = JsonList.Of(ids) }, transaction);
                }
                foreach (var item in rows) await file.ExecuteAsync($"INSERT OR REPLACE INTO {table} ({string.Join(", ", columns)}) VALUES ({string.Join(", ", columns.Select(c => "@" + c))})", item, transaction);
            }
            await transaction.CommitAsync(ct);
        }
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync($"DELETE FROM {root} WHERE id {{IN ids}}", new { ids = JsonList.Of(ids) });
            await tx.ExecuteAsync($"UPDATE report_archives SET {(root == "history_jobs" ? "jobs = jobs" : "events = events")} + @count WHERE id = @Id", new { count = ids.Count, row.Id });
        }, ct);
        return true;
    }

    private static async Task<List<IDictionary<string, object?>>> RowsAsync(SqliteConnection file, string table, string key, IReadOnlyList<string> ids) =>
        [.. (await file.QueryAsync($"SELECT * FROM {table} WHERE {key} IN (SELECT value FROM json_each(@ids))", new { ids = JsonList.Of(ids) })).Select(i => (IDictionary<string, object?>)i)];

    private static void Anonymize(IDictionary<string, object?> item)
    {
        if (item.TryGetValue("person_kind", out var kind) && kind as string != "user") return;
        foreach (var column in (string[])["person_kind", "person_id", "person_name", "on_behalf_of", "confirmed_by", "resolved_by"])
        {
            if (item.ContainsKey(column)) item[column] = null;
        }
    }

    /// <summary>Spaltennamen kommen aus einer Datei: nur, was wie eine unserer Spalten aussieht.</summary>
    private static string Safe(string column) => column.Length is > 0 and < 64 && column.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_') ? column : throw HistoryErrors.ArchiveDamaged.Error();

    private static async Task<(long Jobs, long Events, DateTimeOffset? From, DateTimeOffset? To)> CountAsync(SqliteConnection file)
    {
        long jobs = 0, events = 0;
        long? from = null, to = null;
        foreach (var (table, column) in new[] { ("history_jobs", "created_at"), ("history_events", "at") })
        {
            if (await file.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @table", new { table }) == 0) continue;
            var (count, first, last) = await file.QueryFirstAsync<(long, long?, long?)>($"SELECT COUNT(*), MIN({column}), MAX({column}) FROM {table}");
            if (table == "history_jobs") jobs = count;
            else events = count;
            if (first is { } f && (from is null || f < from)) from = f;
            if (last is { } l && (to is null || l > to)) to = l;
        }
        return (jobs, events, from is { } a ? DateTimeOffset.FromUnixTimeMilliseconds(a) : null, to is { } b ? DateTimeOffset.FromUnixTimeMilliseconds(b) : null);
    }

    private static async Task<SqliteConnection> OpenAsync(string path, bool create, CancellationToken ct)
    {
        if (create && !File.Exists(path)) DataFolder.WritePrivateFile(path, []);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = create ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        try
        {
            await connection.OpenAsync(ct);
            // Kein WAL: Die Datei muss für sich allein vollständig sein. FULL: „bestätigt“ heißt auf der Platte.
            if (create) await connection.ExecuteAsync("PRAGMA journal_mode = DELETE; PRAGMA synchronous = FULL;");
            else await connection.ExecuteAsync("PRAGMA trusted_schema = 0; PRAGMA query_only = 1;");
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task RequestAsync(IAccess access, string id, ArchiveLoad wanted, string action, CancellationToken ct)
    {
        access.Require(Permissions.OperationsArchive);
        await db.WriteAsync(async tx =>
        {
            var row = await FindAsync(tx, id);
            if (row.Status == "running" || row.Sha256 is null) throw HistoryErrors.ArchiveBusy.Error();
            if (wanted == ArchiveLoad.Loading ? row.Loaded != "none" : row.Loaded is "none" or "removing") throw HistoryErrors.ArchiveBusy.Error();
            if (wanted == ArchiveLoad.Loading && !File.Exists(PathOf(row))) throw HistoryErrors.ArchiveMissing.With(("node", row.Node));
            await tx.ExecuteAsync("UPDATE report_archives SET loaded = @state, loaded_by = @by, error = NULL WHERE id = @id", new { state = EnumText.Of(wanted), by = access.Actor.ToRef().ToColumn(), id });
            await ScheduledTasks.RequestAsync(tx, LoadTask, clock);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("reports", action) { Target = new AuditTarget("archive", row.Id, row.Name) });
        }, ct);
        Announce(id);
    }

    private async Task CheckFileAsync(Row row, CancellationToken ct)
    {
        if (row.Sha256 is null) throw HistoryErrors.ArchiveBusy.Error();
        if (!File.Exists(PathOf(row))) throw HistoryErrors.ArchiveMissing.With(("node", row.Node));
        if (await HashAsync(PathOf(row), ct) != row.Sha256) throw HistoryErrors.ArchiveDamaged.Error();
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    private Task FinishAsync(Row row, ArchiveStatus status, string? error, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await tx.ExecuteAsync(
            "UPDATE report_archives SET status = @status, finished_at = @now, jobs = @Jobs, events = @Events, from_at = @FromAt, to_at = @ToAt, size = @Size, sha256 = @Sha256, error = @error WHERE id = @Id",
            new { status = EnumText.Of(status), now = clock.Now, row.Jobs, row.Events, row.FromAt, row.ToAt, row.Size, row.Sha256, error = HistoryRules.Cut(error, 1000), row.Id });
        events.PublishAfter(tx, "history", new { archive = row.Id }, new EventScope { Permission = Permissions.OperationsArchive });
    }, ct);

    private void Announce(string id) => events.Publish("history", new { archive = id }, new EventScope { Permission = Permissions.OperationsArchive });

    private Task<string?> StateAsync(string id, CancellationToken ct) => db.ReadAsync(r => r.ScalarAsync<string>("SELECT loaded FROM report_archives WHERE id = @id", new { id }), ct);

    private static async Task<Row> FindAsync(DbSession session, string id) => await session.FirstAsync<Row>("SELECT * FROM report_archives WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();

    private static string PathOf(Row row) => Path.Combine(row.Folder, row.Name);

    private ArchiveItem Map(Row row) => new()
    {
        Id = row.Id, Name = row.Name, Status = EnumText.Parse<ArchiveStatus>(row.Status), StartedAt = row.StartedAt, FinishedAt = row.FinishedAt, Node = row.Node, From = row.FromAt, To = row.ToAt, Jobs = row.Jobs,
        Events = row.Events, Size = row.Size, Sha256 = row.Sha256, Error = row.Error, Loaded = EnumText.Parse<ArchiveLoad>(row.Loaded), LoadedAt = row.LoadedAt, Available = File.Exists(PathOf(row)),
    };

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Folder { get; set; } = "";
        public string Status { get; set; } = "running";
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public string StartedBy { get; set; } = "";
        public string Node { get; set; } = "";
        public DateTimeOffset? FromAt { get; set; }
        public DateTimeOffset? ToAt { get; set; }
        public long Jobs { get; set; }
        public long Events { get; set; }
        public long Size { get; set; }
        public string? Sha256 { get; set; }
        public string? Error { get; set; }
        public string Loaded { get; set; } = "none";
        public DateTimeOffset? LoadedAt { get; set; }
        public string? LoadedBy { get; set; }
    }
}

/// <summary>Holt Archive zurück oder entfernt sie wieder, sobald jemand es angefordert hat.</summary>
internal sealed class ArchiveLoadTask(ArchiveService archives) : IScheduledTask
{
    public string Name => ArchiveService.LoadTask;

    public TimeSpan Interval => TimeSpan.FromHours(1); // holt nur Unterbrochenes nach; Anforderungen starten sofort

    public Task RunAsync(CancellationToken ct) => archives.RunRequestedAsync(ct);
}

/// <summary>
/// Nach dem Zurückspielen einer Sicherung läuft kein Archivvorgang mehr, der damals lief. Seine Datei schließt <see cref="ArchiveService"/> beim nächsten
/// Lauf ab, ohne sie zu ändern: Der Server, von dem die Sicherung stammt, kann sie noch benutzen.
/// </summary>
internal sealed class ArchiveRestoreCleanup : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        await tx.ExecuteAsync("UPDATE report_archives SET status = 'failed', error = 'history.archive.interrupted' WHERE status = 'running'");
        await tx.ExecuteAsync("UPDATE report_archives SET loaded = 'removing' WHERE loaded = 'loading'");
    }
}
