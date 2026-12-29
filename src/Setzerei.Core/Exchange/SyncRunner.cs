// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Exchange;

/// <summary>Wartezeiten des Austauschs; Prüfungen stellen sie kurz.</summary>
internal sealed class ExchangeTimes
{
    /// <summary>So lange gilt das Verzeichnis der Quelle in einem langen Lauf; dann wird sie noch einmal gefragt, was sie anbietet.</summary>
    public TimeSpan Offer { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>So oft wird nach fälligen Läufen gesehen.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Pausen, wenn die Quelle mitten im Lauf nicht antwortet; danach bricht er ab und lässt sich fortsetzen.</summary>
    public IReadOnlyList<TimeSpan> Retries { get; init; } = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1)];
}

/// <summary>
/// Führt einen Lauf aus: vergleichen, übernehmen, abschließen. Jeder Gegenstand ist eine eigene Transaktion mit dem Vermerk, dass er erledigt
/// ist; ein Neustart oder ein anderer Knoten macht beim nächsten offenen weiter. Übernommen wird nur, was die Quelle auch jetzt noch anbietet: Eine
/// Vorschau kann Wochen alt sein, und Zurückgenommenes darf auch dann nicht mehr ankommen, wenn sein Inhalt hier schon liegt.
/// </summary>
internal sealed class SyncRunner(
    Db db, FeedClient client, SourceService sources, SyncPlanner planner, SyncObjects objects, ExchangeInstance instance, LibraryTrees trees, FolderService folders, FileService files, TransferService transfer, ContentIntake intake,
    RevisionWriter writer, IContentStore contents, ISecretProtector secrets, IAccessFactory accounts, ISettings settings, WorkAttempts attempts, IAuditLog audit, IEventLog log, IEventHub events, ExchangeTimes times, Clock clock, ILogger<SyncRunner> logger)
{
    /// <summary>Alleinrecht je Quelle: Auf allen Knoten zusammen läuft nur ein Abgleich mit ihr.</summary>
    public static string LeaseOf(string sourceId) => $"exchange.source:{sourceId}";

    public async Task RunAsync(string runId, ILease lease, CancellationToken ct)
    {
        var (run, source) = await db.ReadAsync(async r =>
        {
            var found = await RunRow.LoadAsync(r, runId);
            return (found, await SourceRow.LoadAsync(r, found.SourceId));
        }, ct);
        if (!run.IsOpen) return;
        using var session = await client.OpenAsync(new FeedAddress(source.Url, "", source.Certificate) with { Key = Key(source) }, ct);
        try
        {
            if (run.Cancel)
            {
                await FinishAsync(run, source, SyncRunState.Canceled, null, lease, ct);
                return;
            }
            var planning = run.RunState == SyncRunState.Planning;
            if (planning) await RecordStartAsync(run, source, ct);
            var (offer, planned) = await attempts.RunAsync($"exchange.sync.prepare:{run.Id}", async () =>
            {
                var found = await OfferAsync(session, source, ct);
                source = source with { Remote = SetzereiJson.Write(found.Manifest.Source), RemoteId = found.Manifest.Source.Instance };
                return (found, planning && await planner.PlanAsync(run, source, found.Manifest, await instance.IdAsync(ct), lease, ct));
            }, ct);
            if (planning)
            {
                if (!planned)
                {
                    await FinishAsync(run, source, SyncRunState.Canceled, null, lease, ct);
                    return;
                }
                Announce(source.Id, run.Id, "planned");
                run = await db.ReadAsync(r => RunRow.LoadAsync(r, runId), ct);
            }
            if (run.RunState != SyncRunState.Running) return;
            var canceled = !await ExecuteAsync(run, source, offer, session, lease, ct);
            await FinishAsync(run, source, canceled ? SyncRunState.Canceled : null, null, lease, ct);
        }
        catch (ApiException ex) when (!ct.IsCancellationRequested)
        {
            await FinishAsync(run, source, SyncRunState.Failed, ex.ToInfo(), lease, ct);
        }
        catch (Exception ex) when (ExchangeWorker.IsUnexpected(ex, db, ct))
        {
            logger.LogError(ex, "Abgleich mit {Name} ist gescheitert.", source.Name);
            await FinishAsync(run, source, SyncRunState.Failed, CommonErrors.Internal.Error().ToInfo(), lease, ct);
        }
    }

    /// <summary>Verloren gegangener Hauptschlüssel ist ein eigener Fehler des Laufs, nicht des Arbeiters.</summary>
    private string Key(SourceRow source) => secrets.Unprotect(SourceService.Purpose, source.Secret);

    /// <summary>Beendet einen Lauf, der nicht einmal beginnen konnte.</summary>
    public async Task FailAsync(string runId, ApiException error, ILease lease, CancellationToken ct)
    {
        var (run, source) = await db.ReadAsync(async r =>
        {
            var found = await RunRow.LoadAsync(r, runId);
            return (found, await SourceRow.LoadAsync(r, found.SourceId));
        }, ct);
        await FinishAsync(run, source, SyncRunState.Failed, error.ToInfo(), lease, ct);
    }

    /// <summary>Fragt die Quelle, was sie jetzt anbietet.</summary>
    private async Task<Offer> OfferAsync(FeedClient.FeedSession session, SourceRow source, CancellationToken ct)
    {
        var manifest = await PatientlyAsync(() => session.ManifestAsync(ct), ct);
        await sources.RequireOtherAsync(manifest.Source, source, ct);
        await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE exchange_sources SET remote = @remote, remote_id = @instance, last_check_at = @now, last_error = NULL WHERE id = @Id", new { source.Id, remote = SetzereiJson.Write(manifest.Source), instance = manifest.Source.Instance, now = clock.UnixMs }), ct);
        return new Offer(manifest, clock.Time.GetTimestamp());
    }

    /// <summary><c>false</c>, wenn jemand den Lauf angehalten hat.</summary>
    private async Task<bool> ExecuteAsync(RunRow run, SourceRow source, Offer offer, FeedClient.FeedSession session, ILease lease, CancellationToken ct)
    {
        var access = accounts.System(source.Name);
        var places = new Dictionary<string, string>(StringComparer.Ordinal);
        await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE exchange_runs SET started_at = COALESCE(started_at, @now) WHERE id = @Id", new { run.Id, now = clock.UnixMs }), ct);
        var told = clock.Time.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (cancel, item) = await db.ReadAsync(async r => (await r.ScalarAsync<bool>("SELECT cancel FROM exchange_runs WHERE id = @Id", new { run.Id }),
                await r.FirstAsync<RunItemRow>("SELECT * FROM exchange_run_items WHERE run_id = @Id AND state = 'pending' ORDER BY position LIMIT 1", new { run.Id })), ct);
            if (cancel) return false;
            if (item is null) return true;
            if (clock.Time.GetElapsedTime(offer.At) > times.Offer) offer = await OfferAsync(session, source, ct);
            try
            {
                if (item.ItemDecision != SyncDecision.Keep) offer.Require(item);
                await attempts.RunAsync($"exchange.sync.item:{item.Id}", () => item switch
                {
                    { ItemDecision: SyncDecision.Keep } => KeepAsync(run, source, item, lease, ct),
                    { ItemAction: SyncAction.Withdrawn } => RetireAsync(run, source, item, access, lease, ct),
                    { ItemKind: ExchangeKind.Folder } => FolderAsync(run, source, item, access, lease, ct),
                    { ItemKind: ExchangeKind.File } => FileAsync(run, source, item, access, places, session, lease, ct),
                    _ => ObjectAsync(run, source, item, access, places, lease, ct),
                }, ct);
            }
            catch (ApiException ex) when (IsSourceTrouble(ex))
            {
                throw;
            }
            catch (ApiException ex)
            {
                await MarkAsync(run, item, ex.Code == ExchangeErrors.Unmapped.Code ? SyncItemState.Waiting : SyncItemState.Failed, ex.ToInfo(), lease, ct);
            }
            catch (Exception ex) when (ExchangeWorker.IsUnexpected(ex, db, ct))
            {
                logger.LogError(ex, "Abgleich mit {Source}: {Path} ist gescheitert.", source.Name, item.Path);
                await MarkAsync(run, item, SyncItemState.Failed, CommonErrors.Internal.Error().ToInfo(), lease, ct);
            }
            if (clock.Time.GetElapsedTime(told) > TimeSpan.FromMilliseconds(700))
            {
                told = clock.Time.GetTimestamp();
                Announce(source.Id, run.Id, "progress");
            }
        }
    }

    /// <summary>Fehler, nach denen es mit dem nächsten Gegenstand auch nicht besser würde.</summary>
    private static bool IsSourceTrouble(ApiException ex) =>
        ex.Code == ExchangeErrors.Unreachable.Code || ex.Code == ExchangeErrors.Certificate.Code || ex.Code == ExchangeErrors.KeyRejected.Code || ex.Code == ExchangeErrors.NotSetzerei.Code || ex.Code == ExchangeErrors.SourceFailed.Code;

    private async Task<T> PatientlyAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                return await action();
            }
            catch (ApiException ex) when (i < times.Retries.Count && (ex.Code == ExchangeErrors.Unreachable.Code || ex.Code == ExchangeErrors.Damaged.Code || ex.Code == ExchangeErrors.SourceFailed.Code))
            {
                await Task.Delay(times.Retries[i], clock.Time, ct);
            }
        }
    }

    // ---- Ordner ----

    private Task FolderAsync(RunRow run, SourceRow source, RunItemRow item, IAccess access, ILease lease, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await lease.AssertHeldAsync(tx);
        var data = item.Content;
        var remote = data.Folder!;
        var known = await KnownAsync(tx, source, item);
        var tree = await trees.FreshAsync(tx);
        if (tree.Find(item.LocalId) is not { } here || $"{here.ParentId}|{here.Name}" != data.Seen) throw ExchangeErrors.ChangedMeanwhile.With(("name", item.Name));
        var parent = await EnsureAsync(tx, source, access, data.Way);
        if (here.ParentId != parent && known.RemoteParent != remote.ParentId) await transfer.MoveFolderAsync(tx, access, here.Id, parent);
        if ((await trees.FreshAsync(tx)).Find(here.Id)!.Name != remote.Name) await folders.UpdateAsync(tx, access, here.Id, new FolderInput { Name = remote.Name });
        (known.RemoteName, known.RemoteParent) = (remote.Name, remote.ParentId);
        await known.SaveAsync(tx, clock.UnixMs);
        await DoneAsync(tx, run, item, here.Id);
    }, ct);

    /// <summary>
    /// Ordner hier zu einem Weg der Quelle; fehlende entstehen. Ein Ordner, den es hier schon gab, wird mitbenutzt, aber nicht gesperrt: In ihm
    /// liegen auch eigene Dateien.
    /// </summary>
    private async Task<string?> EnsureAsync(DbTx tx, SourceRow source, IAccess access, IReadOnlyList<FeedFolder> way)
    {
        var at = source.Plan.TargetFolderId;
        var tree = await trees.FreshAsync(tx);
        if (at is not null && tree.Find(at) is null) throw ExchangeErrors.ChangedMeanwhile.With(("name", source.Name));
        foreach (var folder in way)
        {
            var known = await tx.FirstAsync<KnownRow>("SELECT * FROM exchange_items WHERE source_id = @Id AND kind = 'folder' AND remote_id = @remote", new { source.Id, remote = folder.Id });
            if (known?.LocalId is { } mapped && tree.Find(mapped) is not null)
            {
                at = mapped; // Umbenanntes und Verschobenes hat seinen eigenen Eintrag im Lauf
            }
            else if (tree.Child(at, folder.Name) is { } child)
            {
                at = child.Id;
                await Row(at, free: true).SaveAsync(tx, clock.UnixMs);
            }
            else
            {
                var validation = new Validation();
                var name = LibraryNames.Check(validation, "name", folder.Name);
                validation.ThrowIfInvalid();
                tree = await trees.BeginAsync(tx);
                if (await LibraryNames.IsTakenAsync(tx, at, name)) throw CommonErrors.NameTaken.ForField("path"); // eine Datei heißt schon so
                at = await folders.InsertAsync(tx, access, tree, at, name, folder.Description);
                await Row(at, free: folder.Passage).SaveAsync(tx, clock.UnixMs);
                tree = await trees.FreshAsync(tx);
            }

            KnownRow Row(string id, bool free) => new() { SourceId = source.Id, Kind = "folder", RemoteId = folder.Id, RemoteName = folder.Name, RemoteParent = folder.ParentId, LocalId = id, Passage = free };
        }
        return at;
    }

    // ---- Dateien ----

    private async Task FileAsync(RunRow run, SourceRow source, RunItemRow item, IAccess access, Dictionary<string, string> places, FeedClient.FeedSession session, ILease lease, CancellationToken ct)
    {
        var data = item.Content;
        var remote = data.File!;
        var revision = remote.Revision;
        var fresh = data.Changes.Contains(SyncAction.Add) || data.Changes.Contains(SyncAction.Update);
        var needsPlace = data.Changes.Contains(SyncAction.Add) || data.Changes.Contains(SyncAction.Move);
        IntakeContent? content = null;
        var folderId = source.Plan.TargetFolderId;
        if (needsPlace && data.Way.Count > 0)
        {
            var leaf = data.Way[^1].Id;
            if (!places.TryGetValue(leaf, out var place)) places[leaf] = place = (await db.WriteAsync(async tx => { await lease.AssertHeldAsync(tx); return await EnsureAsync(tx, source, access, data.Way); }, ct))!;
            folderId = place;
        }
        else if (!needsPlace && item.LocalId is not null) folderId = await db.ReadAsync(r => r.FirstAsync<string>("SELECT folder_id FROM library_files WHERE id = @LocalId", new { item.LocalId }), ct);
        if (fresh)
        {
            var max = intake.MaxBytes(await settings.GetAsync<LibrarySettings>(ct));
            if (revision.Size > max) throw LibraryErrors.FileTooLarge.With(("name", item.Name), ("max", max / 1048576));
            var bytes = await contents.GetAsync(revision.Sha256, ct) ?? await PatientlyAsync(() => session.ContentAsync(revision, ct), ct);
            content = await intake.PrepareAsync(remote.Name, bytes, folderId, ct);
        }
        try
        {
            await db.WriteAsync(async tx =>
            {
                await lease.AssertHeldAsync(tx);
                var known = await KnownAsync(tx, source, item);
                if (needsPlace) await folders.EnsureAsync(tx, access, folderId, []);
                FileRow? file = null;
                if (item.LocalId is not null && item.ItemConflict != SyncConflict.DeletedHere && item.ItemDecision != SyncDecision.Rename)
                {
                    await tx.ExecuteAsync("UPDATE library_files SET version = version WHERE id = @LocalId", new { item.LocalId });
                    file = await tx.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @LocalId AND trash_id IS NULL", new { item.LocalId });
                    if (file is null || file.LatestId != data.Seen) throw ExchangeErrors.ChangedMeanwhile.With(("name", item.Name));
                }
                var validation = new Validation();
                var name = LibraryNames.Check(validation, "name", remote.Name);
                validation.ThrowIfInvalid();
                RevisionRow current;
                if (file is null)
                {
                    if (item.ItemDecision == SyncDecision.Rename) name = await LibraryNames.FreeAsync(name, true, n => LibraryNames.IsTakenAsync(tx, folderId, n));
                    else if (await LibraryNames.IsTakenAsync(tx, folderId, name)) throw ExchangeErrors.ChangedMeanwhile.With(("name", item.Name));
                    (file, current) = await writer.CreateAsync(tx, access, folderId, name, content!, RevisionOrigin.Synced, revision.Comment, revision.Number, RevisionNumber.Parse(revision.Number));
                    await files.RecordAsync(tx, access, "file.created", file, "created", new { revision = current.Number, comment = revision.Comment, path = await files.PathAsync(tx, file) });
                }
                else
                {
                    if (needsPlace && file.FolderId != folderId && known.RemoteParent != remote.FolderId)
                    {
                        await transfer.MoveFileAsync(tx, access, file.Id, folderId);
                        file = await FileService.LockAsync(tx, file.Id);
                    }
                    if (needsPlace && file.Name != name && known.RemoteName != remote.Name) await files.UpdateAsync(tx, access, file.Id, new FileInput { Name = name });
                    file = await FileService.LockAsync(tx, file.Id);
                    var revised = content is null ? null : await files.ReviseAsync(tx, access, file, content, RevisionOrigin.Synced, revision.Comment, revision.Number, RevisionNumber.Parse(revision.Number));
                    current = revised ?? await FileService.LatestAsync(tx, file);
                }
                if (data.Changes.Any(c => c is SyncAction.Add or SyncAction.Properties)) await files.UpdateAsync(tx, access, file.Id, new FileInput { Description = remote.Description, Tags = new Optional<IReadOnlyList<string>>(remote.Tags, true) });
                if (remote.Retired != file.Retired && (data.Changes.Contains(SyncAction.Retire) || data.Changes.Contains(SyncAction.Restore))) await files.UpdateAsync(tx, access, file.Id, new FileInput { Retired = remote.Retired });
                if (fresh || data.Changes.Contains(SyncAction.Link)) await OriginAsync(tx, run, source, current.Id, revision);
                (known.RemoteName, known.RemoteParent, known.RemoteRetired, known.LocalId, known.LocalHash) = (remote.Name, remote.FolderId, remote.Retired, file.Id, SyncPlanner.PropertiesOf(remote));
                if (fresh || data.Changes.Contains(SyncAction.Link)) (known.RemoteRevision, known.RemoteNumber, known.RemoteHash, known.RemoteAt, known.LocalRevisionId, known.Ignored) = (revision.Id, revision.Number, revision.Sha256, revision.PublishedAt, current.Id, null);
                (known.WithdrawnAt, known.Ignored) = (null, known.Ignored?.StartsWith(KnownRow.KeptWithdrawn, StringComparison.Ordinal) == true ? null : known.Ignored);
                await known.SaveAsync(tx, clock.UnixMs);
                await DoneAsync(tx, run, item, file.Id);
            }, ct);
        }
        catch (ApiException ex) when (ex.Code == CommonErrors.NotFound.Code)
        {
            // Der Zielordner verschwand zwischendurch; der nächste Gegenstand legt ihn neu an.
            places.Clear();
            throw ExchangeErrors.ChangedMeanwhile.With(("name", item.Name));
        }
    }

    /// <summary>Legt still, was die Quelle nicht mehr freigibt. Die Fassungen bleiben; gibt die Quelle wieder etwas frei, geht die Datei wieder in Betrieb.</summary>
    private Task RetireAsync(RunRow run, SourceRow source, RunItemRow item, IAccess access, ILease lease, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await lease.AssertHeldAsync(tx);
        var data = item.Content;
        var known = await KnownAsync(tx, source, item);
        await tx.ExecuteAsync("UPDATE library_files SET version = version WHERE id = @LocalId", new { item.LocalId });
        var file = await tx.FirstAsync<FileRow>("SELECT * FROM library_files WHERE id = @LocalId AND trash_id IS NULL", new { item.LocalId });
        if (file is null || file.LatestId != data.Seen) throw ExchangeErrors.ChangedMeanwhile.With(("name", item.Name));
        if (!file.Retired) await files.UpdateAsync(tx, access, file.Id, new FileInput { Retired = true, Comment = data.Withdrawal?.Reason is { Length: > 1000 } text ? text[..1000] : data.Withdrawal?.Reason });
        (known.RemoteRetired, known.WithdrawnAt) = (true, data.Withdrawal?.At ?? known.WithdrawnAt ?? clock.Now);
        await known.SaveAsync(tx, clock.UnixMs);
        await DoneAsync(tx, run, item, file.Id);
    }, ct);

    /// <summary>Hält fest, woher eine Fassung stammt, wer sie dort freigegeben hat und über welche Server sie kam.</summary>
    private async Task OriginAsync(DbTx tx, RunRow run, SourceRow source, string revisionId, FeedRevision revision)
    {
        await tx.ExecuteAsync("DELETE FROM exchange_origins WHERE revision_id = @revisionId", new { revisionId });
        await tx.ExecuteAsync(
            """
            INSERT INTO exchange_origins (revision_id, kind, source_id, source_name, instance, number, author, authored_at, publisher, published_at, approvals, fetched_at, run_id, via)
            VALUES (@revisionId, 'sync', @sourceId, @sourceName, @instance, @Number, @Author, @AuthoredAt, @Publisher, @PublishedAt, @approvals, @now, @runId, @via)
            """,
            new
            {
                revisionId, sourceId = source.Id, sourceName = SetzereiJson.Read<FeedHello>(source.Remote)?.Name ?? source.Name, instance = source.RemoteId, revision.Number, revision.Author, revision.AuthoredAt, revision.Publisher, revision.PublishedAt,
                approvals = SetzereiJson.Write(revision.Approvals), now = clock.UnixMs, runId = run.Id, via = SetzereiJson.Write(revision.Via),
            });
    }

    // ---- Web-Anwendungen, Automatiken, Variablen, Verbindungen ----

    private async Task ObjectAsync(RunRow run, SourceRow source, RunItemRow item, IAccess access, Dictionary<string, string> places, ILease lease, CancellationToken ct)
    {
        var data = item.Content;
        var remote = data.Object!;
        var resolved = await db.ReadAsync(r => SyncMaps.ResolveAsync(r, source.Id), ct);
        var missing = item.ItemAction == SyncAction.Link ? [] : remote.Uses.Where(u => !resolved.ContainsKey((u.Kind, u.Id))).ToList();
        if (missing.Count > 0) throw ExchangeErrors.Unmapped.With(("count", missing.Count), ("names", string.Join(", ", missing.Take(5).Select(m => m.Name))));
        var paths = await db.ReadAsync(async r =>
        {
            var tree = await trees.GetAsync(r);
            var ids = remote.Uses.Where(u => u.Kind == ExchangeReferenceKind.File).Select(u => resolved.GetValueOrDefault((u.Kind, u.Id))).OfType<string>().ToList();
            return (await r.QueryAsync<FileRow>("SELECT * FROM library_files WHERE id {IN ids}", new { ids = JsonList.Of(ids) })).ToDictionary(f => f.Id, f => tree.PathOf(f.FolderId, f.Name));
        }, ct);
        var replace = item.ItemConflict != SyncConflict.DeletedHere ? item.LocalId : null;
        // In derselben Transaktion wie die Änderung: Ein Lauf, der dazwischen abbricht, legte den Gegenstand sonst ein zweites Mal an.
        await objects.ApplyAsync(access, remote, replace, data.Seen, resolved, paths, async (tx, id, hash) =>
        {
            await lease.AssertHeldAsync(tx);
            await new KnownRow { SourceId = source.Id, Kind = item.Kind, RemoteId = remote.Id, RemoteName = remote.Name, RemoteHash = remote.Hash, LocalId = id, LocalHash = hash }.SaveAsync(tx, clock.UnixMs);
            await DoneAsync(tx, run, item, id);
        }, ct);
    }

    // ---- Buchführung ----

    private static async Task<KnownRow> KnownAsync(DbTx tx, SourceRow source, RunItemRow item) =>
        await tx.FirstAsync<KnownRow>("SELECT * FROM exchange_items WHERE source_id = @sourceId AND kind = @Kind AND remote_id = @RemoteId", new { sourceId = source.Id, item.Kind, item.RemoteId })
        ?? new KnownRow { SourceId = source.Id, Kind = item.Kind, RemoteId = item.RemoteId, RemoteName = item.Name };

    /// <summary>Behält den Stand hier und fragt für diese Fassung der Quelle nicht noch einmal.</summary>
    private Task KeepAsync(RunRow run, SourceRow source, RunItemRow item, ILease lease, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await lease.AssertHeldAsync(tx);
        var known = await KnownAsync(tx, source, item);
        known.Ignored = item.ItemConflict == SyncConflict.Withdrawn ? KnownRow.KeptWithdrawn + known.RemoteRevision : item.Content.File?.Revision.Id ?? item.Content.Object?.Hash;
        if (item.ItemConflict == SyncConflict.DeletedHere) known.LocalId = null;
        await known.SaveAsync(tx, clock.UnixMs);
        await tx.ExecuteOneAsync("UPDATE exchange_run_items SET state = 'kept', finished_at = @now WHERE id = @Id", new { item.Id, now = clock.UnixMs });
        await tx.ExecuteAsync("UPDATE exchange_runs SET done = done + 1 WHERE id = @Id", new { run.Id });
    }, ct);

    private async Task DoneAsync(DbTx tx, RunRow run, RunItemRow item, string localId)
    {
        await tx.ExecuteOneAsync("UPDATE exchange_run_items SET state = 'done', local_id = @localId, error = NULL, finished_at = @now WHERE id = @Id", new { item.Id, localId, now = clock.UnixMs });
        await tx.ExecuteAsync("UPDATE exchange_runs SET done = done + 1 WHERE id = @Id", new { run.Id });
    }

    private Task MarkAsync(RunRow run, RunItemRow item, SyncItemState state, ErrorInfo error, ILease lease, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await lease.AssertHeldAsync(tx);
        await tx.ExecuteOneAsync("UPDATE exchange_run_items SET state = @state, error = @error, finished_at = @now WHERE id = @Id", new { item.Id, state = EnumText.Of(state), error = SetzereiJson.Write(error), now = clock.UnixMs });
        await tx.ExecuteAsync($"UPDATE exchange_runs SET {(state == SyncItemState.Waiting ? "waiting = waiting" : "failed = failed")} + 1 WHERE id = @Id", new { run.Id });
    }, ct);

    private Task RecordStartAsync(RunRow run, SourceRow source, CancellationToken ct) =>
        audit.WriteAsync(ActorOf(run), new AuditEntry("exchange", "sync.started") { Target = new AuditTarget("source", source.Id, source.Name), Details = new { occasion = run.Occasion } }, ct);

    private static Actor ActorOf(RunRow run)
    {
        var by = PrincipalRef.FromColumn(run.StartedBy);
        return by is null or { Kind: ActorKind.System } ? Actor.System() : new Actor(by.Kind == ActorKind.User ? by.Id : null, by.Name, by.Kind, null, by.Kind == ActorKind.ApiClient ? by.Id : null);
    }

    private async Task FinishAsync(RunRow run, SourceRow source, SyncRunState? forced, ErrorInfo? error, ILease lease, CancellationToken ct)
    {
        var key = $"exchange.sync:{source.Id}";
        await db.WriteAsync(async tx =>
        {
            await lease.AssertHeldAsync(tx);
            var now = await RunRow.LoadAsync(tx, run.Id);
            if (!now.IsOpen) return;
            var state = forced ?? (now.Failed + now.Waiting > 0 ? SyncRunState.Partial : SyncRunState.Done);
            await tx.ExecuteOneAsync("UPDATE exchange_runs SET state = @state, is_open = 0, error = @error, finished_at = @at WHERE id = @Id", new { run.Id, state = EnumText.Of(state), error = error is null ? null : SetzereiJson.Write(error), at = clock.UnixMs });
            if (error is not null) await tx.ExecuteAsync("UPDATE exchange_sources SET last_error = @error, last_check_at = @at WHERE id = @Id", new { source.Id, error = SetzereiJson.Write(error), at = clock.UnixMs });
            await audit.AppendAsync(tx, ActorOf(run), new AuditEntry("exchange", "sync.finished")
            {
                Target = new AuditTarget("source", source.Id, source.Name), Success = state is SyncRunState.Done or SyncRunState.Partial or SyncRunState.Canceled,
                Details = new { state = EnumText.Of(state), done = now.Done, failed = now.Failed, waiting = now.Waiting, gone = now.Gone, error = error?.Code },
            });
            var args = new Dictionary<string, object?> { ["name"] = source.Name, ["done"] = now.Done, ["failed"] = now.Failed, ["waiting"] = now.Waiting };
            if (state == SyncRunState.Failed) await log.AppendAsync(tx, new OperationalEvent("exchange", "sync.failed", EventSeverity.Error) { Error = error, Args = args, ConditionKey = key });
            else if (state == SyncRunState.Partial && now.Failed > 0) await log.AppendAsync(tx, new OperationalEvent("exchange", "sync.incomplete", EventSeverity.Warning) { Args = args, ConditionKey = key });
            else if (state is SyncRunState.Done or SyncRunState.Partial) await log.AppendAsync(tx, new OperationalEvent("exchange", "sync.done", EventSeverity.Info) { Args = args, ConditionKey = key, Resolved = true });
            events.PublishAfter(tx, ExchangeTopics.Sync, new { type = "run", id = run.Id, source = source.Id, change = "finished" });
        }, ct);
    }

    private void Announce(string sourceId, string runId, string change) => events.Publish(ExchangeTopics.Sync, new { type = "run", id = runId, source = sourceId, change });

    /// <summary>Was die Quelle zu einem Zeitpunkt anbietet.</summary>
    private sealed class Offer(FeedManifest manifest, long at)
    {
        private readonly Dictionary<string, FeedFile> _files = manifest.Files.DistinctBy(f => f.Id).ToDictionary(f => f.Id, StringComparer.Ordinal);
        private readonly Dictionary<(ExchangeKind, string), string> _objects = manifest.Objects.DistinctBy(o => (o.Kind, o.Id)).ToDictionary(o => (o.Kind, o.Id), o => o.Hash);

        public FeedManifest Manifest => manifest;

        public long At => at;

        /// <summary>Wirft, wenn die Quelle den geplanten Stand nicht mehr anbietet.</summary>
        public void Require(RunItemRow item)
        {
            var data = item.Content;
            if (data.Withdrawal is not null && _files.ContainsKey(item.RemoteId)) throw ExchangeErrors.Superseded.With(("name", item.Name));
            if (data.File is { } file)
            {
                var now = _files.GetValueOrDefault(item.RemoteId) ?? throw ExchangeErrors.Withdrawn.With(("name", item.Name));
                if (now.Revision.Id != file.Revision.Id || now.Retired != file.Retired) throw ExchangeErrors.Superseded.With(("name", item.Name));
            }
            if (data.Object is { } planned && (_objects.GetValueOrDefault((planned.Kind, planned.Id)) ?? throw ExchangeErrors.Withdrawn.With(("name", item.Name))) != planned.Hash) throw ExchangeErrors.Superseded.With(("name", item.Name));
        }
    }
}
