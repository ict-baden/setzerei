// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Exchange;

/// <summary>Neue Übernahme.</summary>
public sealed record ImportCreate
{
    /// <summary>Name; sonst Ordner oder Datum.</summary>
    public string? Name { get; init; }

    /// <summary>Weg.</summary>
    public ImportWay Way { get; init; }

    /// <summary>Freigegebener Ordner auf dem Server.</summary>
    public string? Root { get; init; }

    /// <summary>Unterordner oder ZIP-Datei darin; leer = alles.</summary>
    public string? Path { get; init; }

    /// <summary>Einstellungen.</summary>
    public StockOptions? Options { get; init; }
}

/// <summary>Änderung an einer Übernahme.</summary>
public sealed record ImportChange
{
    /// <summary>Fassung (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string?> Name { get; init; }

    /// <summary>Einstellungen; ein anderer Zielordner oder andere Teile lösen eine neue Prüfung aus.</summary>
    public StockOptions? Options { get; init; }
}

/// <summary>Freigegebener Ordner auf dem Server.</summary>
/// <param name="Path">Pfad.</param>
/// <param name="Reachable">Der Server kommt heran.</param>
public sealed record ImportRoot(string Path, bool Reachable);

/// <summary>Eintrag beim Aussuchen eines Ordners.</summary>
/// <param name="Name">Name.</param>
/// <param name="Path">Weg ab dem freigegebenen Ordner.</param>
/// <param name="Archive">ZIP-Datei statt Ordner.</param>
public sealed record ImportPlace(string Name, string Path, bool Archive);

/// <summary>Bestände übernehmen: einsammeln, prüfen, Bericht, übernehmen.</summary>
internal sealed class ImportService(Db db, ImportStage stage, LibraryTrees trees, DataFolder folder, ISettings settings, ExchangeSignal signal, IAuditLog audit, IEventHub events, Clock clock)
{
    private const int MaxOpen = 20;
    private const int MaxPlaces = 1000;

    private static readonly ListDefinition Imports = new ListDefinition("i.*", "exchange_imports i", "i.id")
        .Text("name", "i.name").Token("state", "i.state").Token("way", "i.way").Time("createdAt", "i.created_at").Time("finishedAt", "i.finished_at", nullable: true).Number("total", "i.total").Search("i.name").DefaultSort("-createdAt");

    private static readonly ListDefinition Entries = new ListDefinition("e.*", "exchange_import_items e", "e.id")
        .Number("position", "e.position").Token("kind", "e.kind").Token("state", "e.state").Token("severity", "e.severity").Token("outcome", "COALESCE(e.result, '')").Text("path", "e.path").Text("name", "e.name").Number("size", "e.size").Search("e.path").DefaultSort("path");

    public async Task<Page<ImportItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        return await db.ReadAsync(async r =>
        {
            var tree = await trees.GetAsync(r);
            return (await Imports.PageAsync<ImportRow>(r, query, ImportRow.Mine, new { owner = ImportRow.OwnerOf(access) })).Select(i => i.ToItem(tree));
        }, ct);
    }

    public async Task<ImportItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        return await db.ReadAsync(r => DetailAsync(r, access, id), ct);
    }

    public async Task<Page<ImportEntryItem>> EntriesAsync(IAccess access, string id, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        return await db.ReadAsync(async r =>
        {
            await ImportRow.LoadAsync(r, access, id);
            return (await Entries.PageAsync<ImportItemRow>(r, query, $"e.import_id = @import AND e.kind IN {ImportItemRow.Shown}", new { import = id })).Select(e => e.ToEntry());
        }, ct);
    }

    /// <summary>Bericht zum Herunterladen, Seite für Seite gelesen.</summary>
    public async Task ExportAsync(IAccess access, string id, ListQuery query, Func<ImportEntryItem, Task> write, CancellationToken ct = default)
    {
        string? after = null;
        do
        {
            var page = await EntriesAsync(access, id, query with { Limit = 200, Cursor = after }, ct);
            foreach (var item in page.Items) await write(item);
            after = page.Next;
        }
        while (after is not null);
    }

    /// <summary>Ordner, aus denen auf dem Server übernommen werden darf.</summary>
    public async Task<IReadOnlyList<ImportRoot>> RootsAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        var roots = (await settings.GetAsync<ImportSettings>(ct)).Folders;
        return await Task.Run(() => roots.Select(r => new ImportRoot(r, Directory.Exists(r))).ToList(), ct);
    }

    /// <summary>Unterordner und ZIP-Dateien zum Aussuchen.</summary>
    public async Task<IReadOnlyList<ImportPlace>> PlacesAsync(IAccess access, string root, string? path, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        var full = Resolve(await settings.GetAsync<ImportSettings>(ct), root, path);
        return await Task.Run(() =>
        {
            try
            {
                var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReparsePoint };
                var start = string.IsNullOrEmpty(path) ? "" : path.Trim('/', '\\').Replace('\\', '/') + "/";
                return (IReadOnlyList<ImportPlace>)[.. new DirectoryInfo(full).EnumerateFileSystemInfos("*", options).Where(e => e is DirectoryInfo || e.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)).Take(MaxPlaces)
                    .OrderBy(e => e is FileInfo).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Select(e => new ImportPlace(e.Name, start + e.Name, e is FileInfo))];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw ExchangeErrors.FolderNotAllowed.With(("path", full));
            }
        }, ct);
    }

    public async Task<ImportItem> CreateAsync(IAccess access, ImportCreate input, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        var validation = new Validation();
        var name = validation.Text("name", input.Name, 100);
        string? path = null;
        if (input.Way == ImportWay.Folder)
        {
            if (string.IsNullOrWhiteSpace(input.Root)) validation.Add("root", "common.required");
            else path = Resolve(await settings.GetAsync<ImportSettings>(ct), input.Root, input.Path);
        }
        validation.ThrowIfInvalid();
        if (string.IsNullOrEmpty(name)) name = path is not null ? Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) : clock.Now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var options = input.Options ?? new StockOptions();
        return await db.WriteAsync(async tx =>
        {
            await RequireTargetAsync(tx, access, options);
            if (await tx.ScalarAsync<long>($"SELECT COUNT(*) FROM exchange_imports i WHERE i.state IN ('collecting', 'checking', 'ready', 'running') AND {ImportRow.Mine}", new { owner = ImportRow.OwnerOf(access) }) >= MaxOpen) throw new Validation().Add("name", "common.tooMany", ("max", MaxOpen)).ToException();
            var id = Ids.New();
            await tx.ExecuteAsync(
                """
                INSERT INTO exchange_imports (id, name, way, state, is_open, owner_id, folder_path, options, created_at, created_by, touched_at, version)
                VALUES (@id, @name, @way, @state, @open, @by, @path, @options, @now, @by, @now, 1)
                """,
                new { id, name, way = EnumText.Of(input.Way), state = path is null ? "collecting" : "checking", open = path is null ? 0 : 1, by = access.Actor.ToRef().ToColumn(), path, options = SetzereiJson.Write(options), now = clock.UnixMs });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("exchange", "import.created") { Target = new AuditTarget("import", id, name), Details = new { way = EnumText.Of(input.Way), path } });
            Announce(tx, access, id, "created");
            return await DetailAsync(tx, access, id);
        }, ct);
    }

    /// <summary>Nimmt eine Datei oder ein ZIP an. Ein ZIP mit Verzeichnis der Setzerei wird wie jedes andere ausgepackt; die Prüfung erkennt es.</summary>
    public async Task<ImportItem> UploadAsync(IAccess access, string id, string path, Stream content, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        await db.ReadAsync(async r => RequireOpen(await ImportRow.LoadAsync(r, access, id)), ct);
        Directory.CreateDirectory(folder.Temp);
        var file = Path.Combine(folder.Temp, "eingang-" + Ids.New());
        try
        {
            var limit = (await settings.GetAsync<ImportSettings>(ct)).MaxMegabytes * 1048576L;
            await using (var target = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    if (target.Length + read > limit) throw ExchangeErrors.TooMuch.With(("files", null), ("megabytes", limit / 1048576));
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            var isZip = path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            await stage.AddAsync(id, isZip ? ImportStage.FromZipAsync(file) : One(path, file), GuardAsync, ct);
        }
        finally
        {
            File.Delete(file);
        }
        return await GetAsync(access, id, ct);

        async Task GuardAsync(DbTx tx)
        {
            await tx.ExecuteAsync("UPDATE exchange_imports SET version = version WHERE id = @id", new { id }); // eine Datei nach der anderen
            RequireOpen(await ImportRow.LoadAsync(tx, access, id));
            await tx.ExecuteOneAsync("UPDATE exchange_imports SET state = 'collecting', touched_at = @now, version = version + 1 WHERE id = @id", new { id, now = clock.UnixMs });
            Announce(tx, access, id, "collected");
        }

#pragma warning disable CS1998 // eine einzelne Datei
        static async IAsyncEnumerable<StockFile> One(string path, string file)
#pragma warning restore CS1998
        {
            yield return new StockFile(path, new FileInfo(file).Length, _ => Task.FromResult<Stream>(File.OpenRead(file)));
        }

        static bool RequireOpen(ImportRow row) => row.ItemWay == ImportWay.Upload && row.ItemState is ImportState.Collecting or ImportState.Ready ? true : throw ExchangeErrors.ImportState.With(("state", row.State));
    }

    /// <summary>Beginnt die Prüfung.</summary>
    public async Task<ImportItem> CheckAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        return await db.WriteAsync(async tx =>
        {
            var row = await ImportRow.LoadAsync(tx, access, id);
            if (row.ItemState is not (ImportState.Collecting or ImportState.Ready) || row.Total == 0 && await tx.ScalarAsync<long>("SELECT COUNT(*) FROM exchange_import_items WHERE import_id = @id", new { id }) == 0) throw ExchangeErrors.ImportState.With(("state", row.State));
            await BeginCheckAsync(tx, access, row, row.Plan, reread: true);
            return await DetailAsync(tx, access, id);
        }, ct);
    }

    public async Task<ImportItem> UpdateAsync(IAccess access, string id, ImportChange input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        return await db.WriteAsync(async tx =>
        {
            var row = await ImportRow.LoadAsync(tx, access, id);
            if (row.Version != version) throw CommonErrors.Changed.Error();
            if (row.ItemState is not (ImportState.Collecting or ImportState.Ready)) throw ExchangeErrors.ImportState.With(("state", row.State));
            var validation = new Validation();
            var name = input.Name.HasValue ? validation.Required("name", input.Name.Value, 100) : row.Name;
            validation.ThrowIfInvalid();
            var (old, options) = (row.Plan, input.Options ?? row.Plan);
            await RequireTargetAsync(tx, access, options);
            await tx.ExecuteOneAsync("UPDATE exchange_imports SET name = @name, options = @options, touched_at = @now, version = version + 1 WHERE id = @id", new { id, name, options = SetzereiJson.Write(options), now = clock.UnixMs });
            // Umgang mit Vorhandenem und das Einschalten der Drucker entscheiden sich erst beim Übernehmen.
            if (row.ItemState == ImportState.Ready && (old.TargetFolderId != options.TargetFolderId || old.Versions != options.Versions || old.Printers != options.Printers || old.Variables != options.Variables)) await BeginCheckAsync(tx, access, row, options);
            Announce(tx, access, id, "updated");
            return await DetailAsync(tx, access, id);
        }, ct);
    }

    /// <summary>Wählt Gegenstände ab oder wieder an.</summary>
    public async Task<ImportItem> SelectAsync(IAccess access, string id, IReadOnlyList<string> ids, bool include, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        return await db.WriteAsync(async tx =>
        {
            var row = await ImportRow.LoadAsync(tx, access, id);
            if (row.ItemState != ImportState.Ready) throw ExchangeErrors.ImportState.With(("state", row.State));
            await tx.ExecuteAsync("UPDATE exchange_import_items SET state = @to WHERE import_id = @id AND id {IN ids} AND state = @from", new { id, ids = JsonList.Of(ids), to = include ? "pending" : "excluded", from = include ? "excluded" : "pending" });
            await tx.ExecuteOneAsync("UPDATE exchange_imports SET touched_at = @now, version = version + 1 WHERE id = @id", new { id, now = clock.UnixMs });
            Announce(tx, access, id, "updated");
            return await DetailAsync(tx, access, id);
        }, ct);
    }

    /// <summary>Beginnt die Übernahme oder setzt eine angehaltene oder gescheiterte fort.</summary>
    public async Task<ImportItem> StartAsync(IAccess access, string id, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        return await db.WriteAsync(async tx =>
        {
            var row = await ImportRow.LoadAsync(tx, access, id);
            if (row.Version != version) throw CommonErrors.Changed.Error();
            var again = row.ItemState is ImportState.Partial or ImportState.Failed or ImportState.Canceled;
            if (!again && row.ItemState != ImportState.Ready) throw ExchangeErrors.ImportState.With(("state", row.State));
            await RequireTargetAsync(tx, access, row.Plan);
            if (again && row.StartedAt is null)
            {
                // Schon die Prüfung kam nicht zu Ende.
                await BeginCheckAsync(tx, access, row, row.Plan);
                return await DetailAsync(tx, access, id);
            }
            if (again) await tx.ExecuteAsync("UPDATE exchange_import_items SET state = 'pending', error = NULL WHERE import_id = @id AND state = 'failed'", new { id });
            if (await tx.ScalarAsync<long>($"SELECT COUNT(*) FROM exchange_import_items WHERE import_id = @id AND state = 'pending' AND kind IN {ImportItemRow.Shown}", new { id }) == 0) throw ExchangeErrors.ImportState.With(("state", "empty"));
            var total = await tx.ScalarAsync<int>($"SELECT COUNT(*) FROM exchange_import_items WHERE import_id = @id AND state IN ('pending', 'done') AND kind IN {ImportItemRow.Shown}", new { id });
            await tx.ExecuteOneAsync("UPDATE exchange_imports SET state = 'running', is_open = 1, cancel = 0, error = NULL, failed = 0, total = @total, started_at = COALESCE(started_at, @now), finished_at = NULL, touched_at = @now, version = version + 1 WHERE id = @id",
                new { id, total, now = clock.UnixMs });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("exchange", "import.started") { Target = new AuditTarget("import", id, row.Name), Details = new { total } });
            Announce(tx, access, id, "started");
            return await DetailAsync(tx, access, id);
        }, ct);
    }

    /// <summary>Hält an; was schon übernommen ist, bleibt.</summary>
    public async Task<ImportItem> CancelAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        return await db.WriteAsync(async tx =>
        {
            var row = await ImportRow.LoadAsync(tx, access, id);
            if (!row.IsOpen) throw ExchangeErrors.ImportState.With(("state", row.State));
            await tx.ExecuteOneAsync("UPDATE exchange_imports SET cancel = 1 WHERE id = @id", new { id });
            Announce(tx, access, id, "canceling");
            return await DetailAsync(tx, access, id);
        }, ct);
    }

    /// <summary>Verwirft eine Übernahme samt Bericht und zwischengelegten Dateien; Übernommenes bleibt.</summary>
    public async Task DeleteAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        await db.WriteAsync(async tx =>
        {
            var row = await ImportRow.LoadAsync(tx, access, id);
            if (row.IsOpen) throw ExchangeErrors.ImportState.With(("state", row.State));
            await tx.ExecuteOneAsync("DELETE FROM exchange_imports WHERE id = @id", new { id });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("exchange", "import.deleted") { Target = new AuditTarget("import", id, row.Name) });
            Announce(tx, access, id, "deleted");
        }, ct);
    }

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.LibraryImport);
        return action == "delete" ? BulkResult.RunAsync(ids, id => DeleteAsync(access, id, ct)) : throw BulkInput.UnknownAction();
    }

    /// <summary>Weg unter einem freigegebenen Ordner; sonst SET-7542.</summary>
    private static string Resolve(ImportSettings settings, string root, string? path)
    {
        try
        {
            var full = ServerFolders.Resolve(settings.Folders, root, (path ?? "").Trim('/', '\\'));
            ServerFolders.RequireNoEscape(root, Directory.Exists(full) ? full : Path.GetDirectoryName(full) ?? full);
            if (Directory.Exists(full) || File.Exists(full) && full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return full;
        }
        catch (ApiException)
        {
            // gleich mit dem Fehler dieses Moduls
        }
        throw ExchangeErrors.FolderNotAllowed.With(("path", string.IsNullOrEmpty(path) ? root : path));
    }

    /// <summary>Auch zwischen Auftrag und Ausführung darf die Freigabe eines Ordners enden.</summary>
    public static void RequireAllowed(ImportSettings settings, string path)
    {
        if (!settings.Folders.Any(f => ServerFolders.Contains(f, path))) throw ExchangeErrors.FolderNotAllowed.With(("path", path));
    }

    private async Task RequireTargetAsync(DbTx tx, IAccess access, StockOptions options)
    {
        if (options.TargetFolderId is not null && (await trees.GetAsync(tx)).Find(options.TargetFolderId) is null) throw new Validation().Add("options.targetFolderId", "exchange.folderGone").ToException();
        access.RequireFolder(options.TargetFolderId, FolderRight.Write);
    }

    /// <param name="tx">Transaktion.</param>
    /// <param name="access">Handelnder.</param>
    /// <param name="row">Übernahme.</param>
    /// <param name="options">Einstellungen.</param>
    /// <param name="reread">Einen Ordner auf dem Server neu einlesen. Andere Einstellungen oder eine unterbrochene Prüfung brauchen das nicht.</param>
    private async Task BeginCheckAsync(DbTx tx, IAccess access, ImportRow row, StockOptions options, bool reread = false)
    {
        await RequireTargetAsync(tx, access, options);
        await tx.ExecuteOneAsync(
            """
            UPDATE exchange_imports SET state = 'checking', is_open = 1, cancel = 0, error = NULL, done = 0, summary = CASE WHEN @reread = 1 AND way = 'folder' THEN NULL ELSE summary END,
                finished_at = NULL, touched_at = @now, version = version + 1 WHERE id = @Id
            """, new { row.Id, reread = reread ? 1 : 0, now = clock.UnixMs });
        Announce(tx, access, row.Id, "checking");
    }

    private async Task<ImportItem> DetailAsync(DbSession session, IAccess access, string id) => (await ImportRow.LoadAsync(session, access, id)).ToItem(await trees.GetAsync(session));

    private void Announce(DbTx tx, IAccess access, string id, string change)
    {
        events.PublishAfter(tx, ExchangeTopics.Imports, new { id, change }, ImportRow.ScopeOf(ImportRow.OwnerOf(access)));
        tx.AfterCommit(signal.Wake);
    }
}
