// SPDX-License-Identifier: MIT
using System.Text;
using Microsoft.Extensions.Logging;
using Plakette.Core.Printing;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Core.Exchange;

/// <summary>
/// Prüft und übernimmt Bestände im Hintergrund, mit den Rechten dessen, der sie begonnen hat. Jede Datei ist mit allen Fassungen eine
/// Transaktion samt Vermerk; nach einem Neustart geht es bei der nächsten offenen weiter.
/// </summary>
internal sealed class ImportRunner(
    Db db, ImportStage stage, ImportCheck check, IContentStore contents, ContentIntake intake, RevisionWriter writer, FileService files, FolderService folders, LibraryTrees trees, PrinterService printers, GlobalVariableService variables,
    IAccessFactory accounts, ISettings settings, WorkAttempts attempts, IAuditLog audit, IEventHub events, Clock clock, ILogger<ImportRunner> logger)
{
    /// <summary>Alleinrecht je Übernahme.</summary>
    public static string LeaseOf(string id) => $"exchange.import:{id}";

    public async Task RunAsync(string id, ILease lease, CancellationToken ct)
    {
        var (import, access) = await db.ReadAsync(async r =>
        {
            var row = await ImportRow.LoadAsync(r, id);
            return (row, PrincipalRef.FromColumn(row.OwnerId) is { } who ? await accounts.ForAsync(r, who) : null);
        }, ct);
        if (!import.IsOpen) return;
        try
        {
            if (access is null || !access.Has(Permissions.LibraryImport)) throw CommonErrors.Forbidden.Error(); // Konto inzwischen gesperrt
            if (import.ItemState == ImportState.Checking) await CheckAsync(import, access, lease, ct);
            else await ExecuteAsync(import, access, lease, ct);
        }
        catch (ApiException ex) when (!ct.IsCancellationRequested)
        {
            await FinishAsync(import, ImportState.Failed, ex.ToInfo(), lease, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !db.IsUnavailable(ex))
        {
            logger.LogWarning("Übernahme {Name}: {Message}", import.Name, ex.Message);
            await FinishAsync(import, ImportState.Failed, ExchangeErrors.FileUnreadable.With(("name", import.FolderPath ?? import.Name), ("detail", ex.Message)).ToInfo(), lease, ct);
        }
        catch (Exception ex) when (ExchangeWorker.IsUnexpected(ex, db, ct))
        {
            logger.LogError(ex, "Übernahme {Name} ist gescheitert.", import.Name);
            await FinishAsync(import, ImportState.Failed, CommonErrors.Internal.Error().ToInfo(), lease, ct);
        }
    }

    // ---- Prüfen ----

    private async Task CheckAsync(ImportRow import, IAccess access, ILease lease, CancellationToken ct)
    {
        if (import is { FolderPath: { } path, Summary: null })
        {
            ImportService.RequireAllowed(await settings.GetAsync<ImportSettings>(ct), path);
            await db.WriteAsync(async tx =>
            {
                await lease.AssertHeldAsync(tx);
                await tx.ExecuteAsync("DELETE FROM exchange_import_items WHERE import_id = @Id", new { import.Id });
                await tx.ExecuteOneAsync("UPDATE exchange_imports SET ignored = 0, ignored_paths = NULL, total = 0, bytes = 0 WHERE id = @Id", new { import.Id });
            }, ct);
            var source = File.Exists(path) ? ImportStage.FromZipAsync(path) : Directory.Exists(path) ? ImportStage.FromFolderAsync(path) : throw ExchangeErrors.FolderNotAllowed.With(("path", path));
            await attempts.RunAsync($"exchange.import.collect:{import.Id}", () => stage.AddAsync(import.Id, WatchedAsync(source), tx => lease.AssertHeldAsync(tx), ct), ct);
            if (await IsCanceledAsync(import, ct)) { await FinishAsync(import, ImportState.Canceled, null, lease, ct); return; }
            // Eingesammelt: Eine unterbrochene Prüfung liest den Ordner nicht noch einmal.
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE exchange_imports SET summary = '{}' WHERE id = @Id", new { import.Id }), ct);
        }
        var canceled = false;
        var summary = await check.RunAsync(import, access, lease, async done =>
        {
            await ProgressAsync(import, done, ct);
            return !(canceled = await IsCanceledAsync(import, ct));
        }, ct);
        if (canceled)
        {
            await FinishAsync(import, ImportState.Canceled, null, lease, ct);
            return;
        }
        await db.WriteAsync(async tx =>
        {
            await lease.AssertHeldAsync(tx);
            await tx.ExecuteOneAsync($"UPDATE exchange_imports SET state = 'ready', summary = @summary, total = (SELECT COUNT(*) FROM exchange_import_items i WHERE i.import_id = @Id AND i.kind IN {ImportItemRow.Shown}), done = 0, failed = 0, skipped = 0, touched_at = @now, version = version + 1 WHERE id = @Id", new { import.Id, summary = SetzereiJson.Write(summary), now = clock.UnixMs });
            Announce(tx, import, "checked");
        }, ct);

        async IAsyncEnumerable<StockFile> WatchedAsync(IAsyncEnumerable<StockFile> source)
        {
            var seen = 0;
            await foreach (var file in source)
            {
                if (++seen % 50 == 0 && await IsCanceledAsync(import, ct)) yield break;
                yield return file;
            }
        }
    }

    // ---- Übernehmen ----

    private async Task ExecuteAsync(ImportRow import, IAccess access, ILease lease, CancellationToken ct)
    {
        var plan = import.Plan;
        var (paths, preferred, archive) = await db.ReadAsync(async r => (
            await r.QueryAsync<string>("SELECT path FROM exchange_import_items WHERE import_id = @Id AND kind = 'file' AND content_sha256 IS NOT NULL", new { import.Id }),
            (await r.QueryAsync<string>("SELECT data FROM exchange_import_items WHERE import_id = @Id AND kind = 'meta'", new { import.Id })).SelectMany(d => SetzereiJson.Read<ImportItemData>(d)?.Preferred ?? []).ToList(),
            SetzereiJson.Read<ImportSummary>(import.Summary)?.Archive), ct);
        var stock = new StockPaths(paths, preferred);
        var told = clock.Time.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await IsCanceledAsync(import, ct))
            {
                await FinishAsync(import, ImportState.Canceled, null, lease, ct);
                return;
            }
            var item = await db.ReadAsync(r => r.FirstAsync<ImportItemRow>($"SELECT * FROM exchange_import_items WHERE import_id = @Id AND state = 'pending' AND kind IN {ImportItemRow.Shown} ORDER BY position, id LIMIT 1", new { import.Id }), ct);
            if (item is null) break;
            try
            {
                await attempts.RunAsync($"exchange.import.item:{item.Id}", () => item.ItemKind switch
                {
                    ImportKind.Printer => PrinterAsync(import, plan, item, access, lease, ct),
                    ImportKind.Folder => FolderAsync(import, plan, item, access, lease, ct),
                    ImportKind.Variable => VariableAsync(import, item, access, lease, ct),
                    _ => FileAsync(import, plan, item, stock, access, archive, lease, ct),
                }, ct);
            }
            catch (ApiException ex)
            {
                await FailAsync(import, item, ex.ToInfo(), lease, ct);
            }
            catch (Exception ex) when (ExchangeWorker.IsUnexpected(ex, db, ct))
            {
                logger.LogError(ex, "Übernahme {Name}: {Path} ist gescheitert.", import.Name, item.Path);
                await FailAsync(import, item, CommonErrors.Internal.Error().ToInfo(), lease, ct);
            }
            if (clock.Time.GetElapsedTime(told) > TimeSpan.FromMilliseconds(700))
            {
                told = clock.Time.GetTimestamp();
                events.Publish(ExchangeTopics.Imports, new { id = import.Id, change = "progress" }, ImportRow.ScopeOf(import.OwnerId));
            }
        }
        await FinishAsync(import, null, null, lease, ct);
    }

    /// <summary>Legt einen Ordner aus einem Archiv an. Bemerkung und Schlagwörter eines vorhandenen ändert nur, wer Vorhandenes ergänzen lässt.</summary>
    private Task FolderAsync(ImportRow import, StockOptions plan, ImportItemRow item, IAccess access, ILease lease, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await lease.AssertHeldAsync(tx);
        var data = item.Content;
        var (id, created) = await folders.EnsureAsync(tx, access, plan.TargetFolderId, item.Path.Split('/'));
        var here = (await trees.FreshAsync(tx)).Find(id)!;
        var tags = (await FileReader.TagsAsync(tx, "folder", [here.Id]))[here.Id].ToList();
        var same = (data.Description is null || data.Description == here.Description) && data.Tags.All(t => tags.Any(h => NameKey.Of(h) == NameKey.Of(t)));
        var outcome = created ? ImportOutcome.Added : ImportOutcome.Unchanged;
        if (!same)
        {
            var bare = here.Description is null && tags.Count == 0;
            if (created || bare || plan.Existing == ExistingFiles.Revise)
            {
                await folders.UpdateAsync(tx, access, here.Id, new FolderInput { Description = data.Description ?? here.Description, Tags = new Optional<IReadOnlyList<string>>([.. tags.Concat(data.Tags).DistinctBy(NameKey.Of)], true) });
                if (!created) outcome = ImportOutcome.Revised;
            }
            else outcome = ImportOutcome.Skipped;
        }
        await DoneAsync(tx, import, item, outcome, here.Id);
    }, ct);

    private async Task FileAsync(ImportRow import, StockOptions plan, ImportItemRow item, StockPaths stock, IAccess access, string? archive, ILease lease, CancellationToken ct)
    {
        var data = item.Content;
        var older = plan.Versions && data.Versions > 0
            ? await db.ReadAsync(r => r.QueryAsync<ImportItemRow>("SELECT * FROM exchange_import_items WHERE import_id = @Id AND kind = 'version' AND path_key LIKE @start ESCAPE '!' ORDER BY position", new { import.Id, start = Escape(NameKey.Of(item.Path)) + "#______" }), ct) : [];
        var path = item.Folder.Length == 0 ? [] : item.Folder.Split('/');
        // Die Prüfung löst Pfade ab dem Ordner der Vorlage auf; ihn muss es dafür schon geben.
        var near = LibraryNames.KindOf(item.Name) != LibraryFileKind.Template ? plan.TargetFolderId : await db.WriteAsync(async tx =>
        {
            await lease.AssertHeldAsync(tx);
            return (await folders.EnsureAsync(tx, access, plan.TargetFolderId, path)).FolderId;
        }, ct);
        // Alles Teure vor der Transaktion. Eine alte Fassung, die die Ablage heute nicht annimmt, hält die neue nicht auf.
        var versions = new List<(IntakeContent Content, ImportItemData Data)>();
        foreach (var row in older)
        {
            try
            {
                versions.Add((await PrepareAsync(row), row.Content));
            }
            catch (ApiException ex)
            {
                logger.LogInformation("Übernahme {Name}: Fassung {Number} von {Path} entfällt ({Error}).", import.Name, row.Content.Number, item.Path, ex.Key);
            }
        }
        versions.Add((await PrepareAsync(item), data));
        await db.WriteAsync(async tx =>
        {
            await lease.AssertHeldAsync(tx);
            var (target, _) = await folders.EnsureAsync(tx, access, plan.TargetFolderId, path);
            var name = item.Name;
            var existing = await tx.FirstAsync<string>("SELECT id FROM library_files WHERE place = @place AND name_key = @key", new { place = LibraryNames.Place(target), key = NameKey.Of(name) });
            var outcome = ImportOutcome.Added;
            FileRow file;
            if (existing is not null)
            {
                file = await FileService.LockAsync(tx, existing);
                var latest = await FileService.LatestAsync(tx, file);
                if (latest.ContentSha256 == versions[^1].Content.Sha256) outcome = ImportOutcome.Unchanged;
                else if (plan.Existing == ExistingFiles.Skip) outcome = ImportOutcome.Skipped;
                else if (plan.Existing == ExistingFiles.Revise)
                {
                    outcome = ImportOutcome.Revised;
                    var (content, about) = versions[^1];
                    if (await files.ReviseAsync(tx, access, file, content, RevisionOrigin.Imported, about.Comment ?? import.Name, about.Number, RevisionNumber.Parse(about.Number)) is { } added) await OriginAsync(tx, import, archive, added.Id, about);
                }
                else (outcome, name) = (ImportOutcome.Renamed, await LibraryNames.FreeAsync(name, true, n => LibraryNames.IsTakenAsync(tx, target, n)));
                if (outcome != ImportOutcome.Renamed)
                {
                    if (outcome == ImportOutcome.Revised) await DescribeAsync(file.Id);
                    await DoneAsync(tx, import, item, outcome, file.Id);
                    return;
                }
            }
            if (await LibraryNames.IsTakenAsync(tx, target, name)) throw CommonErrors.NameTaken.ForField("name"); // ein Ordner heißt so
            RevisionRow revision;
            (file, revision) = await writer.CreateAsync(tx, access, target, name, versions[0].Content, RevisionOrigin.Imported, versions[0].Data.Comment, versions[0].Data.Number, RevisionNumber.Parse(versions[0].Data.Number));
            await files.RecordAsync(tx, access, "file.created", file, "created", new { revision = revision.Number, import = import.Name, path = await files.PathAsync(tx, file) });
            await OriginAsync(tx, import, archive, revision.Id, versions[0].Data);
            foreach (var (content, about) in versions.Skip(1))
            {
                file = await FileService.LockAsync(tx, file.Id);
                if (await files.ReviseAsync(tx, access, file, content, RevisionOrigin.Imported, about.Comment, about.Number, RevisionNumber.Parse(about.Number)) is { } added) await OriginAsync(tx, import, archive, added.Id, about);
            }
            await DescribeAsync(file.Id);
            await DoneAsync(tx, import, item, outcome, file.Id);

            async Task DescribeAsync(string id)
            {
                if (!string.IsNullOrWhiteSpace(data.Description) || data.Tags.Count > 0) await files.UpdateAsync(tx, access, id, new FileInput { Description = data.Description, Tags = new Optional<IReadOnlyList<string>>(data.Tags, true) });
                if (data.Retired && access.HasFolder(target, FolderRight.Manage)) await files.UpdateAsync(tx, access, id, new FileInput { Retired = true });
            }
        }, ct);

        async Task<IntakeContent> PrepareAsync(ImportItemRow row)
        {
            var bytes = (row.ContentSha256 is { } sha ? await contents.GetAsync(sha, ct) : null) ?? throw ExchangeErrors.FileUnreadable.With(("name", item.Path));
            if (LibraryNames.KindOf(item.Name) == LibraryFileKind.Template) bytes = stock.Rewrite(bytes, item.Folder).Content;
            return await intake.PrepareAsync(item.Name, bytes, near, ct);
        }

        static string Escape(string text) => text.Replace("!", "!!", StringComparison.Ordinal).Replace("%", "!%", StringComparison.Ordinal).Replace("_", "!_", StringComparison.Ordinal);
    }

    private Task OriginAsync(DbTx tx, ImportRow import, string? archive, string revisionId, ImportItemData data) => tx.ExecuteAsync(
        """
        INSERT INTO exchange_origins (revision_id, kind, source_id, source_name, instance, number, author, authored_at, publisher, published_at, approvals, fetched_at, run_id, imported_by)
        VALUES (@revisionId, 'import', NULL, @name, NULL, @Number, @Author, @AuthoredAt, @Publisher, @PublishedAt, @approvals, @now, @Id, @OwnerId)
        """, new { revisionId, name = archive ?? import.Name, data.Number, data.Author, data.AuthoredAt, data.Publisher, data.PublishedAt, approvals = SetzereiJson.Write(data.Approvals), now = clock.UnixMs, import.Id, import.OwnerId });

    // ---- Drucker und Variablen ----

    private async Task PrinterAsync(ImportRow import, StockOptions plan, ImportItemRow item, IAccess access, ILease lease, CancellationToken ct)
    {
        var printer = item.Content.Printer ?? throw CommonErrors.Internal.Error();
        var known = (await db.ReadAsync(r => r.QueryAsync<NamedRef>("SELECT id, name FROM printers"), ct)).GroupBy(p => NameKey.Of(p.Name)).ToDictionary(g => g.Key, g => g.First().Id);
        if (known.TryGetValue(NameKey.Of(item.Name), out var here))
        {
            await db.WriteAsync(async tx => { await lease.AssertHeldAsync(tx); await DoneAsync(tx, import, item, ImportOutcome.Skipped, here); }, ct);
            return;
        }
        await db.WriteAsync(tx => lease.AssertHeldAsync(tx), ct);
        var input = new PrinterInput
        {
            Name = item.Name, Language = printer.Language, DeviceProfile = printer.ProfileId, Dpi = printer.Dpi, Heads = printer.Heads, HeadWidthMm = printer.HeadWidthMm, Enabled = plan.EnablePrinters, Fonts = new Optional<IReadOnlyList<string>>(printer.Fonts, true),
            Connection = printer.Kind switch
            {
                PrinterKind.System => PrinterConnection.System, PrinterKind.File => PrinterConnection.File, PrinterKind.Group => PrinterConnection.Group, _ => printer.CertificateSha256 is null ? PrinterConnection.Network : PrinterConnection.Tls,
            },
        };
        input = printer.Kind == PrinterKind.Group
            ? input with { GroupMode = printer.GroupMode, MemberIds = new Optional<IReadOnlyList<string>>([.. printer.Members.Select(m => known.GetValueOrDefault(NameKey.Of(m))).OfType<string>()], true) }
            : input with { Address = printer.Address, CertificateSha256 = printer.CertificateSha256 is null ? default : new Optional<string?>(printer.CertificateSha256, true) };
        var created = await printers.CreateAsync(access, input, ct);
        await db.WriteAsync(async tx => { await lease.AssertHeldAsync(tx); await DoneAsync(tx, import, item, ImportOutcome.Added, created.Id); }, ct);
    }

    private async Task VariableAsync(ImportRow import, ImportItemRow item, IAccess access, ILease lease, CancellationToken ct)
    {
        await db.WriteAsync(tx => lease.AssertHeldAsync(tx), ct);
        var result = await variables.ImportAsync(access, Encoding.UTF8.GetBytes(item.Content.Variable ?? ""), new ImportOptions { Preview = false }, ct);
        var entry = result.Items.Single();
        if (entry.Action == "invalid") throw new ApiException(CommonErrors.Invalid.Status, CommonErrors.Invalid.Code, CommonErrors.Invalid.Key) { Fields = entry.Errors };
        await db.WriteAsync(async tx =>
        {
            await lease.AssertHeldAsync(tx);
            await DoneAsync(tx, import, item, entry.Action == "create" ? ImportOutcome.Added : ImportOutcome.Skipped, await tx.FirstAsync<string>("SELECT id FROM variables_globals WHERE name_key = @key", new { key = NameKey.Of(item.Name) }));
        }, ct);
    }

    // ---- Buchführung ----

    private static async Task DoneAsync(DbTx tx, ImportRow import, ImportItemRow item, ImportOutcome outcome, string? localId)
    {
        await tx.ExecuteOneAsync("UPDATE exchange_import_items SET state = 'done', result = @result, local_id = @localId, error = NULL WHERE id = @Id", new { item.Id, result = EnumText.Of(outcome), localId });
        await tx.ExecuteOneAsync($"UPDATE exchange_imports SET done = done + 1{(outcome is ImportOutcome.Skipped or ImportOutcome.Unchanged ? ", skipped = skipped + 1" : "")} WHERE id = @Id", new { import.Id });
    }

    private Task FailAsync(ImportRow import, ImportItemRow item, ErrorInfo error, ILease lease, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await lease.AssertHeldAsync(tx);
        await tx.ExecuteOneAsync("UPDATE exchange_import_items SET state = 'failed', error = @error WHERE id = @Id", new { item.Id, error = SetzereiJson.Write(error) });
        await tx.ExecuteOneAsync("UPDATE exchange_imports SET failed = failed + 1 WHERE id = @Id", new { import.Id });
    }, ct);

    private Task<bool> IsCanceledAsync(ImportRow import, CancellationToken ct) => db.ReadAsync(r => r.ScalarAsync<bool>("SELECT cancel FROM exchange_imports WHERE id = @Id", new { import.Id }), ct);

    private async Task ProgressAsync(ImportRow import, int done, CancellationToken ct)
    {
        await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE exchange_imports SET done = @done WHERE id = @Id", new { import.Id, done }), ct);
        events.Publish(ExchangeTopics.Imports, new { id = import.Id, change = "progress" }, ImportRow.ScopeOf(import.OwnerId));
    }

    private Task FinishAsync(ImportRow import, ImportState? forced, ErrorInfo? error, ILease lease, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await lease.AssertHeldAsync(tx);
        var now = await ImportRow.LoadAsync(tx, import.Id);
        if (!now.IsOpen) return;
        var state = forced ?? (now.Failed > 0 ? ImportState.Partial : ImportState.Done);
        await tx.ExecuteOneAsync("UPDATE exchange_imports SET state = @state, is_open = 0, cancel = 0, error = @error, finished_at = @at, touched_at = @at, version = version + 1 WHERE id = @Id",
            new { import.Id, state = EnumText.Of(state), error = error is null ? null : SetzereiJson.Write(error), at = clock.UnixMs });
        // Fertig: Die zwischengelegten Dateien braucht niemand mehr.
        if (state == ImportState.Done) await tx.ExecuteAsync("UPDATE exchange_import_items SET content_sha256 = NULL WHERE import_id = @Id", new { import.Id });
        if (now.ItemState == ImportState.Running)
        {
            await audit.AppendAsync(tx, PrincipalRef.FromColumn(now.OwnerId) is { Kind: ActorKind.User, Id: { } id, Name: var name } ? new Actor(id, name, ActorKind.User, null, null) : Actor.System(), new AuditEntry("exchange", "import.finished")
            {
                Target = new AuditTarget("import", import.Id, import.Name), Success = state is not ImportState.Failed, Details = new { state = EnumText.Of(state), done = now.Done, failed = now.Failed, skipped = now.Skipped, error = error?.Code },
            });
        }
        Announce(tx, import, "finished");
    }, ct);

    private void Announce(DbTx tx, ImportRow import, string change) => events.PublishAfter(tx, ExchangeTopics.Imports, new { id = import.Id, change }, ImportRow.ScopeOf(import.OwnerId));
}
