// SPDX-License-Identifier: MIT
using System.IO.Compression;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Exchange;

/// <summary>Eine Datei des Bestands auf dem Weg in den Zwischenspeicher.</summary>
/// <param name="Path">Pfad ab dem Bestand.</param>
/// <param name="Length">Angegebene Größe.</param>
/// <param name="Open">Öffnet den Inhalt.</param>
internal sealed record StockFile(string Path, long Length, Func<CancellationToken, Task<Stream>> Open);

/// <summary>
/// Nimmt Dateien eines Bestands an. Sie liegen bis zum Ende der Übernahme in der Datenbank, damit jeder Knoten daran weiterarbeiten kann; was
/// die Ablage nicht annimmt, steht nur mit seinem Namen im Bericht. Nichts fällt weg, ohne dort gezählt zu sein.
/// </summary>
internal sealed class ImportStage(Db db, IContentStore contents, ContentIntake intake, ISettings settings)
{
    private const int BatchFiles = 100;
    private const int BatchBytes = 16 * 1024 * 1024;
    private const int MaxIgnoredPaths = 100;

    private static readonly HashSet<string> Junk = new(StringComparer.OrdinalIgnoreCase) { "thumbs.db", "desktop.ini", ".ds_store", "ehthumbs.db" };

    /// <summary>Einstellungen, wie Plakette sie am Arbeitsplatz ablegt.</summary>
    public const string SettingsFile = "einstellungen.json";

    /// <summary>Datei der globalen Variablen von Plakette.</summary>
    public const string VariablesFile = "global-variables.json";

    /// <summary>Verwaltungsordner einer Bibliothek von Plakette.</summary>
    public const string LibraryFolder = ".plakette-bibliothek";

    /// <summary>Pfad mit <c>/</c>, ohne Leeres; <c>null</c>, wenn er hinausführt oder zum Betriebssystem gehört.</summary>
    /// <param name="raw">Pfad, wie er ankam.</param>
    /// <param name="listed">
    /// Dateien aus dem Verzeichnis eines Archivs der Setzerei, als <see cref="NameKey"/>. Sie lagen in einer Ablage und sind Dateien, wie immer sie
    /// heißen; geraten wird nur bei fremden Beständen.
    /// </param>
    public static (string Path, ImportKind Kind)? Classify(string raw, IReadOnlySet<string>? listed = null)
    {
        if (listed is not null && Listed(raw) is { } known) return known;
        var parts = LibraryNames.Split(raw);
        // Nachgereichtes trägt den Pfad vom alten Rechner. Laufwerk und Rechnername sagen hier nichts; der Ordner davor hält Gleichnamiges auseinander.
        if (parts.Length > 1 && (raw.StartsWith(@"\\", StringComparison.Ordinal) || parts[0] is [_, ':'])) parts = [.. parts.Skip(1).TakeLast(2)];
        if (parts.Length == 0 || raw.Any(char.IsControl) || parts.Any(p => p is "." or ".." || p.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase))) return null;
        var name = parts[^1];
        var path = string.Join('/', parts);
        if (parts.SkipLast(1).Contains(LibraryFolder, StringComparer.OrdinalIgnoreCase) || parts[0] == ArchiveIndex.Folder || name.Equals(SettingsFile, StringComparison.OrdinalIgnoreCase) || name.Equals(VariablesFile, StringComparison.OrdinalIgnoreCase)) return (path, ImportKind.Meta);
        return Junk.Contains(name) || name.StartsWith("~$", StringComparison.Ordinal) || name.StartsWith("._", StringComparison.Ordinal) || parts.Any(p => p.StartsWith('.')) ? null : (path, ImportKind.File);

        (string, ImportKind)? Listed(string text) => string.Join('/', LibraryNames.Split(text)) is var path && listed.Contains(NameKey.Of(path)) && !IsIndexPart(path) ? (path, ImportKind.File) : null;
    }

    /// <summary>Verzeichnis eines Archivs oder eine ältere Fassung darin; beides ist nie eine Datei der Ablage.</summary>
    public static bool IsIndexPart(string path) => path == ArchiveIndex.FileName || path.StartsWith(ArchiveIndex.RevisionFolder, StringComparison.Ordinal);

    /// <summary>Pfade aus dem Verzeichnis eines Archivs.</summary>
    public static IReadOnlySet<string> ListedIn(ArchiveIndex index) => index.Files.Select(f => NameKey.Of(f.Path)).ToHashSet(StringComparer.Ordinal);

    /// <summary>Legt Dateien ab und zählt sie. Wirft SET-7541, wenn es zu viele werden; was schon liegt, bleibt.</summary>
    /// <param name="importId">Übernahme.</param>
    /// <param name="files">Dateien.</param>
    /// <param name="guard">Prüft in jeder Transaktion, ob die Übernahme noch annimmt.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<int> AddAsync(string importId, IAsyncEnumerable<StockFile> files, Func<DbTx, Task> guard, CancellationToken ct)
    {
        var limits = await settings.GetAsync<ImportSettings>(ct);
        var library = await settings.GetAsync<LibrarySettings>(ct);
        var maxFile = intake.MaxBytes(library);
        var listed = await db.ReadAsync(r => r.FirstAsync<string>("SELECT content_sha256 FROM exchange_import_items WHERE import_id = @importId AND kind = 'meta' AND path = @path", new { importId, path = ArchiveIndex.FileName }), ct) is { } index
            && await contents.GetAsync(index, ct) is { } known ? ListedIn(ArchiveIndex.Parse(known)) : null;
        var (count, bytes) = await db.ReadAsync(async r => (await r.ScalarAsync<int>("SELECT COUNT(*) FROM exchange_import_items WHERE import_id = @importId", new { importId }),
            await r.ScalarAsync<long>("SELECT COALESCE(SUM(size), 0) FROM exchange_import_items WHERE import_id = @importId AND content_sha256 IS NOT NULL", new { importId })), ct);
        var batch = new List<(ImportItemRow Row, PreparedContent? Content)>();
        var ignored = new List<string>();
        long waiting = 0;
        var added = 0;
        await foreach (var file in files.WithCancellation(ct))
        {
            if (Classify(file.Path, listed) is not var (path, kind))
            {
                ignored.Add(file.Path);
                continue;
            }
            if (++count > limits.MaxFiles) throw await TooMuchAsync();
            var row = new ImportItemRow { Id = Ids.New(), ImportId = importId, Kind = EnumText.Of(kind), Path = path, Name = path[(path.LastIndexOf('/') + 1)..], Size = file.Length, State = "pending", Severity = "ok" };
            PreparedContent? content = null;
            var extension = Path.GetExtension(row.Name).ToLowerInvariant();
            if (kind == ImportKind.File && !library.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) Refuse("exchange.issue.typeNotAllowed", ("extension", extension));
            else if (kind == ImportKind.File && !IsLibraryPath(path)) Refuse("exchange.issue.nameInvalid");
            else
            {
                try
                {
                    var data = await ReadAsync(file, path == ArchiveIndex.FileName ? Math.Max(maxFile, ArchiveIndex.MaxBytes) : maxFile, ct);
                    if (path == ArchiveIndex.FileName) listed = ListedIn(ArchiveIndex.Parse(data ?? throw ExchangeErrors.ArchiveInvalid.With(("detail", path))));
                    if (data is null) Refuse("exchange.issue.fileTooLarge", ("max", maxFile / 1048576));
                    else if (data.Length == 0) Refuse("exchange.issue.empty");
                    else
                    {
                        if ((bytes += data.Length) > limits.MaxMegabytes * 1048576L) throw await TooMuchAsync();
                        (row.Size, waiting) = (data.Length, waiting + data.Length);
                        content = contents.Prepare(data);
                        row.ContentSha256 = content.Sha256;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
                {
                    Refuse("exchange.issue.unreadable", ("detail", ex.Message));
                }
            }
            batch.Add((row, content));
            added++;
            if (batch.Count >= BatchFiles || waiting >= BatchBytes) await FlushAsync();

            void Refuse(string key, params (string Name, object? Value)[] args)
            {
                (row.State, row.Severity) = (EnumText.Of(ImportItemState.Refused), EnumText.Of(ImportSeverity.Error));
                row.Issues = SetzereiJson.Write(new[] { new TemplateIssue(TemplateIssueSeverity.Blocked, key, args.ToDictionary(a => a.Name, a => a.Value)) });
            }
        }
        await FlushAsync();
        return added;

        async Task FlushAsync()
        {
            if (batch.Count == 0 && ignored.Count == 0) return;
            await db.WriteAsync(async tx =>
            {
                await guard(tx);
                foreach (var (row, content) in batch)
                {
                    if (content is not null) await contents.PutAsync(tx, content);
                    // Dieselbe Datei noch einmal: die spätere gilt.
                    await tx.ExecuteAsync("DELETE FROM exchange_import_items WHERE import_id = @ImportId AND kind = @Kind AND path_key = @key", new { row.ImportId, row.Kind, key = NameKey.Of(row.Path) });
                    await row.InsertAsync(tx);
                }
                await tx.ExecuteOneAsync(
                    """
                    UPDATE exchange_imports SET total = (SELECT COUNT(*) FROM exchange_import_items i WHERE i.import_id = @importId AND i.kind = 'file'),
                        bytes = (SELECT COALESCE(SUM(size), 0) FROM exchange_import_items i WHERE i.import_id = @importId AND i.content_sha256 IS NOT NULL) WHERE id = @importId
                    """, new { importId });
                if (ignored.Count > 0) await IgnoreAsync(tx);
            }, ct);
            batch.Clear();
            ignored.Clear();
            waiting = 0;
        }

        async Task IgnoreAsync(DbTx tx)
        {
            var row = await ImportRow.LoadAsync(tx, importId);
            var paths = SetzereiJson.ReadList(row.IgnoredPaths).ToList();
            var fresh = ignored.Select(p => string.Concat(p.Take(400).Select(c => char.IsControl(c) ? '?' : c))).Where(p => !paths.Contains(p)).ToList(); // noch einmal dieselbe zählt nicht doppelt
            paths.AddRange(fresh.Take(MaxIgnoredPaths - paths.Count));
            await tx.ExecuteOneAsync("UPDATE exchange_imports SET ignored = ignored + @count, ignored_paths = @paths WHERE id = @importId", new { importId, count = fresh.Count, paths = SetzereiJson.Write(paths) });
        }

        async Task<ApiException> TooMuchAsync()
        {
            await FlushAsync();
            return ExchangeErrors.TooMuch.With(("files", limits.MaxFiles), ("megabytes", limits.MaxMegabytes));
        }
    }

    /// <summary>Dateien eines ZIP. Größenangaben darin gelten nicht; gezählt wird beim Auspacken.</summary>
    public static async IAsyncEnumerable<StockFile> FromZipAsync(string file)
    {
        ZipArchive zip;
        try
        {
            zip = await ZipFile.OpenReadAsync(file);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw ExchangeErrors.ArchiveInvalid.With(("detail", ex.Message));
        }
        await using (zip)
        {
            // Das Verzeichnis zuerst: Es sagt, was in einem Archiv der Setzerei eine Datei der Ablage ist.
            foreach (var entry in zip.Entries.OrderBy(e => e.FullName != ArchiveIndex.FileName))
            {
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
                yield return new StockFile(entry.FullName, entry.Length, async ct => await entry.OpenAsync(ct));
            }
        }
    }

    /// <summary>Dateien eines Ordners; Verknüpfungen führen hinaus und zählen nicht.</summary>
    public static async IAsyncEnumerable<StockFile> FromFolderAsync(string root)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint, ReturnSpecialDirectories = false };
        var index = new FileInfo(Path.Combine(root, ArchiveIndex.FileName));
        if (index.Exists) yield return Item(index); // zuerst, wie beim ZIP
        var open = new Queue<DirectoryInfo>([new DirectoryInfo(root)]);
        while (open.TryDequeue(out var folder))
        {
            foreach (var child in folder.EnumerateDirectories("*", options).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)) open.Enqueue(child);
            foreach (var file in folder.EnumerateFiles("*", options).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                await Task.Yield();
                if (Item(file) is var item && item.Path != ArchiveIndex.FileName) yield return item;
            }
        }

        StockFile Item(FileInfo file) =>
            new(Path.GetRelativePath(root, file.FullName).Replace('\\', '/'), file.Length, _ => Task.FromResult<Stream>(new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)));
    }

    /// <summary>Pfad, den die Ablage annimmt.</summary>
    public static bool IsLibraryPath(string path)
    {
        var validation = new Validation();
        foreach (var part in path.Split('/')) LibraryNames.Check(validation, "path", part);
        return validation.Ok && path.Count(c => c == '/') <= LibraryTree.MaxDepth;
    }

    /// <summary>Inhalt oder <c>null</c>, wenn er größer ist als erlaubt.</summary>
    private static async Task<byte[]?> ReadAsync(StockFile file, long max, CancellationToken ct)
    {
        await using var stream = await file.Open(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
