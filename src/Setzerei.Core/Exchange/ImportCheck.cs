// SPDX-License-Identifier: MIT
using Plakette.Core.Data;
using Plakette.Core.Library;
using Plakette.Core.Printing;
using Plakette.Core.Settings;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Core.Exchange;

/// <summary>
/// Prüft einen Bestand, bevor etwas in die Ablage kommt: liest Verzeichnis, Bibliothek und Einstellungen, stellt Pfade um und lässt jede
/// Vorlage von der Vorlagenprüfung ansehen, als lägen alle Dateien schon am Ziel.
/// </summary>
internal sealed class ImportCheck(Db db, IContentStore contents, TemplateGuard guard, LibraryTrees trees, DataFolder folder, WorkAttempts attempts)
{
    private const int MaxIssues = 50;
    private const int MaxVersions = 100;
    private const int MaxMissing = 200;

    /// <summary>Prüft alles und schreibt den Bericht. <paramref name="tick"/> meldet Fortschritt und sagt, ob es weitergehen soll.</summary>
    public async Task<ImportSummary> RunAsync(ImportRow import, IAccess access, ILease lease, Func<int, Task<bool>> tick, CancellationToken ct)
    {
        var plan = import.Plan;
        // Abgeleitetes entsteht jedes Mal neu; so darf die Prüfung jederzeit abbrechen.
        var rows = (await db.WriteAsync(async tx =>
        {
            await lease.AssertHeldAsync(tx);
            await tx.ExecuteAsync("DELETE FROM exchange_import_items WHERE import_id = @Id AND kind IN ('version', 'printer', 'variable', 'folder')", new { import.Id });
            return await tx.QueryAsync<ImportItemRow>("SELECT * FROM exchange_import_items WHERE import_id = @Id ORDER BY path_key", new { import.Id });
        }, ct)).ToList();
        var made = new List<ImportItemRow>();
        var summary = new ImportSummary();
        var index = await IndexAsync(rows, ct);
        var listed = index is null ? null : ImportStage.ListedIn(index);
        if (listed is not null) await ListAsync(import, rows, listed, ct);

        // Reihenfolge der Übernahme: Variablen und Drucker, Bilder und Daten, zuletzt die Vorlagen, die sie brauchen.
        // Einstellungen, Archiv und Bibliotheken sind fremde Dateien: Reißt eine den Server mit, scheitert die Übernahme statt immer neu zu beginnen.
        var (preferred, files, known) = await attempts.RunAsync($"exchange.import.prepare:{import.Id}", async () =>
        {
            var found = await SettingsAsync(import, rows, made, listed, access, plan, ct); // nimmt die Einstellungen aus der Liste
            summary = summary with { Settings = found.Found };
            var files = rows.Where(r => r.ItemKind == ImportKind.File).ToList();
            var known = files.GroupBy(f => NameKey.Of(f.Path)).ToDictionary(g => g.Key, g => new Known(g.First()));
            if (index is not null) summary = summary with { Archive = await ArchiveAsync(import, index, rows, files, known, made, plan, ct) };
            summary = summary with { Libraries = await LibrariesAsync(import, rows, known, made, plan, lease, ct) };
            return (found, files, known);
        }, ct);

        var stock = new StockPaths(files.Where(f => f.ContentSha256 is not null).Select(f => f.Path), preferred.Folders);
        var (tree, places) = await PlacesAsync(plan, stock, ct);
        var existing = await ExistingAsync(files, places, ct);
        var globals = made.Where(m => m.ItemKind == ImportKind.Variable && m.ItemState == ImportItemState.Pending).Select(m => NameKey.Of(m.Name)).ToHashSet(StringComparer.Ordinal);
        var missing = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var done = 0;
        foreach (var chunk in files.OrderBy(f => LibraryNames.KindOf(f.Name) == LibraryFileKind.Template).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Chunk(25))
        {
            foreach (var file in chunk)
            {
                ct.ThrowIfCancellationRequested();
                var note = known[NameKey.Of(file.Path)];
                if (file.ContentSha256 is null) continue; // schon beim Einsammeln abgelehnt
                var sha = file.ContentSha256;
                if (LibraryNames.KindOf(file.Name) == LibraryFileKind.Template)
                {
                    var bytes = await contents.GetAsync(sha, ct) ?? throw ExchangeErrors.FileUnreadable.With(("name", file.Path));
                    var rewritten = stock.Rewrite(bytes, file.Folder);
                    sha = contents.Prepare(rewritten.Content).Sha256;
                    note.Data = note.Data with { Paths = rewritten.Changes };
                    await TemplateAsync(file, note, rewritten, tree, places[NameKey.Of(file.Folder)], stock, globals, missing, ct);
                }
                if (existing.TryGetValue((places[NameKey.Of(file.Folder)], NameKey.Of(file.Name)), out var here)) note.Data = note.Data with { Same = here == sha };
            }
            await db.WriteAsync(async tx =>
            {
                await lease.AssertHeldAsync(tx);
                foreach (var file in chunk)
                {
                    var note = known[NameKey.Of(file.Path)];
                    if (file.ContentSha256 is null) continue;
                    var refused = note.Severity == ImportSeverity.Error;
                    file.State = EnumText.Of(refused ? ImportItemState.Refused : file.ItemState == ImportItemState.Excluded ? ImportItemState.Excluded : ImportItemState.Pending);
                    (file.Severity, file.Issues, file.Data) = (EnumText.Of(note.Severity), SetzereiJson.Write(note.Issues), SetzereiJson.Write(note.Data));
                    await tx.ExecuteOneAsync("UPDATE exchange_import_items SET state = @State, severity = @Severity, issues = @Issues, data = @Data, result = NULL, local_id = NULL, error = NULL WHERE id = @Id", new { file.Id, file.State, file.Severity, file.Issues, file.Data });
                }
            }, ct);
            done += chunk.Length;
            if (!await tick(done)) return summary;
        }

        var position = 0;
        var order = made.Where(m => m.ItemKind == ImportKind.Folder).Concat(made.Where(m => m.ItemKind == ImportKind.Variable)).Concat(made.Where(m => m.ItemKind == ImportKind.Printer))
            .Concat(files.OrderBy(f => LibraryNames.KindOf(f.Name) == LibraryFileKind.Template).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)).ToList();
        foreach (var chunk in order.Select(o => (Row: o, Position: position++)).Chunk(500))
        {
            await db.WriteAsync(async tx =>
            {
                await lease.AssertHeldAsync(tx);
                foreach (var (row, at) in chunk)
                {
                    row.Position = at;
                    if (row.ItemKind == ImportKind.File) await tx.ExecuteOneAsync("UPDATE exchange_import_items SET position = @at WHERE id = @Id", new { row.Id, at });
                    else await row.InsertAsync(tx);
                }
            }, ct);
        }
        var severities = order.Select(o => EnumText.Parse<ImportSeverity>(o.Severity)).ToList();
        var states = known.Values.Select(k => k.Data).ToList();
        return summary with
        {
            Templates = files.Count(f => LibraryNames.KindOf(f.Name) == LibraryFileKind.Template), Files = files.Count(f => LibraryNames.KindOf(f.Name) != LibraryFileKind.Template), Versions = states.Sum(s => s.Versions),
            Printers = made.Count(m => m.ItemKind == ImportKind.Printer), Variables = made.Count(m => m.ItemKind == ImportKind.Variable), Folders = made.Count(m => m.ItemKind == ImportKind.Folder), Errors = severities.Count(s => s == ImportSeverity.Error), Warnings = severities.Count(s => s == ImportSeverity.Warning),
            Existing = states.Count(s => s.Same == false), Same = states.Count(s => s.Same == true), Rewritten = states.Count(s => s.Paths.Count > 0), MissingFiles = missing.Count,
            Missing = [.. missing.OrderByDescending(m => m.Value).ThenBy(m => m.Key, StringComparer.OrdinalIgnoreCase).Take(MaxMissing).Select(m => new MissingFile(m.Key, m.Value))],
        };
    }

    // ---- Vorlagen ----

    private async Task TemplateAsync(ImportItemRow file, Known note, StockTemplate rewritten, LibraryTree tree, string? place, StockPaths stock, HashSet<string> globals, Dictionary<string, int> missing, CancellationToken ct)
    {
        TemplateReport report;
        try
        {
            report = await guard.InspectAsync(rewritten.Content, tree, place, ct);
        }
        catch (ApiException ex) when (ex.Code == OperationsErrors.WorkCrashed.Code)
        {
            note.Add(ImportSeverity.Error, "exchange.issue.crashed", [.. ex.Args.Select(a => (a.Key, a.Value))]); // die übrigen Dateien können nichts dafür
            return;
        }
        var stripped = rewritten.Unknown.Concat(rewritten.Ambiguous).Select(u => rewritten.Changes.FirstOrDefault(c => c.From == u)?.To ?? u).ToHashSet(StringComparer.Ordinal);
        foreach (var path in rewritten.Unknown.Concat(rewritten.Ambiguous)) Miss(path);
        foreach (var path in rewritten.Unknown) note.Add(ImportSeverity.Warning, "exchange.issue.pathUnknown", ("path", Short(path)));
        foreach (var path in rewritten.Ambiguous) note.Add(ImportSeverity.Warning, "exchange.issue.pathAmbiguous", ("path", Short(path)));
        foreach (var change in rewritten.Changes.Where(c => !c.Certain)) note.Add(ImportSeverity.Warning, "exchange.issue.pathGuessed", ("path", Short(change.From)), ("to", Short(change.To)));
        foreach (var issue in report.Issues)
        {
            var path = issue.Args.GetValueOrDefault("path") as string;
            if (issue.Key == "library.issue.fileMissing" && path is not null)
            {
                if (stripped.Contains(path)) continue; // oben schon mit dem ursprünglichen Pfad
                if (LibraryAssets.Normalize(tree, place, path) is { } parts && IsInStock(parts)) continue;
                Miss(path);
            }
            if (issue.Key == "library.issue.globalMissing" && issue.Args.GetValueOrDefault("name") is string name && globals.Contains(NameKey.Of(name))) continue;
            note.Add(issue.Severity switch
            {
                TemplateIssueSeverity.Blocked => ImportSeverity.Error,
                TemplateIssueSeverity.Error => ImportSeverity.Warning,
                _ => ImportSeverity.Info,
            }, issue);
        }

        void Miss(string path) => missing[path] = missing.GetValueOrDefault(path) + 1;

        bool IsInStock(IReadOnlyList<string> parts)
        {
            // Der Zielordner gehört nicht zum Bestand: Seine Teile stehen vorn.
            var depth = tree.Up(place).Count() - (file.Folder.Length == 0 ? 0 : file.Folder.Split('/').Length);
            return parts.Count > depth && stock.Has(string.Join('/', parts.Skip(depth)));
        }
    }

    private static string Short(string text) => text.Length <= 200 ? text : text[..200] + "…";

    /// <summary>Ordner des Bestands am Ziel. Was es noch nicht gibt, bekommt einen gedachten Knoten.</summary>
    private async Task<(LibraryTree Tree, IReadOnlyDictionary<string, string?> Places)> PlacesAsync(StockOptions plan, StockPaths stock, CancellationToken ct)
    {
        var real = await db.ReadAsync(trees.GetAsync, ct);
        if (plan.TargetFolderId is not null && real.Find(plan.TargetFolderId) is null) throw ExchangeErrors.ImportState.ForField("targetFolderId", "exchange.folderGone");
        var places = new Dictionary<string, string?>(StringComparer.Ordinal) { [""] = plan.TargetFolderId };
        var added = new List<FolderNode>();
        foreach (var path in stock.Folders)
        {
            var slash = path.LastIndexOf('/');
            var (parent, name) = (places[NameKey.Of(slash < 0 ? "" : path[..slash])], path[(slash + 1)..]);
            var id = real.Child(parent, name)?.Id;
            if (id is null) added.Add(new FolderNode { Id = id = $"?{added.Count}", ParentId = parent, Name = name, NameKey = NameKey.Of(name) });
            places[NameKey.Of(path)] = id;
        }
        return (added.Count == 0 ? real : new LibraryTree(real.Nodes.Concat(added)), places);
    }

    private async Task<Dictionary<(string?, string), string>> ExistingAsync(List<ImportItemRow> files, IReadOnlyDictionary<string, string?> places, CancellationToken ct)
    {
        var result = new Dictionary<(string?, string), string>();
        var wanted = places.Values.Where(p => p?.StartsWith('?') != true).ToHashSet();
        foreach (var chunk in files.Select(f => NameKey.Of(f.Name)).Distinct().Chunk(2000))
        {
            foreach (var row in await db.ReadAsync(r => r.QueryAsync<HereRow>("SELECT f.folder_id, f.name_key, v.content_sha256 FROM library_files f JOIN library_revisions v ON v.id = f.latest_id WHERE f.trash_id IS NULL AND f.name_key {IN keys}", new { keys = JsonList.Of(chunk) }), ct))
                if (wanted.Contains(row.FolderId)) result[(row.FolderId, row.NameKey)] = row.ContentSha256;
        }
        return result;
    }

    // ---- Verzeichnis eines Archivs der Setzerei ----

    private async Task<ArchiveIndex?> IndexAsync(List<ImportItemRow> rows, CancellationToken ct)
    {
        if (rows.FirstOrDefault(r => r.ItemKind == ImportKind.Meta && r.Path == ArchiveIndex.FileName) is not { } row) return null;
        return ArchiveIndex.Parse((row.ContentSha256 is { } sha ? await contents.GetAsync(sha, ct) : null) ?? throw ExchangeErrors.ArchiveInvalid.With(("detail", ArchiveIndex.FileName)));
    }

    /// <summary>Einzeln hochgeladen kann eine Datei vor dem Verzeichnis ankommen und für eine Einstellungsdatei gehalten worden sein.</summary>
    private async Task ListAsync(ImportRow import, List<ImportItemRow> rows, IReadOnlySet<string> listed, CancellationToken ct)
    {
        var mistaken = rows.Where(r => r.ItemKind == ImportKind.Meta && r.ContentSha256 is not null && !ImportStage.IsIndexPart(r.Path) && listed.Contains(NameKey.Of(r.Path))).ToList();
        if (mistaken.Count == 0) return;
        await db.WriteAsync(async tx =>
        {
            foreach (var row in mistaken)
            {
                await tx.ExecuteAsync("DELETE FROM exchange_import_items WHERE import_id = @Id AND kind = 'file' AND path_key = @key", new { import.Id, key = NameKey.Of(row.Path) });
                await tx.ExecuteOneAsync("UPDATE exchange_import_items SET kind = 'file' WHERE id = @Id", new { row.Id });
            }
        }, ct);
        var places = mistaken.Select(r => NameKey.Of(r.Path)).ToHashSet(StringComparer.Ordinal);
        rows.RemoveAll(r => r.ItemKind == ImportKind.File && places.Contains(NameKey.Of(r.Path)));
        foreach (var row in mistaken) row.Kind = EnumText.Of(ImportKind.File);
    }

    private async Task<string> ArchiveAsync(ImportRow import, ArchiveIndex index, List<ImportItemRow> rows, List<ImportItemRow> files, Dictionary<string, Known> known, List<ImportItemRow> made, StockOptions plan, CancellationToken ct)
    {
        var kept = rows.Where(r => r.ItemKind == ImportKind.Meta && r.Path.StartsWith(ArchiveIndex.RevisionFolder, StringComparison.Ordinal) && r.ContentSha256 is not null).ToDictionary(r => r.Name, StringComparer.Ordinal);
        foreach (var file in index.Files)
        {
            var last = file.Revisions[^1];
            if (!known.TryGetValue(NameKey.Of(file.Path), out var note))
            {
                await MissAsync(file, last);
                continue;
            }
            // Eine Datei, die jemand im ausgepackten Archiv geändert hat, ist nicht mehr die Fassung aus dem Verzeichnis.
            var changed = note.Row.ContentSha256 is { } now && now != last.Sha256;
            if (changed) note.Add(ImportSeverity.Info, "exchange.issue.changedInArchive", ("revision", last.Number));
            var older = plan.Versions ? file.Revisions.SkipLast(1).TakeLast(MaxVersions).ToList() : [];
            var count = 0;
            foreach (var revision in older)
            {
                // Gleicher Inhalt wie die neueste Fassung liegt nur einmal im Archiv.
                var content = kept.GetValueOrDefault(revision.Sha256) ?? (revision.Sha256 == note.Row.ContentSha256 ? note.Row : null);
                if (content?.ContentSha256 != revision.Sha256)
                {
                    note.Add(ImportSeverity.Info, "exchange.issue.revisionMissing", ("revision", revision.Number));
                    continue;
                }
                made.Add(VersionOf(import, note.Row, ++count, revision.Sha256, revision.Size, Describe(revision)));
            }
            note.Data = (changed ? note.Data : Describe(last)) with { Description = file.Description, Tags = file.Tags, Retired = file.Retired, Versions = count };
        }
        foreach (var version in made.Where(m => m.ItemKind == ImportKind.Version)) await InsertAsync(version, ct);
        made.RemoveAll(m => m.ItemKind == ImportKind.Version);
        // Ordner entstehen mit ihren Dateien. Ein leerer und einer mit Bemerkung oder Schlagwörtern braucht einen eigenen Eintrag.
        var filled = files.Where(f => f.ContentSha256 is not null).SelectMany(f => Above(f.Path)).ToHashSet(StringComparer.Ordinal);
        foreach (var folder in index.Folders.Where(f => f.Description is not null || f.Tags.Count > 0 || !filled.Contains(NameKey.Of(f.Path))).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
            made.Add(new Known(new ImportItemRow { Id = Ids.New(), ImportId = import.Id, Kind = EnumText.Of(ImportKind.Folder), Path = folder.Path, Name = folder.Path[(folder.Path.LastIndexOf('/') + 1)..] }) { Data = new ImportItemData { Description = folder.Description, Tags = folder.Tags } }.Finish(true));
        return index.Server.Length > 0 ? index.Server : "?";

        // Das Verzeichnis nennt sie, im Archiv liegt sie nicht: Das muss im Bericht stehen.
        async Task MissAsync(ArchiveFile file, ArchiveRevision last)
        {
            var row = new ImportItemRow { Id = Ids.New(), ImportId = import.Id, Kind = EnumText.Of(ImportKind.File), Path = file.Path, Name = file.Path[(file.Path.LastIndexOf('/') + 1)..], Size = last.Size };
            var note = new Known(row);
            note.Add(ImportSeverity.Error, "exchange.issue.missingInArchive");
            note.Finish(true);
            await InsertAsync(row, ct);
            files.Add(row);
            known[NameKey.Of(file.Path)] = note;
        }

        static IEnumerable<string> Above(string path)
        {
            for (var at = path.LastIndexOf('/'); at > 0; at = path.LastIndexOf('/', at - 1)) yield return NameKey.Of(path[..at]);
        }

        static ImportItemData Describe(ArchiveRevision r) => new() { Number = r.Number, Comment = r.Comment, Author = r.Author, AuthoredAt = r.CreatedAt, Publisher = r.Publisher, PublishedAt = r.PublishedAt };
    }

    private static ImportItemRow VersionOf(ImportRow import, ImportItemRow file, int number, string sha, long size, ImportItemData data) => new()
    {
        Id = Ids.New(), ImportId = import.Id, Kind = EnumText.Of(ImportKind.Version), Path = $"{file.Path}#{number:D6}", Name = file.Name, Size = size, ContentSha256 = sha, State = EnumText.Of(ImportItemState.Pending), Severity = EnumText.Of(ImportSeverity.Ok),
        Position = number, Data = SetzereiJson.Write(data),
    };

    private Task InsertAsync(ImportItemRow row, CancellationToken ct) => db.WriteAsync(row.InsertAsync, ct);

    // ---- Bibliotheken von Plakette ----

    /// <summary>Legt jede Bibliothek vorübergehend als Ordner ab und liest sie mit Plakettes eigenem Leser.</summary>
    private async Task<IReadOnlyList<string>> LibrariesAsync(ImportRow import, List<ImportItemRow> rows, Dictionary<string, Known> known, List<ImportItemRow> made, StockOptions plan, ILease lease, CancellationToken ct)
    {
        const string marker = ImportStage.LibraryFolder + "/bibliothek.json";
        var names = new List<string>();
        foreach (var at in rows.Where(r => r.ItemKind == ImportKind.Meta && r.ContentSha256 is not null && (r.Path == marker || r.Path.EndsWith("/" + marker, StringComparison.OrdinalIgnoreCase))).Select(r => r.Path[..^marker.Length]).ToList())
        {
            await db.WriteAsync(tx => lease.AssertHeldAsync(tx), ct);
            Directory.CreateDirectory(folder.Temp);
            var root = Path.Combine(folder.Temp, "bestand-" + Ids.New());
            try
            {
                foreach (var row in rows.Where(r => r.ContentSha256 is not null && r.Path.StartsWith(at, StringComparison.OrdinalIgnoreCase) && (r.ItemKind == ImportKind.Meta || LibraryNames.KindOf(r.Name) == LibraryFileKind.Template)))
                {
                    var inside = row.Path[at.Length..];
                    if (inside.Split('/').Any(p => !Automation.ServerFolders.IsName(p))) continue;
                    var target = Path.Combine(root, inside.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await File.WriteAllBytesAsync(target, await contents.GetAsync(row.ContentSha256!, ct) ?? [], ct);
                }
                var library = TemplateLibrary.Open(root, new LibraryUser("Setzerei", "Setzerei"));
                names.Add(library.Name);
                foreach (var entry in library.List()) if (known.TryGetValue(NameKey.Of(at + entry.Path), out var note)) await EntryAsync(library, entry, note);
            }
            catch (Exception ex) when (ex is LibraryException or IOException or UnauthorizedAccessException)
            {
                foreach (var note in known.Values.Where(k => k.Row.Path.StartsWith(at, StringComparison.OrdinalIgnoreCase) && LibraryNames.KindOf(k.Row.Name) == LibraryFileKind.Template && k.Data.Number is null))
                    note.Add(ImportSeverity.Warning, "exchange.issue.historyUnreadable", ("detail", ex.Message));
            }
            finally
            {
                TryDelete(root);
            }
        }
        return names;

        async Task EntryAsync(TemplateLibrary library, LibraryEntry entry, Known note)
        {
            var approvals = library.Approvals(entry.Path).ToLookup(a => a.Version);
            var older = (entry.Modified ? entry.Versions : entry.Versions.SkipLast(1)).TakeLast(MaxVersions).ToList();
            var count = 0;
            foreach (var version in plan.Versions ? older : [])
            {
                byte[] bytes;
                try
                {
                    bytes = library.ReadVersion(entry.Path, version.Number);
                }
                catch (LibraryException)
                {
                    note.Add(ImportSeverity.Info, "exchange.issue.revisionMissing", ("revision", version.Number));
                    continue;
                }
                var content = contents.Prepare(bytes);
                var row = VersionOf(import, note.Row, ++count, content.Sha256, bytes.Length, Describe(version));
                await db.WriteAsync(async tx =>
                {
                    await contents.PutAsync(tx, content);
                    await row.InsertAsync(tx);
                }, ct);
            }
            // Eine Datei, die von der letzten Fassung abweicht, ist noch nicht eingecheckt und damit neuer als alle Fassungen.
            var data = !entry.Modified && entry.Latest is { } latest ? Describe(latest) : new ImportItemData();
            note.Data = data with { Description = entry.Description, Tags = entry.Tags, Versions = count };
            if (entry.Approval is { } approved && (entry.Modified || entry.Latest?.Number != approved.Version)) note.Add(ImportSeverity.Warning, "exchange.issue.newerThanApproved", ("approved", approved.Version), ("user", approved.User));

            ImportItemData Describe(LibraryVersion v) => new()
            {
                Number = v.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), Comment = v.Comment, Author = v.User, AuthoredAt = v.Time, Publisher = approvals[v.Number].LastOrDefault(a => !a.Revoked)?.User, PublishedAt = approvals[v.Number].LastOrDefault(a => !a.Revoked)?.Time,
                Approvals = [.. approvals[v.Number].Select(a => new OriginApproval { At = a.Time, By = a.User, Status = a.Revoked ? Approval.ApprovalStatus.InWork : Approval.ApprovalStatus.Published, Comment = a.Comment, Server = library.Name })],
            };
        }
    }

    // ---- Einstellungen von Plakette ----

    private async Task<(bool Found, IReadOnlyList<string> Folders)> SettingsAsync(ImportRow import, List<ImportItemRow> rows, List<ImportItemRow> made, IReadOnlySet<string>? listed, IAccess access, StockOptions plan, CancellationToken ct)
    {
        var (found, folders) = (false, new List<string>());
        var printers = new Dictionary<string, ImportItemRow>(StringComparer.Ordinal);
        var globals = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ImportStage.VariablesFile };
        foreach (var row in rows.Where(r => r.ItemKind == ImportKind.Meta && r.ContentSha256 is not null && r.Name.Equals(ImportStage.SettingsFile, StringComparison.OrdinalIgnoreCase)))
        {
            Directory.CreateDirectory(folder.Temp);
            var file = Path.Combine(folder.Temp, Ids.New() + ".json");
            PlaketteSettings read;
            SettingsFileState state;
            try
            {
                await File.WriteAllBytesAsync(file, await contents.GetAsync(row.ContentSha256!, ct) ?? [], ct);
                read = SettingsStore.Load(file, out _, out state);
            }
            finally
            {
                File.Delete(file);
            }
            if (state is SettingsFileState.Broken or SettingsFileState.Unreadable or SettingsFileState.Missing) continue;
            found = true;
            var here = new[] { read.PicturesFolder, read.LabelsFolder, read.DatabaseFolder }.Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
            folders.AddRange(here);
            // Der Arbeitsplatz kann seine Variablendatei anders genannt haben; dann ist auch sie keine Datei für die Ablage.
            if (LibraryNames.Split(read.GlobalVariablesPath) is { Length: > 0 } path) globals.Add(path[^1]);
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE exchange_import_items SET data = @data WHERE id = @Id", new { row.Id, data = SetzereiJson.Write(new ImportItemData { Preferred = here }) }), ct);
            var names = read.Printers.GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().Name);
            // Gruppen zuletzt: Sie brauchen ihre Mitglieder.
            foreach (var printer in read.Printers.OrderBy(p => p.Kind == PrinterKind.Group)) if (!string.IsNullOrWhiteSpace(printer.Name)) printers.TryAdd(NameKey.Of(printer.Name), await PrinterAsync(import, printer, names, access, plan, ct));
        }
        made.AddRange(printers.Values);
        var renamed = rows.Where(r => r.ItemKind == ImportKind.File && r.ContentSha256 is not null && LibraryNames.KindOf(r.Name) != LibraryFileKind.Template && globals.Contains(r.Name) && listed?.Contains(NameKey.Of(r.Path)) != true).ToList();
        foreach (var row in renamed) row.Kind = EnumText.Of(ImportKind.Meta);
        if (renamed.Count > 0) await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE exchange_import_items SET kind = 'meta' WHERE id {IN ids}", new { ids = JsonList.Of(renamed.Select(r => r.Id)) }), ct);
        if (plan.Variables)
        {
            foreach (var row in rows.Where(r => r.ItemKind == ImportKind.Meta && r.ContentSha256 is not null && globals.Contains(r.Name))) made.AddRange(await VariablesAsync(import, row, access, ct));
            var twice = made.Where(m => m.ItemKind == ImportKind.Variable).GroupBy(m => NameKey.Of(m.Path)).SelectMany(g => g.Skip(1)).ToHashSet();
            made.RemoveAll(twice.Contains);
        }
        return (found, folders);
    }

    private async Task<ImportItemRow> PrinterAsync(ImportRow import, PrinterDefinition printer, Dictionary<string, string> names, IAccess access, StockOptions plan, CancellationToken ct)
    {
        var note = new Known(new ImportItemRow { Id = Ids.New(), ImportId = import.Id, Kind = EnumText.Of(ImportKind.Printer), Path = printer.Name.Trim(), Name = printer.Name.Trim() })
        {
            Data = new ImportItemData
            {
                Printer = new StockPrinter
                {
                    Kind = printer.Kind, Address = printer.Address, Dpi = printer.Dpi, Language = printer.Language, ProfileId = printer.ProfileId, CertificateSha256 = printer.CertificateSha256, GroupMode = printer.GroupMode, Heads = printer.Heads, HeadWidthMm = printer.HeadWidthMm,
                    Fonts = printer.Fonts ?? [], Members = [.. (printer.Members ?? []).Select(names.GetValueOrDefault).OfType<string>()],
                },
            },
        };
        if (!access.Has(Permissions.PrintersManage)) note.Add(ImportSeverity.Error, "exchange.issue.noPrinterRight");
        else if (printer.FromNewerVersion) note.Add(ImportSeverity.Error, "exchange.issue.printerNewer");
        else if (printer.Kind == PrinterKind.Serial) note.Add(ImportSeverity.Error, "exchange.issue.printerSerial");
        else
        {
            var exists = await db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM printers WHERE name_key = @key", new { key = NameKey.Of(printer.Name) }), ct) > 0;
            if (exists) note.Add(ImportSeverity.Info, "exchange.issue.printerExists");
            else if (printer.Kind is PrinterKind.System or PrinterKind.File) note.Add(ImportSeverity.Warning, printer.Kind == PrinterKind.System ? "exchange.issue.printerSystem" : "exchange.issue.printerFile", ("address", printer.Address));
            if (exists) note.Data = note.Data with { Same = false };
        }
        return note.Finish(plan.Printers);
    }

    private async Task<IReadOnlyList<ImportItemRow>> VariablesAsync(ImportRow import, ImportItemRow row, IAccess access, CancellationToken ct)
    {
        IReadOnlyList<GlobalVariable> variables;
        try
        {
            variables = VariableFile.Read(await contents.GetAsync(row.ContentSha256!, ct) ?? []);
        }
        catch (ApiException ex)
        {
            var broken = new Known(new ImportItemRow { Id = Ids.New(), ImportId = import.Id, Kind = EnumText.Of(ImportKind.Variable), Path = row.Path, Name = row.Name });
            broken.Add(ImportSeverity.Error, ex.Key, [.. ex.Args?.Select(a => (a.Key, a.Value)) ?? []]);
            return [broken.Finish(true)];
        }
        var here = (await db.ReadAsync(r => r.QueryAsync<string>("SELECT name_key FROM variables_globals"), ct)).ToHashSet(StringComparer.Ordinal);
        var result = new List<ImportItemRow>();
        foreach (var variable in variables.Where(v => !string.IsNullOrWhiteSpace(v.Name)))
        {
            var note = new Known(new ImportItemRow { Id = Ids.New(), ImportId = import.Id, Kind = EnumText.Of(ImportKind.Variable), Path = variable.Name.Trim(), Name = variable.Name.Trim() })
            {
                Data = new ImportItemData { Variable = System.Text.Encoding.UTF8.GetString(VariableFile.Write([variable])), Same = here.Contains(NameKey.Of(variable.Name)) ? false : null },
            };
            if (!access.Has(Permissions.VariablesManage)) note.Add(ImportSeverity.Error, "exchange.issue.noVariableRight");
            else if (note.Data.Same == false) note.Add(ImportSeverity.Info, "exchange.issue.variableExists");
            else if (variable.Kind == GlobalVariableKind.Counter) note.Add(ImportSeverity.Warning, "exchange.issue.counter", ("value", variable.Value));
            result.Add(note.Finish(true));
        }
        return result;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // der Temp-Ordner wird beim nächsten Start geleert
        }
    }

    /// <summary>Was über einen Gegenstand bekannt ist, bevor es in der Datenbank steht.</summary>
    private sealed class Known(ImportItemRow row)
    {
        private readonly List<TemplateIssue> _issues = [];

        public ImportItemRow Row => row;

        public ImportItemData Data { get; set; } = new();

        public ImportSeverity Severity { get; private set; }

        public IReadOnlyList<TemplateIssue> Issues => [.. _issues.OrderByDescending(i => i.Severity)];

        public void Add(ImportSeverity severity, string key, params (string Name, object? Value)[] args) => Add(severity, new TemplateIssue(severity switch
        {
            ImportSeverity.Error => TemplateIssueSeverity.Blocked,
            ImportSeverity.Warning => TemplateIssueSeverity.Warning,
            _ => TemplateIssueSeverity.Info,
        }, key, args.ToDictionary(a => a.Name, a => a.Value)));

        public void Add(ImportSeverity severity, TemplateIssue issue)
        {
            if (severity > Severity) Severity = severity;
            if (_issues.Count < MaxIssues || severity == ImportSeverity.Error) _issues.Add(issue);
        }

        public ImportItemRow Finish(bool wanted)
        {
            row.State = EnumText.Of(Severity == ImportSeverity.Error ? ImportItemState.Refused : wanted ? ImportItemState.Pending : ImportItemState.Excluded);
            (row.Severity, row.Issues, row.Data) = (EnumText.Of(Severity), SetzereiJson.Write(Issues), SetzereiJson.Write(Data));
            return row;
        }
    }

    private sealed class HereRow
    {
        public string? FolderId { get; set; }
        public string NameKey { get; set; } = "";
        public string ContentSha256 { get; set; } = "";
    }
}
