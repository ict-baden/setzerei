// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Exchange;

/// <summary>
/// Vergleicht das Verzeichnis einer Quelle mit dem Stand hier. Ergebnis sind nur die Gegenstände, an denen etwas geschieht oder zu entscheiden
/// ist, in der Reihenfolge der Übernahme: Ordner, Bilder und Daten, Vorlagen, dann was auf sie verweist.
/// </summary>
internal sealed class SyncPlanner(Db db, LibraryTrees trees, ContentIntake intake, ISettings settings, IEventLog log, Clock clock)
{
    /// <summary>Vergleicht und legt die Gegenstände des Laufs ab; <c>false</c>, wenn ihn inzwischen jemand angehalten hat.</summary>
    public async Task<bool> PlanAsync(RunRow run, SourceRow source, FeedManifest manifest, string instance, ILease lease, CancellationToken ct)
    {
        var plan = source.Plan;
        // Zuerst die Verweise: Erst danach steht fest, was sich zuordnen lässt.
        await db.WriteAsync(async tx =>
        {
            await lease.AssertHeldAsync(tx);
            await SyncMaps.LearnAsync(tx, source.Id, [.. manifest.Objects.Where(o => plan.Parts.Has(o.Kind) && o.Kind != ExchangeKind.Connection).SelectMany(o => o.Uses)
                .Where(u => u.Kind != ExchangeReferenceKind.Connection || !plan.Parts.Connections)]);
        }, ct);
        var draft = await db.SnapshotAsync(r => CompareAsync(r, source, plan, manifest, instance), ct);
        var auto = EnumText.Parse<SyncOccasion>(run.Occasion) == SyncOccasion.Schedule;
        if (auto && plan.OnConflict == ConflictPolicy.Take)
        {
            foreach (var item in draft.Items.Where(i => i.ItemConflict is SyncConflict.LocalChanges or SyncConflict.NameTaken)) (item.Decision, item.State) = (EnumText.Of(SyncDecision.Take), EnumText.Of(SyncItemState.Pending));
        }
        // Was die Ablage nicht annimmt, braucht niemand erst zu holen.
        var max = intake.MaxBytes(await settings.GetAsync<LibrarySettings>(ct));
        foreach (var item in draft.Items.Where(i => i.ItemKind == ExchangeKind.File && i.Size > max && i.Content.Changes.Any(c => c is SyncAction.Add or SyncAction.Update)))
        {
            item.Error = SetzereiJson.Write(LibraryErrors.FileTooLarge.With(("name", item.Name), ("max", max / 1048576)).ToInfo());
            if (item.State == EnumText.Of(SyncItemState.Pending)) item.State = EnumText.Of(SyncItemState.Failed);
        }
        return await db.WriteAsync(async tx =>
        {
            await lease.AssertHeldAsync(tx);
            // Sperrt die Zeile: Ein Anhalten kommt davor oder trifft auf den neuen Zustand.
            await tx.ExecuteOneAsync("UPDATE exchange_runs SET cancel = cancel WHERE id = @Id", new { run.Id });
            if (await tx.ScalarAsync<bool>("SELECT cancel FROM exchange_runs WHERE id = @Id", new { run.Id })) return false;
            await tx.ExecuteAsync("DELETE FROM exchange_run_items WHERE run_id = @Id", new { run.Id });
            for (var i = 0; i < draft.Items.Count; i++)
            {
                var item = draft.Items[i];
                await tx.ExecuteAsync(
                    """
                    INSERT INTO exchange_run_items (id, run_id, position, kind, remote_id, name, path, action, conflict, decision, state, remote_number, local_number, local_id, size, data, error)
                    VALUES (@id, @runId, @position, @Kind, @RemoteId, @Name, @Path, @Action, @Conflict, @Decision, @State, @RemoteNumber, @LocalNumber, @LocalId, @Size, @Data, @Error)
                    """, new { id = Ids.New(), runId = run.Id, position = i, item.Kind, item.RemoteId, item.Name, item.Path, item.Action, item.Conflict, item.Decision, item.State, item.RemoteNumber, item.LocalNumber, item.LocalId, item.Size, item.Data, item.Error });
            }
            var gone = draft.Items.Where(i => i.ItemAction == SyncAction.Gone).ToList();
            var now = clock.UnixMs;
            foreach (var item in gone) await tx.ExecuteAsync("UPDATE exchange_items SET gone_at = COALESCE(gone_at, @now) WHERE source_id = @sourceId AND kind = @Kind AND remote_id = @RemoteId", new { sourceId = source.Id, item.Kind, item.RemoteId, now });
            foreach (var chunk in draft.Returned.Chunk(500)) await tx.ExecuteAsync("UPDATE exchange_items SET gone_at = NULL WHERE source_id = @sourceId AND remote_id {IN ids}", new { sourceId = source.Id, ids = JsonList.Of(chunk) });
            await WithdrawAsync(tx, source, draft, now);
            await tx.ExecuteOneAsync("UPDATE exchange_runs SET state = @state, planned_at = @now, total = @total, gone = @gone, unchanged = @Unchanged, waiting = @waiting, failed = @failed, bytes = @bytes WHERE id = @Id",
                new
                {
                    run.Id, state = auto ? "running" : "ready", now, total = draft.Items.Count - gone.Count, gone = gone.Count, draft.Unchanged, waiting = draft.Items.Count(i => i.State == EnumText.Of(SyncItemState.Waiting)), failed = draft.Items.Count(i => i.State == EnumText.Of(SyncItemState.Failed)),
                    bytes = draft.Items.Where(i => i.ItemKind == ExchangeKind.File && i.Error is null && i.Content.Changes.Any(c => c is SyncAction.Add or SyncAction.Update)).Sum(i => i.Size),
                });
            return true;
        }, ct);
    }

    /// <summary>
    /// Vermerkt zurückgenommene Freigaben und meldet neue einmal im Betrieb: Nach einem Zeitplan sieht sonst niemand, dass hier noch gedruckt wird,
    /// was die Quelle gesperrt hat.
    /// </summary>
    private async Task WithdrawAsync(DbTx tx, SourceRow source, Draft draft, long now)
    {
        foreach (var (row, withdrawal, _) in draft.Withdrawn)
            await tx.ExecuteAsync("UPDATE exchange_items SET withdrawn_at = @at, gone_at = NULL WHERE source_id = @SourceId AND kind = 'file' AND remote_id = @RemoteId", new { row.SourceId, row.RemoteId, at = withdrawal.At?.ToUnixTimeMilliseconds() ?? now });
        // Wieder angeboten und hier nichts zu tun. Sonst bleibt der Vermerk, bis die Übernahme die Datei wieder in Betrieb nimmt.
        foreach (var (row, retired) in draft.Offered)
        {
            await tx.ExecuteAsync("UPDATE exchange_items SET withdrawn_at = NULL, remote_retired = @retired, ignored = @ignored WHERE source_id = @SourceId AND kind = 'file' AND remote_id = @RemoteId",
                new { row.SourceId, row.RemoteId, retired = retired ? 1 : 0, ignored = row.Ignored?.StartsWith(KnownRow.KeptWithdrawn, StringComparison.Ordinal) == true ? null : row.Ignored });
        }
        var fresh = draft.Withdrawn.Where(w => w.Row.WithdrawnAt is null).Select(w => w.Path).ToList();
        if (fresh.Count == 0) return;
        await log.AppendAsync(tx, new OperationalEvent("exchange", "sync.withdrawn", EventSeverity.Warning)
        {
            Args = new Dictionary<string, object?> { ["name"] = source.Name, ["count"] = fresh.Count, ["files"] = string.Join(", ", fresh.Take(5)) + (fresh.Count > 5 ? " …" : "") },
        });
    }

    private async Task<Draft> CompareAsync(DbRead r, SourceRow source, SyncDefinition plan, FeedManifest manifest, string instance)
    {
        var tree = await trees.GetAsync(r);
        var known = (await r.QueryAsync<KnownRow>("SELECT * FROM exchange_items WHERE source_id = @Id", new { source.Id })).ToDictionary(k => (k.Kind, k.RemoteId));
        if (plan.TargetFolderId is not null && tree.Find(plan.TargetFolderId) is null) throw ExchangeErrors.ChangedMeanwhile.With(("name", source.Name));
        var scope = new Scope(plan, manifest, tree, known);
        var result = new Draft();
        Folders(result, scope, known);
        await FilesAsync(r, result, source, scope, known, manifest, plan, instance);
        await ObjectsAsync(r, result, source, known, manifest, plan);
        return result;
    }

    /// <summary>Nur Umbenanntes und Verschobenes; neue Ordner entstehen mit der ersten Datei darin.</summary>
    private static void Folders(Draft draft, Scope scope, Dictionary<(string, string), KnownRow> known)
    {
        foreach (var folder in scope.Folders)
        {
            if (known.GetValueOrDefault(("folder", folder.Id)) is not { LocalId: { } id } old || scope.Tree.Find(id) is not { } here) continue;
            if (old.RemoteName == folder.Name && old.RemoteParent == folder.ParentId) continue;
            draft.Add(new RunItemRow { Kind = "folder", RemoteId = folder.Id, Name = folder.Name, Path = scope.PathOf(folder.Id), LocalId = id, LocalNumber = scope.Tree.PathOf(id) }, SyncAction.Move, null,
                new SyncItemData { Changes = [SyncAction.Move], Folder = folder, Way = scope.WayTo(folder.ParentId), Seen = $"{here.ParentId}|{here.Name}" });
        }
    }

    private static async Task FilesAsync(DbSession r, Draft draft, SourceRow source, Scope scope, Dictionary<(string, string), KnownRow> known, FeedManifest manifest, SyncDefinition plan, string instance)
    {
        var mine = known.Values.Where(k => k.Kind == "file").ToList();
        // Alle Dateien hier, die in Frage kommen: schon abgeglichene und solche, deren Name gebraucht wird.
        var locals = new Dictionary<string, LocalFile>(StringComparer.Ordinal);
        foreach (var chunk in mine.Select(k => k.LocalId).OfType<string>().Chunk(5000)) foreach (var f in await LocalAsync(r, "f.id {IN keys}", JsonList.Of(chunk))) locals[f.Id] = f;
        var wanted = scope.Files.Select(f => (File: f, FolderId: scope.LocalFolder(f.FolderId))).ToDictionary(f => f.File.Id);
        var byName = new Dictionary<(string?, string), LocalFile>();
        foreach (var chunk in wanted.Values.Where(w => w.FolderId.Found).Select(w => NameKey.Of(w.File.Name)).Distinct().Chunk(5000)) foreach (var f in await LocalAsync(r, "f.name_key {IN keys} AND f.trash_id IS NULL", JsonList.Of(chunk))) byName[(f.FolderId, NameKey.Of(f.Name))] = f;
        var owners = (await r.QueryAsync<KnownRow>("SELECT * FROM exchange_items WHERE kind = 'file' AND source_id <> @Id AND local_id IS NOT NULL", new { source.Id })).Select(k => k.LocalId!).ToHashSet(StringComparer.Ordinal);

        foreach (var file in scope.Files.OrderBy(f => f.Kind == LibraryFileKind.Template).ThenBy(f => scope.PathOf(f.FolderId, f.Name), StringComparer.OrdinalIgnoreCase))
        {
            // Was von hier stammt, kommt nicht zurück: Zwei Server, die voneinander holen, drehten sich sonst im Kreis.
            if (file.Revision.Via.Contains(instance)) continue;
            var old = known.GetValueOrDefault(("file", file.Id));
            var here = old?.LocalId is { } id ? locals.GetValueOrDefault(id) : null;
            var item = new RunItemRow { Kind = "file", RemoteId = file.Id, Name = file.Name, Path = scope.PathOf(file.FolderId, file.Name), RemoteNumber = file.Revision.Number, Size = file.Revision.Size };
            var data = new SyncItemData { File = file, Way = scope.WayTo(file.FolderId) };
            if (old?.LocalId is null)
            {
                if (old is not null && old.Ignored == file.Revision.Id) { draft.Unchanged++; continue; }
                var (folderId, found) = wanted[file.Id].FolderId;
                here = found ? byName.GetValueOrDefault((folderId, NameKey.Of(file.Name))) : null;
                if (here is null)
                {
                    draft.Add(item, SyncAction.Add, null, data with { Changes = file.Retired && plan.Retire ? [SyncAction.Add, SyncAction.Retire] : [SyncAction.Add] });
                    continue;
                }
                (item.LocalId, item.LocalNumber) = (here.Id, here.Number);
                var other = owners.Contains(here.Id) || mine.Any(k => k.LocalId == here.Id);
                if (other) draft.Add(item, SyncAction.Add, SyncConflict.OtherSource, data with { Changes = [SyncAction.Add], Seen = here.LatestId });
                else if (here.Sha256 == file.Revision.Sha256) draft.Add(item, SyncAction.Link, null, data with { Changes = [SyncAction.Link], Seen = here.LatestId });
                else draft.Add(item, SyncAction.Update, SyncConflict.NameTaken, data with { Changes = [SyncAction.Update], Seen = here.LatestId });
                continue;
            }
            if (here is null || here.TrashId is not null)
            {
                if (old.Ignored == file.Revision.Id) draft.Unchanged++;
                else draft.Add(item, SyncAction.Add, SyncConflict.DeletedHere, data with { Changes = [SyncAction.Add] });
                continue;
            }
            (item.LocalId, item.LocalNumber) = (here.Id, here.Number);
            var changes = new List<SyncAction>();
            SyncConflict? conflict = null;
            if (old.RemoteHash != file.Revision.Sha256 && old.Ignored != file.Revision.Id)
            {
                if (here.Sha256 == file.Revision.Sha256) changes.Add(SyncAction.Link);
                else
                {
                    changes.Add(SyncAction.Update);
                    // Eine Quelle, die nach einer Sicherung wieder Altes zeigt, soll hier nichts Neueres ablösen, ohne dass jemand es will.
                    conflict = old.IsNewerThan(file.Revision) ? SyncConflict.Older : here.LatestId != old.LocalRevisionId ? SyncConflict.LocalChanges : null;
                }
            }
            if (old.RemoteName != file.Name || old.RemoteParent != file.FolderId) changes.Add(SyncAction.Move);
            if (old.LocalHash != PropertiesOf(file)) changes.Add(SyncAction.Properties);
            // Was wegen einer zurückgenommenen Freigabe stillliegt, geht mit der neuen wieder in Betrieb, auch wenn sonst jeder Server selbst stilllegt.
            if ((plan.Retire || old.WithdrawnAt is not null && !file.Retired) && old.RemoteRetired != file.Retired && here.Retired != file.Retired) changes.Add(file.Retired ? SyncAction.Retire : SyncAction.Restore);
            if (changes.Count == 0)
            {
                draft.Unchanged++;
                if (old.WithdrawnAt is not null) draft.Offered.Add((old, file.Retired));
            }
            else draft.Add(item, changes[0], conflict, data with { Changes = changes, Seen = here.LatestId });
        }

        // Gelöscht oder nicht mehr gezeigt: melden, hier aber nichts anfassen. Was nur hier abgewählt wurde, zählt nicht.
        var withdrawn = manifest.Withdrawn.DistinctBy(w => w.Id).ToDictionary(w => w.Id, StringComparer.Ordinal);
        var offered = manifest.Files.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        draft.Returned.AddRange(mine.Where(k => k.GoneAt is not null && offered.Contains(k.RemoteId)).Select(k => k.RemoteId));
        foreach (var old in mine.Where(k => k.LocalId is not null && !offered.Contains(k.RemoteId)))
        {
            if (locals.GetValueOrDefault(old.LocalId!) is not { TrashId: null } here) continue;
            var path = scope.Tree.PathOf(here.FolderId, here.Name);
            var item = new RunItemRow { Kind = "file", RemoteId = old.RemoteId, Name = here.Name, Path = path, LocalId = here.Id, LocalNumber = here.Number, RemoteNumber = old.RemoteNumber };
            if (!withdrawn.TryGetValue(old.RemoteId, out var withdrawal))
            {
                draft.Add(item, SyncAction.Gone, null, new SyncItemData { Changes = [SyncAction.Gone] });
                continue;
            }
            // Die Freigabe ist zurückgenommen: Hier ließe sich die Datei weiter drucken. Ob sie stillliegen soll, entscheidet jemand.
            draft.Withdrawn.Add((old, withdrawal, path));
            if (here.Retired || old.Ignored == KnownRow.KeptWithdrawn + old.RemoteRevision) draft.Unchanged++;
            else draft.Add(item, SyncAction.Withdrawn, SyncConflict.Withdrawn, new SyncItemData { Changes = [SyncAction.Withdrawn], Withdrawal = withdrawal, Seen = here.LatestId });
        }
    }

    private static async Task ObjectsAsync(DbSession r, Draft draft, SourceRow source, Dictionary<(string, string), KnownRow> known, FeedManifest manifest, SyncDefinition plan)
    {
        var resolved = (await SyncMaps.ResolveAsync(r, source.Id)).Keys.ToHashSet();
        foreach (var item in draft.Items.Where(i => i.Content.File is not null)) resolved.Add((ExchangeReferenceKind.File, item.RemoteId));
        foreach (var item in draft.Items.SelectMany(i => i.Content.Way)) resolved.Add((ExchangeReferenceKind.Folder, item.Id));
        foreach (var kind in new[] { ExchangeKind.Connection, ExchangeKind.Variable, ExchangeKind.WebApp, ExchangeKind.Automation }.Where(plan.Parts.Has))
        {
            var text = EnumText.Of(kind);
            var here = (await SyncObjects.StatesAsync(r, kind)).ToDictionary(o => o.Id);
            var names = here.Values.GroupBy(o => NameKey.Of(o.Name)).ToDictionary(g => g.Key, g => g.First());
            foreach (var remote in manifest.Objects.Where(o => o.Kind == kind).OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase))
            {
                var old = known.GetValueOrDefault((text, remote.Id));
                var local = old?.LocalId is { } id ? here.GetValueOrDefault(id) : null;
                var missing = remote.Uses.Where(u => !resolved.Contains((u.Kind, u.Id))).ToList();
                var item = new RunItemRow { Kind = text, RemoteId = remote.Id, Name = remote.Name, Path = remote.Name, LocalId = local?.Id };
                var data = new SyncItemData { Object = remote, Missing = missing, Changes = [SyncAction.Update], Seen = local?.Hash };
                if (kind == ExchangeKind.Connection) resolved.Add((ExchangeReferenceKind.Connection, remote.Id));
                if (old is not null && (old.RemoteHash == remote.Hash || old.Ignored == remote.Hash)) { draft.Unchanged++; continue; }
                if (old?.LocalId is null)
                {
                    if (names.GetValueOrDefault(NameKey.Of(remote.Name)) is { } same)
                    {
                        (item.LocalId, data) = (same.Id, data with { Seen = same.Hash });
                        // Eine Verbindung wird zugeordnet, nie überschrieben: Server und Anmeldung sind hier andere.
                        if (kind == ExchangeKind.Connection) draft.Add(item, SyncAction.Link, null, data with { Changes = [SyncAction.Link], Missing = [] });
                        else draft.Add(item, SyncAction.Update, missing.Count > 0 ? SyncConflict.Unmapped : SyncConflict.NameTaken, data);
                    }
                    else draft.Add(item, SyncAction.Add, missing.Count > 0 ? SyncConflict.Unmapped : null, data with { Changes = [SyncAction.Add] });
                }
                else if (kind == ExchangeKind.Connection) draft.Unchanged++;
                else if (local is null) draft.Add(item, SyncAction.Add, SyncConflict.DeletedHere, data with { Changes = [SyncAction.Add] });
                else draft.Add(item, SyncAction.Update, missing.Count > 0 ? SyncConflict.Unmapped : local.Hash != old.LocalHash ? SyncConflict.LocalChanges : null, data);
            }
        }
    }

    /// <summary>Prüfsumme über das, was außer dem Inhalt mitgeht.</summary>
    public static string PropertiesOf(FeedFile file) => Security.SecretKeys.Hash(SetzereiJson.Write(new { file.Description, tags = file.Tags.OrderBy(NameKey.Of, StringComparer.Ordinal) }));

    private static Task<IReadOnlyList<LocalFile>> LocalAsync(DbSession r, string where, string keys) => r.QueryAsync<LocalFile>(
        $"SELECT f.id, f.folder_id, f.name, f.latest_id, f.retired, f.trash_id, l.content_sha256 AS sha256, l.major, l.minor FROM library_files f JOIN library_revisions l ON l.id = f.latest_id WHERE {where}", new { keys });

    private sealed class LocalFile
    {
        public string Id { get; set; } = "";
        public string? FolderId { get; set; }
        public string Name { get; set; } = "";
        public string LatestId { get; set; } = "";
        public bool Retired { get; set; }
        public string? TrashId { get; set; }
        public string Sha256 { get; set; } = "";
        public int Major { get; set; }
        public int Minor { get; set; }

        public string Number => RevisionRow.Format(Major, Minor);
    }

    private sealed class Draft
    {
        public List<RunItemRow> Items { get; } = [];

        public List<string> Returned { get; } = [];

        /// <summary>Freigabe an der Quelle zurückgenommen.</summary>
        public List<(KnownRow Row, FeedWithdrawal Withdrawal, string Path)> Withdrawn { get; } = [];

        /// <summary>War zurückgenommen, wird wieder angeboten, und hier ist nichts zu tun.</summary>
        public List<(KnownRow Row, bool Retired)> Offered { get; } = [];

        public int Unchanged { get; set; }

        public void Add(RunItemRow item, SyncAction action, SyncConflict? conflict, SyncItemData data)
        {
            item.Action = EnumText.Of(action);
            item.Conflict = conflict is { } c ? EnumText.Of(c) : null;
            item.State = EnumText.Of(action == SyncAction.Gone ? SyncItemState.Info : conflict is null ? SyncItemState.Pending : SyncItemState.Waiting);
            item.Data = SetzereiJson.Write(data);
            Items.Add(item);
        }
    }

    /// <summary>Gewählte Ordner und Dateien der Quelle und ihr Platz hier.</summary>
    private sealed class Scope
    {
        private readonly Dictionary<string, FeedFolder> _all;
        private readonly Dictionary<(string, string), KnownRow> _known;
        private readonly Dictionary<string, (string? Id, bool Found)> _local = new(StringComparer.Ordinal);
        private readonly string? _target;

        public Scope(SyncDefinition plan, FeedManifest manifest, LibraryTree tree, Dictionary<(string, string), KnownRow> known)
        {
            (Tree, _target, _known) = (tree, plan.TargetFolderId, known);
            _all = manifest.Folders.DistinctBy(f => f.Id).ToDictionary(f => f.Id, StringComparer.Ordinal);
            var chosen = plan.Folders?.ToHashSet(StringComparer.Ordinal);
            var inside = manifest.Folders.Where(f => chosen is null || Up(f.Id).Any(u => chosen.Contains(u.Id))).Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
            var ways = inside.SelectMany(id => Up(id)).Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
            Folders = [.. manifest.Folders.Where(f => ways.Contains(f.Id)).Select(f => inside.Contains(f.Id) ? f : f with { Passage = true })];
            foreach (var folder in Folders) _all[folder.Id] = folder;
            Files = [.. manifest.Files.Where(f => f.FolderId is null ? chosen is null : inside.Contains(f.FolderId)).DistinctBy(f => f.Id)];
        }

        public LibraryTree Tree { get; }

        public IReadOnlyList<FeedFolder> Folders { get; }

        public IReadOnlyList<FeedFile> Files { get; }

        /// <summary>Weg von oben nach unten, der Ordner selbst zuletzt.</summary>
        public IReadOnlyList<FeedFolder> WayTo(string? id) => [.. Up(id).Reverse()];

        /// <summary>Ordner hier; nicht gefunden heißt: Er entsteht erst.</summary>
        public (string? Id, bool Found) LocalFolder(string? id)
        {
            if (id is null) return (_target, true);
            if (_local.TryGetValue(id, out var cached)) return cached;
            if (_known.GetValueOrDefault(("folder", id)) is { LocalId: { } mapped } && Tree.Find(mapped) is not null) return _local[id] = (mapped, true);
            var folder = _all.GetValueOrDefault(id);
            var parent = folder is null ? (null, false) : LocalFolder(folder.ParentId);
            return _local[id] = parent.Found && Tree.Child(parent.Id, folder!.Name) is { } child ? (child.Id, true) : (null, false);
        }

        public string PathOf(string? folderId, string? name = null)
        {
            var (local, found) = LocalFolder(folderId);
            var path = found ? Tree.PathOf(local) : string.Join('/', new[] { PathOf(_all[folderId!].ParentId), _all[folderId!].Name }.Where(p => p.Length > 0));
            return name is null ? path : path.Length == 0 ? name : $"{path}/{name}";
        }

        private IEnumerable<FeedFolder> Up(string? id)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var at = id is null ? null : _all.GetValueOrDefault(id); at is not null && seen.Add(at.Id); at = at.ParentId is null ? null : _all.GetValueOrDefault(at.ParentId)) yield return at;
        }
    }
}
