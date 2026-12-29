// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Operations;

/// <summary>Inhaltsverzeichnis einer Sicherung (<c>manifest.json</c>).</summary>
internal sealed record BackupManifest
{
    public const int CurrentFormat = 1;

    public required int Format { get; init; }
    public required string Product { get; init; }
    public required string Version { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required string DatabaseSha256 { get; init; }
    public required long DatabaseBytes { get; init; }

    /// <summary>Kennung des Hauptschlüssels, mit dem Geheimnisse in dieser Datenbank verschlüsselt sind.</summary>
    public required string KeyId { get; init; }

    /// <summary>Der Hauptschlüssel liegt mit in der Sicherung.</summary>
    public required bool IncludesKey { get; init; }
}

/// <summary>
/// Sicherung der SQLite-Datenbank im laufenden Betrieb: ein ZIP aus Datenbankabbild und Inhaltsverzeichnis. PostgreSQL wird mit
/// seinen eigenen Werkzeugen gesichert.
/// </summary>
internal sealed class BackupService(Db db, DataFolder folder, MasterKey key, IAuditLog audit, Clock clock, ILogger<BackupService> log)
{
    private const string DatabaseEntry = "setzerei.db";
    private const string ManifestEntry = "manifest.json";
    private const string KeyEntry = MasterKey.FileName;
    internal const string AutomaticPrefix = "automatisch-";
    internal const string UpgradePrefix = "vor-aktualisierung-";
    internal const string RestorePrefix = "vor-wiederherstellung-";
    private const int KeepUpgradeBackups = 3;

    /// <summary>Sichert in eine Datei; ohne Angabe in den Ordner <c>backup</c>. Liefert den Pfad.</summary>
    public async Task<string> CreateAsync(Actor actor, string? target, bool includeKey, CancellationToken ct = default)
    {
        var path = await WriteAsync(target ?? DefaultTarget("setzerei-"), includeKey, ct);
        await audit.WriteAsync(actor, new AuditEntry("operations", "backup.created") { Details = new { file = Path.GetFileName(path), includesKey = includeKey, bytes = new FileInfo(path).Length } }, ct);
        return path;
    }

    /// <summary>Sicherung vor einer Schemaänderung; behält die letzten drei.</summary>
    public async Task BeforeUpgradeAsync(CancellationToken ct = default)
    {
        if (db.Dialect is not SqliteDialect)
        {
            log.LogWarning("Die Datenbank wird aktualisiert. PostgreSQL sichert die Setzerei nicht selbst; vor einer Aktualisierung pg_dump ausführen.");
            return;
        }
        var path = await WriteAsync(DefaultTarget(UpgradePrefix), includeKey: false, ct);
        log.LogInformation("Sicherung vor der Aktualisierung der Datenbank: {Path}", path);
        foreach (var old in Directory.GetFiles(folder.Backups, UpgradePrefix + "*.zip").OrderDescending(StringComparer.Ordinal).Skip(KeepUpgradeBackups)) File.Delete(old);
    }

    /// <summary>Datei im Ordner <c>backup</c> mit Datum und Uhrzeit im Namen.</summary>
    internal string DefaultTarget(string prefix) => Path.Combine(folder.Backups, $"{prefix}{clock.Now:yyyyMMdd-HHmmss-fff}.zip");

    private async Task<string> WriteAsync(string target, bool includeKey, CancellationToken ct)
    {
        if (db.Dialect is not SqliteDialect sqlite) throw new ConfigurationException("Diese Sicherung gibt es nur für SQLite. PostgreSQL bitte mit pg_dump sichern (docs/backup.md).");
        target = Path.GetFullPath(target);
        if (File.Exists(target)) throw new ConfigurationException($"Die Datei gibt es schon: {target}");
        DataFolder.CreatePrivateFolder(Path.GetDirectoryName(target)!);
        var copy = Path.Combine(folder.Temp, $"{Ids.New()}.db");
        var partial = target + ".teil";
        try
        {
            await sqlite.CopyToAsync(copy, ct);
            var problems = SqliteDialect.CheckFile(copy);
            if (problems.Count > 0) throw new InvalidDataException($"Die Datenbank ist beschädigt, die Sicherung wurde abgebrochen: {problems[0]}");
            var manifest = new BackupManifest
            {
                Format = BackupManifest.CurrentFormat,
                Product = ProductInfo.Name,
                Version = ProductInfo.Version,
                CreatedAt = clock.Now,
                DatabaseSha256 = await ShaAsync(copy, ct),
                DatabaseBytes = new FileInfo(copy).Length,
                KeyId = key.Id,
                IncludesKey = includeKey,
            };
            DataFolder.WritePrivateFile(partial, []); // legt die Datei mit engen Rechten an; sie enthält alle Daten
            await using (var stream = new FileStream(partial, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    await AddAsync(zip, ManifestEntry, new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(manifest, SetzereiJson.Column)), ct);
                    await using (var data = File.OpenRead(copy)) await AddAsync(zip, DatabaseEntry, data, ct);
                    if (includeKey) await AddAsync(zip, KeyEntry, new MemoryStream(key.Export()), ct);
                }
                stream.Flush(flushToDisk: true);
            }
            File.Move(partial, target);
            return target;
        }
        finally
        {
            File.Delete(copy);
            File.Delete(partial);
        }
    }

    /// <summary>
    /// Spielt eine Sicherung zurück, bevor Dienste laufen: prüft sie vollständig, legt die bisherige Datenbank beiseite und vermerkt in der
    /// neuen, dass die Module noch aufräumen müssen (<see cref="RestoreCleanupService"/>). Scheitert ein Schritt, gilt wieder der bisherige
    /// Stand. Der Aufrufer stellt sicher, dass kein Server den Ordner benutzt. Liefert Hinweise für die Konsole.
    /// </summary>
    public static async Task<RestoreResult> RestoreAsync(string file, DataFolder folder, ModuleCatalog modules, SetzereiOptions options, Clock clock, CancellationToken ct = default)
    {
        if (options.Database.Kind != DatabaseKind.Sqlite) throw new ConfigurationException("Zurückspielen geht nur für SQLite. PostgreSQL bitte mit pg_restore zurückspielen (docs/backup.md).");
        var stamp = clock.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
        var fresh = Path.Combine(folder.Temp, $"{Ids.New()}.db");
        var moved = new List<(string From, string To)>(); // für den Rückweg
        try
        {
            BackupManifest manifest;
            byte[]? keyFile = null;
            using (var zip = OpenZip(file))
            {
                manifest = await ReadManifestAsync(zip, ct);
                var database = zip.GetEntry(DatabaseEntry) ?? throw new ConfigurationException("In der Sicherung fehlt die Datenbank.");
                DataFolder.WritePrivateFile(fresh, []);
                await using (var source = await database.OpenAsync(ct))
                await using (var target = new FileStream(fresh, FileMode.Open, FileAccess.Write, FileShare.None))
                {
                    await source.CopyToAsync(target, ct);
                }
                if (manifest.IncludesKey && zip.GetEntry(KeyEntry) is { Length: > 0 and < 1024 } entry)
                {
                    await using var stream = await entry.OpenAsync(ct);
                    using var memory = new MemoryStream();
                    await stream.CopyToAsync(memory, ct);
                    keyFile = memory.ToArray();
                }
            }
            if (await ShaAsync(fresh, ct) != manifest.DatabaseSha256) throw new ConfigurationException("Die Sicherung ist beschädigt: Die Prüfsumme der Datenbank stimmt nicht.");
            var problems = SqliteDialect.CheckFile(fresh);
            if (problems.Count > 0) throw new ConfigurationException($"Die Datenbank in der Sicherung ist beschädigt: {problems[0]}");
            var marker = new RestoreMarker(Ids.New(), clock.Now, Path.GetFileName(file), manifest.CreatedAt, manifest.Version);
            Prepare(fresh, modules, marker);

            var notes = new List<string>();
            var current = folder.Path(DatabaseOptions.SqliteFileName);
            var kept = Path.Combine(folder.Backups, $"{RestorePrefix}{stamp}.db");
            DataFolder.CreatePrivateFolder(folder.Backups);
            // Zuerst das Schreibprotokoll und jede Datei für sich: Bliebe ein fremdes „-wal“ liegen, spielte SQLite es in die neue Datenbank ein.
            foreach (var suffix in SqliteDialect.SideFiles.Append(""))
            {
                if (File.Exists(current + suffix)) Move(current + suffix, kept + suffix);
            }
            if (moved.Count > 0) notes.Add($"Bisherige Datenbank aufgehoben: {kept}");
            if (SqliteDialect.SideFiles.Append("").FirstOrDefault(s => File.Exists(current + s)) is { } left) throw new IOException($"Diese Datei ließ sich nicht beiseitelegen: {current + left}");
            Move(fresh, current);
            if (keyFile is not null && string.IsNullOrWhiteSpace(options.MasterKey))
            {
                var keyPath = folder.Path(MasterKey.FileName);
                if (File.Exists(keyPath))
                {
                    if (!File.ReadAllBytes(keyPath).AsSpan().SequenceEqual(keyFile))
                    {
                        var keptKey = Path.Combine(folder.Backups, $"{MasterKey.FileName}-vor-wiederherstellung-{stamp}");
                        Move(keyPath, keptKey);
                        notes.Add($"Bisheriger Hauptschlüssel aufgehoben: {keptKey}");
                    }
                }
                DataFolder.WritePrivateFile(keyPath, keyFile);
            }
            CheckRestored(current, marker);
            var keyId = MasterKey.Load(options, folder).Id;
            if (keyId != manifest.KeyId)
            {
                notes.Add("Achtung: Der Hauptschlüssel passt nicht zu dieser Sicherung. Gespeicherte Geheimnisse (Mailkennwort, Datenverbindungen …) müssen neu eingegeben "
                    + $"oder die passende Datei „{MasterKey.FileName}“ muss in den Datenordner gelegt werden.");
            }
            return new RestoreResult(manifest.CreatedAt, manifest.Version, notes);
        }
        catch when (moved.Count > 0)
        {
            var current = folder.Path(DatabaseOptions.SqliteFileName);
            foreach (var suffix in SqliteDialect.SideFiles) File.Delete(current + suffix); // vom Prüfen der neuen Datenbank
            foreach (var (from, to) in Enumerable.Reverse(moved)) File.Move(to, from, overwrite: true);
            throw;
        }
        finally
        {
            File.Delete(fresh);
        }

        void Move(string from, string to)
        {
            File.Move(from, to);
            moved.Add((from, to));
        }
    }

    /// <summary>Prüft das Schema gegen dieses Programm und hinterlegt den Merker, nach dem der nächste Start aufräumt.</summary>
    private static void Prepare(string path, ModuleCatalog modules, RestoreMarker marker)
    {
        using var connection = OpenFile(path);
        var known = modules.Migrations.Select(m => (m.Module, m.Number)).ToHashSet();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT module, number FROM schema_migrations";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!known.Contains((reader.GetString(0), reader.GetInt32(1))))
                {
                    throw new ConfigurationException($"Die Sicherung stammt von einer neueren Fassung (Schema {reader.GetString(0)} {reader.GetInt32(1)}). Bitte zuerst die Setzerei aktualisieren.");
                }
            }
        }
        using var mark = connection.CreateCommand();
        mark.CommandText = "INSERT INTO server_values (name, value, updated_at) VALUES ($name, $value, $at) ON CONFLICT (name) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at";
        mark.Parameters.AddWithValue("$name", RestoreMarker.Name);
        mark.Parameters.AddWithValue("$value", SetzereiJson.Write(marker));
        mark.Parameters.AddWithValue("$at", marker.At.ToUnixTimeMilliseconds());
        mark.ExecuteNonQuery();
    }

    /// <summary>Öffnet die eingesetzte Datenbank und sucht den Merker: Nur dann ist sie wirklich die aus der Sicherung.</summary>
    private static void CheckRestored(string path, RestoreMarker marker)
    {
        string? found;
        using (var connection = OpenFile(path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT value FROM server_values WHERE name = $name";
            command.Parameters.AddWithValue("$name", RestoreMarker.Name);
            found = command.ExecuteScalar() as string;
        }
        var problems = SqliteDialect.CheckFile(path);
        if (problems.Count > 0 || SetzereiJson.Read<RestoreMarker>(found)?.Id != marker.Id)
        {
            throw new ConfigurationException("Die eingesetzte Datenbank entspricht nicht der Sicherung. Der bisherige Stand gilt weiter; bitte prüfen, ob ein anderes Programm den Datenordner benutzt.");
        }
    }

    private static SqliteConnection OpenFile(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static ZipArchive OpenZip(string file)
    {
        if (!File.Exists(file)) throw new ConfigurationException($"Die Sicherung gibt es nicht: {file}");
        try
        {
            return ZipFile.OpenRead(file);
        }
        catch (InvalidDataException)
        {
            throw new ConfigurationException("Die Datei ist keine Sicherung der Setzerei oder unvollständig.");
        }
    }

    private static async Task<BackupManifest> ReadManifestAsync(ZipArchive zip, CancellationToken ct)
    {
        BackupManifest? manifest = null;
        if (zip.GetEntry(ManifestEntry) is { } entry)
        {
            await using var stream = await entry.OpenAsync(ct);
            try
            {
                manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(stream, SetzereiJson.Column, ct);
            }
            catch (JsonException)
            {
                // unten gemeldet
            }
        }
        if (manifest is null || manifest.Product != ProductInfo.Name) throw new ConfigurationException("Die Datei ist keine Sicherung der Setzerei.");
        if (manifest.Format != BackupManifest.CurrentFormat) throw new ConfigurationException($"Die Sicherung hat ein neueres Format ({manifest.Format}). Bitte zuerst die Setzerei aktualisieren.");
        return manifest;
    }

    private static async Task AddAsync(ZipArchive zip, string name, Stream content, CancellationToken ct)
    {
        await using var target = await zip.CreateEntry(name, CompressionLevel.Fastest).OpenAsync(ct);
        await content.CopyToAsync(target, ct);
    }

    private static async Task<string> ShaAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }
}

/// <summary>Ergebnis einer Wiederherstellung.</summary>
internal sealed record RestoreResult(DateTimeOffset CreatedAt, string Version, IReadOnlyList<string> Notes);
