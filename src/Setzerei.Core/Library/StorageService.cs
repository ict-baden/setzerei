// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Bereich, der Inhalte im Speicher belegt.</summary>
/// <param name="Area">Tabelle, aus der verwiesen wird, z. B. <c>library_revisions</c>.</param>
/// <param name="Objects">Inhalte, gleiche einmal gezählt.</param>
/// <param name="Bytes">Ihre Größe.</param>
public sealed record StorageArea(string Area, long Objects, long Bytes);

/// <summary>Ordner der obersten Ebene mit allem darunter.</summary>
/// <param name="Id">Ordner; <c>null</c> = Dateien ohne Ordner.</param>
/// <param name="Name">Name.</param>
/// <param name="Files">Dateien.</param>
/// <param name="Revisions">Revisionen.</param>
/// <param name="Bytes">Größe aller Revisionen.</param>
public sealed record StorageFolder(string? Id, string? Name, int Files, int Revisions, long Bytes);

/// <summary>Datei, deren Revisionen viel Platz belegen.</summary>
/// <param name="File">Datei.</param>
/// <param name="Path">Pfad.</param>
/// <param name="Revisions">Revisionen.</param>
/// <param name="Bytes">Größe aller Revisionen.</param>
public sealed record StorageFile(NamedRef File, string Path, int Revisions, long Bytes);

/// <summary>Geltende Aufbewahrung.</summary>
/// <param name="Section">Bereich der Einstellungen.</param>
/// <param name="Field">Feld.</param>
/// <param name="Days">Tage; 0 = unbegrenzt.</param>
/// <param name="Editable">Der Handelnde darf sie ändern.</param>
public sealed record StorageRetention(string Section, string Field, int Days, bool Editable);

/// <summary>Speicherübersicht.</summary>
public sealed record StorageOverview
{
    /// <summary><c>sqlite</c> oder <c>postgresql</c>.</summary>
    public required string Database { get; init; }

    /// <summary>Größe der Datenbank; leer, solange die erste Messung läuft.</summary>
    public long? DatabaseBytes { get; init; }

    /// <summary>Freier Platz am Datenordner.</summary>
    public long? FreeBytes { get; init; }

    /// <summary>Sicherungen im Datenordner.</summary>
    public required int Backups { get; init; }

    /// <summary>Ihre Größe.</summary>
    public required long BackupBytes { get; init; }

    /// <summary>Protokolldateien im Datenordner.</summary>
    public required long LogBytes { get; init; }

    /// <summary>Ablage und Inhaltsspeicher.</summary>
    public required LibraryUsage Library { get; init; }

    /// <summary>In den letzten 30 Tagen dazugekommene Revisionen in Byte.</summary>
    public required long AddedBytes { get; init; }

    /// <summary>Bereiche, größte zuerst.</summary>
    public required IReadOnlyList<StorageArea> Areas { get; init; }

    /// <summary>Größte Ordner der obersten Ebene.</summary>
    public required IReadOnlyList<StorageFolder> Folders { get; init; }

    /// <summary>Größte Dateien.</summary>
    public required IReadOnlyList<StorageFile> Files { get; init; }

    /// <summary>Geltende Aufbewahrung.</summary>
    public required IReadOnlyList<StorageRetention> Retention { get; init; }

    /// <summary>Regel für Entwürfe; <c>keep = 0</c>, wenn der Server nichts von selbst entfernt.</summary>
    public required DraftRule Drafts { get; init; }
}

/// <summary>Sagt, wovon der Speicher voll ist und wie lange was bleibt. Zählt alles, unabhängig von Ordnerrechten.</summary>
internal sealed class StorageService(
    Db db, DataFolder folder, DatabaseSize databaseSize, LibraryOverview library, LibraryTrees trees, SettingsService settings, Clock clock, IEnumerable<ContentReference> references)
{
    private const int Top = 10;

    public async Task<StorageOverview> GetAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsStorage);
        var usage = await library.UsageAsync(access, ct);
        var size = await databaseSize.GetAsync(ct);
        var (backups, logs) = await Task.Run(() => (Measure(folder.Backups), Measure(folder.Logs)), ct);
        var rule = await settings.GetAsync<LibrarySettings>(ct);
        var retention = await settings.RetentionAsync(ct);
        return await db.ReadAsync(async r =>
        {
            var tree = await trees.GetAsync(r);
            var areas = new List<StorageArea>();
            foreach (var table in references.GroupBy(c => c.Table).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                // Namen aus der Anmeldung der Module, nie aus einer Anfrage; der Inhaltsspeicher prüft sie beim Start.
                var used = string.Join(" UNION ", table.Select(c => $"SELECT {c.Column} AS sha FROM {c.Table} WHERE {c.Column} IS NOT NULL"));
                var row = await r.FirstAsync<Counted>($"SELECT COUNT(*) AS objects, CAST(COALESCE(SUM(c.size), 0) AS BIGINT) AS bytes FROM content c JOIN ({used}) u ON u.sha = c.sha256");
                if (row is { Objects: > 0 }) areas.Add(new StorageArea(table.Key, row.Objects, row.Bytes));
            }
            var folders = await r.QueryAsync<FolderSum>(
                "SELECT f.folder_id, COUNT(DISTINCT f.id) AS files, COUNT(*) AS revisions, CAST(SUM(v.size) AS BIGINT) AS bytes FROM library_files f JOIN library_revisions v ON v.file_id = f.id WHERE f.trash_id IS NULL GROUP BY f.folder_id");
            var files = await r.QueryAsync<FileSum>(
                "SELECT f.id, f.name, f.folder_id, COUNT(*) AS revisions, CAST(SUM(v.size) AS BIGINT) AS bytes FROM library_files f JOIN library_revisions v ON v.file_id = f.id WHERE f.trash_id IS NULL GROUP BY f.id, f.name, f.folder_id ORDER BY bytes DESC, f.id LIMIT @Top", new { Top });
            var added = await r.ScalarAsync<long>("SELECT CAST(COALESCE(SUM(size), 0) AS BIGINT) FROM library_revisions WHERE created_at >= @since", new { since = clock.UnixMs - 30L * 86_400_000 });
            return new StorageOverview
            {
                Database = r.Dialect.Kind == DatabaseKind.Sqlite ? "sqlite" : "postgresql", DatabaseBytes = size, FreeBytes = FoundationNotices.FreeBytes(folder.Root), Backups = backups.Files, BackupBytes = backups.Bytes, LogBytes = logs.Bytes, Library = usage, AddedBytes = added,
                Areas = [.. areas.OrderByDescending(a => a.Bytes)],
                Folders =
                [
                    .. folders.GroupBy(f => f.FolderId is null ? null : tree.Up(f.FolderId).LastOrDefault()?.Id).Select(g => new StorageFolder(g.Key, g.Key is null ? null : tree.Find(g.Key)?.Name, g.Sum(f => (int)f.Files), g.Sum(f => (int)f.Revisions), g.Sum(f => f.Bytes)))
                        .OrderByDescending(f => f.Bytes).Take(Top),
                ],
                Files = [.. files.Select(f => new StorageFile(new NamedRef(f.Id, f.Name), tree.PathOf(f.FolderId, f.Name), (int)f.Revisions, f.Bytes))],
                Retention = [.. retention.Select(x => new StorageRetention(x.Section.Key, x.Field, x.Days, access.Has(x.Section.Permission)))], Drafts = new DraftRule { Keep = rule.KeepDrafts, Days = rule.DraftDays },
            };
        }, ct);
    }

    private static (int Files, long Bytes) Measure(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return (0, 0);
            var files = new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).ToList();
            return (files.Count, files.Sum(LengthOf));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, 0); // gerade gelöscht oder umbenannt
        }
    }

    /// <summary>
    /// Wahre Länge einer Datei. Unter Windows kennt das Verzeichnis von einer, in die gerade geschrieben wird, nur den Stand von ihrem Öffnen – beim Protokoll
    /// des Tages 0. Deshalb die Datei selbst fragen; lässt sie sich nicht öffnen, gilt das Verzeichnis.
    /// </summary>
    private static long LengthOf(FileInfo file)
    {
        try
        {
            using var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return RandomAccess.GetLength(handle);
        }
        catch (FileNotFoundException) { return 0; } // gerade gelöscht
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return file.Length; }
    }

    private sealed class Counted
    {
        public long Objects { get; set; }
        public long Bytes { get; set; }
    }

    private sealed class FolderSum
    {
        public string? FolderId { get; set; }
        public long Files { get; set; }
        public long Revisions { get; set; }
        public long Bytes { get; set; }
    }

    private sealed class FileSum
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? FolderId { get; set; }
        public long Revisions { get; set; }
        public long Bytes { get; set; }
    }
}
