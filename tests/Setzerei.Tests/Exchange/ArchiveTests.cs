// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Plakette.Core.Data;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Exchange;
using Setzerei.Core.Library;
using Setzerei.Core.Data;
using Setzerei.Tests.Library;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.Exchange;

/// <summary>Archive der Ablage: nichts geht verloren, und nichts darin wird ungeprüft geglaubt.</summary>
public sealed class ArchiveTests
{
    [DbTheory]
    public async Task Everything_in_a_library_comes_back(DatabaseKind kind)
    {
        await using var from = await SetzereiFixture.StartAsync(kind);
        foreach (var path in new[] { "Voll/a.txt", "Voll/.vorlage.txt", ".Intern/b.txt", "Voll/einstellungen.json", "Voll/global-variables.json", "__MACOSX/c.txt", "Voll/.setzerei/d.txt" })
            await from.PutAsync(path, Samples.Text("Inhalt von " + path));
        await from.FolderAsync("Leer/Unter");
        await from.Folders().UpdateAsync(from.System, await from.FolderAsync("Voll"), new FolderInput { Description = "Nur geprüfte Dateien", Tags = new[] { "Versand", "geprüft" } }, null);
        var zip = await ExportAsync(from);

        await using var to = await SetzereiFixture.StartAsync(kind);
        var import = await StartAsync(to, zip);
        Assert.Equal((0, 0, 7), (import.Summary!.Errors, import.Ignored, import.Summary.Files));
        Assert.Equal(["Leer", "Leer/Unter", "Voll"], (await EntriesAsync(to, import.Id)).Where(e => e.Kind == ImportKind.Folder).Select(e => e.Path).Order(StringComparer.Ordinal));
        import = await RunAsync(to, import);
        Assert.Equal((ImportState.Done, import.Total), (import.State, import.Done));
        foreach (var file in await FilesAsync(from)) Assert.Equal(file.Value, (await FilesAsync(to))[file.Key]);
        Assert.Equal((await FoldersAsync(from)).Order(StringComparer.Ordinal), (await FoldersAsync(to)).Order(StringComparer.Ordinal));
        var folder = await to.Folders().GetAsync(to.System, await to.FolderAsync("Voll"));
        Assert.Equal("Nur geprüfte Dateien", folder.Description);
        Assert.Equal(["geprüft", "Versand"], folder.Tags.Order());

        // Noch einmal dasselbe ändert nichts.
        import = await RunAsync(to, await StartAsync(to, zip));
        Assert.All(await EntriesAsync(to, import.Id), e => Assert.Equal(ImportOutcome.Unchanged, e.Outcome));
    }

    [DbTheory]
    public async Task Notes_of_an_existing_folder_change_only_when_wanted(DatabaseKind kind)
    {
        await using var from = await SetzereiFixture.StartAsync(kind);
        await from.Folders().UpdateAsync(from.System, await from.FolderAsync("Versand"), new FolderInput { Description = "Von drüben", Tags = new[] { "neu" } }, null);
        var zip = await ExportAsync(from);
        await using var to = await SetzereiFixture.StartAsync(kind);
        var id = await to.FolderAsync("Versand");
        await to.Folders().UpdateAsync(to.System, id, new FolderInput { Description = "Von hier", Tags = new[] { "alt" } }, null);

        var import = await RunAsync(to, await StartAsync(to, zip));
        Assert.Equal(ImportOutcome.Skipped, Assert.Single(await EntriesAsync(to, import.Id)).Outcome);
        Assert.Equal("Von hier", (await to.Folders().GetAsync(to.System, id)).Description);
        import = await RunAsync(to, await StartAsync(to, zip, new StockOptions { Existing = ExistingFiles.Revise }));
        Assert.Equal(ImportOutcome.Revised, Assert.Single(await EntriesAsync(to, import.Id)).Outcome);
        var folder = await to.Folders().GetAsync(to.System, id);
        Assert.Equal("Von drüben", folder.Description);
        Assert.Equal(["alt", "neu"], folder.Tags.Order());
    }

    [DbTheory]
    public async Task Skipped_and_missing_files_are_named(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var imports = server.Get<ImportService>();
        // Fremder Bestand: Beiwerk bleibt weg, steht aber im Bericht.
        var import = await imports.CreateAsync(server.System, new ImportCreate());
        await imports.UploadAsync(server.System, import.Id, "b.zip", new MemoryStream(new ImportTests.Stock().Add("a.txt", [65]).Add(".versteckt/b.txt", [66]).Add("Thumbs.db", [1]).Zip()));
        import = await imports.UploadAsync(server.System, import.Id, "__MACOSX/c.txt", new MemoryStream([1]));
        import = await imports.UploadAsync(server.System, import.Id, "__MACOSX/c.txt", new MemoryStream([1])); // zweimal zählt einmal
        Assert.Equal((1, 3), (import.Total, import.Ignored));
        Assert.Equal([".versteckt/b.txt", "Thumbs.db", "__MACOSX/c.txt"], import.IgnoredPaths);

        // Im Verzeichnis genannt, im Archiv nicht enthalten.
        await server.PutAsync("Voll/a.txt", [65]);
        await server.PutAsync("Voll/b.txt", [66]);
        var zip = Change(await ExportAsync(server), z => z.GetEntry("Voll/b.txt")!.Delete());
        import = await StartAsync(server, zip, new StockOptions { TargetFolderId = await server.FolderAsync("Ziel") });
        var missing = (await EntriesAsync(server, import.Id)).Single(e => e.Path == "Voll/b.txt");
        Assert.Equal((ImportItemState.Refused, "exchange.issue.missingInArchive"), (missing.State, Assert.Single(missing.Issues).Key));
        Assert.Equal(1, import.Summary!.Errors);
    }

    [DbTheory]
    public async Task Unpacked_files_of_an_archive_are_recognised_in_any_order(DatabaseKind kind)
    {
        await using var from = await SetzereiFixture.StartAsync(kind);
        await from.PutAsync("Voll/einstellungen.json", Samples.Text("{\"eigene\":1}"));
        await from.PutAsync("Voll/.verborgen.txt", [65]);
        await using var to = await SetzereiFixture.StartAsync(kind);
        var imports = to.Get<ImportService>();
        using var archive = new ZipArchive(new MemoryStream(await ExportAsync(from)));
        foreach (var early in new[] { true, false })
        {
            var import = await imports.CreateAsync(to.System, new ImportCreate { Options = new StockOptions { TargetFolderId = await to.FolderAsync(early ? "Früh" : "Spät") } });
            foreach (var entry in archive.Entries.OrderBy(e => e.FullName == ArchiveIndex.FileName != early))
            {
                using var stream = entry.Open();
                await imports.UploadAsync(to.System, import.Id, entry.FullName, stream);
            }
            await imports.CheckAsync(to.System, import.Id);
            import = await ImportTests.WaitAsync(to, import.Id, ImportState.Ready);
            // Kommt das Verzeichnis zuletzt, fiel die versteckte schon weg; dann steht sie als fehlend im Bericht und in der Liste der ausgelassenen.
            Assert.Equal(early ? (2, 0, 0) : (2, 1, 1), (import.Summary!.Files, import.Summary.Errors, import.Ignored));
            Assert.Contains(await EntriesAsync(to, import.Id), e => e is { Path: "Voll/einstellungen.json", Kind: ImportKind.File, State: ImportItemState.Pending });
        }
    }

    [Fact]
    public async Task Every_defect_of_an_index_is_named()
    {
        await using var server = await SetzereiFixture.StartAsync();
        await server.PutAsync("Voll/a.txt", [65]);
        await server.PutAsync("Voll/b.txt", [66]);
        var good = await ExportAsync(server);
        var imports = server.Get<ImportService>();
        await RefusedAsync(z => Write(z, "{ kaputt"), "$");
        await RefusedAsync(z => Write(z, "null"), "$");
        await RefusedAsync(z => Write(z, "[]"), "$");
        foreach (var (change, place) in new (Action<JsonObject>, string)[]
        {
            (o => o["files"] = null, "files"), (o => o["folders"] = null, "folders"), (o => o["format"] = 0, "format"), (o => (o["files"], o["folders"]) = (new JsonArray(), new JsonArray()), "files"),
            (o => o["files"]![1] = null, "files[1]"), (o => o["files"]![0]!["revisions"] = null, "files[0].revisions"), (o => o["files"]![0]!["revisions"] = new JsonArray(), "files[0].revisions"),
            (o => o["files"]![0]!["revisions"]![0] = null, "files[0].revisions[0]"), (o => o["files"]![0]!["tags"] = null, "files[0].tags"), (o => o["files"]![0]!["path"] = "../außen.txt", "files[0].path"),
            (o => o["files"]![0]!["path"] = null, "files[0].path"), (o => o["files"]![1]!["path"] = "voll/A.TXT", "files[1].path"), (o => o["files"]![0]!["revisions"]![0]!["number"] = "neueste", "files[0].revisions[0].number"),
            (o => o["files"]![0]!["revisions"]![0]!["sha256"] = "abc", "files[0].revisions[0].sha256"), (o => o["files"]![0]!["revisions"]![0]!["size"] = -1, "files[0].revisions[0].size"),
            (o => o["files"]![0]!["revisions"]!.AsArray().Add(o["files"]![0]!["revisions"]![0]!.DeepClone()), "files[0].revisions[1].number"), (o => o["files"]![0]!["description"] = new string('x', 1001), "files[0].description"),
            (o => o["folders"]!.AsArray().Add(new JsonObject { ["path"] = "Voll/a.txt" }), "files[0].path"), // Ordner und Datei am selben Platz
        })
            await RefusedAsync(z => Write(z, Edit(z, change)), place);
        Assert.Equal("exchange.archiveTooNew", (await Assert.ThrowsAsync<ApiException>(() => UploadAsync(z => Write(z, Edit(z, o => o["format"] = 99))))).Fields!["file"][0].Key);

        async Task RefusedAsync(Action<ZipArchive> change, string place)
        {
            var error = await Assert.ThrowsAsync<ApiException>(() => UploadAsync(change));
            Assert.Equal(ExchangeErrors.ArchiveInvalid.Code, error.Code);
            Assert.Contains(place, (string)error.Args!["detail"]!);
        }

        async Task UploadAsync(Action<ZipArchive> change)
        {
            var import = await imports.CreateAsync(server.System, new ImportCreate());
            try
            {
                await imports.UploadAsync(server.System, import.Id, "x.zip", new MemoryStream(Change(good, change)));
            }
            finally
            {
                await imports.DeleteAsync(server.System, import.Id);
            }
        }
    }

    [DbTheory]
    public async Task The_origin_from_an_archive_is_not_called_verified(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.PutAsync("Voll/a.txt", [65]);
        // Ein ZIP von Hand mit erfundener Freigabe.
        var zip = Change(await ExportAsync(server), z => Write(z, Edit(z, o =>
        {
            o["server"] = "Produktion";
            var revision = o["files"]![0]!["revisions"]![0]!;
            (revision["number"], revision["publisher"], revision["publishedAt"]) = ("7.0", "Leitung QS", "2020-01-01T00:00:00Z");
        })));
        var import = await StartAsync(server, zip, new StockOptions { TargetFolderId = await server.FolderAsync("Ziel") });
        await RunAsync(server, import);
        var origin = Assert.Single((await server.Get<SyncService>().OriginAsync(server.System, (await server.Files().FindAsync(server.System, "Ziel/Voll/a.txt")).Id)).Revisions);
        Assert.Equal(("import", "Produktion", "Leitung QS", false), (origin.Kind, origin.SourceName, origin.Publisher, origin.Verified));
        Assert.Equal(server.System.Actor.ToRef().Name, origin.ImportedBy!.Name);
    }

    // ---- Helfer ----

    private static async Task<byte[]> ExportAsync(SetzereiFixture server)
    {
        var archives = server.Get<ArchiveService>();
        using var written = new MemoryStream();
        await archives.WriteAsync(await archives.PlanAsync(server.System, new ArchiveRequest { All = true }), written);
        return written.ToArray();
    }

    private static byte[] Change(byte[] zip, Action<ZipArchive> change)
    {
        using var stream = new MemoryStream();
        stream.Write(zip);
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true)) change(archive);
        return stream.ToArray();
    }

    private static string Edit(ZipArchive archive, Action<JsonObject> change)
    {
        using var stream = archive.GetEntry(ArchiveIndex.FileName)!.Open();
        var index = JsonNode.Parse(stream)!.AsObject();
        change(index);
        return index.ToJsonString();
    }

    private static void Write(ZipArchive archive, string index)
    {
        archive.GetEntry(ArchiveIndex.FileName)!.Delete();
        using var stream = archive.CreateEntry(ArchiveIndex.FileName).Open();
        stream.Write(Encoding.UTF8.GetBytes(index));
    }

    /// <summary>Lädt ein Archiv hoch und wartet auf die Prüfung.</summary>
    private static async Task<ImportItem> StartAsync(SetzereiFixture server, byte[] zip, StockOptions? options = null)
    {
        var imports = server.Get<ImportService>();
        var import = await imports.CreateAsync(server.System, new ImportCreate { Options = options });
        await imports.UploadAsync(server.System, import.Id, "ablage.zip", new MemoryStream(zip));
        await imports.CheckAsync(server.System, import.Id);
        return await ImportTests.WaitAsync(server, import.Id, ImportState.Ready);
    }

    private static async Task<ImportItem> RunAsync(SetzereiFixture server, ImportItem import)
    {
        await server.Get<ImportService>().StartAsync(server.System, import.Id, import.Version);
        return await ImportTests.WaitAsync(server, import.Id, ImportState.Done);
    }

    private static async Task<IReadOnlyList<ImportEntryItem>> EntriesAsync(SetzereiFixture server, string id) =>
        [.. (await server.Get<ImportService>().EntriesAsync(server.System, id, new ListQuery { Limit = 200 })).Items.Where(e => e.State != ImportItemState.Excluded)];

    private static async Task<IReadOnlyList<string>> FoldersAsync(SetzereiFixture server) => [.. (await server.Folders().TreeAsync(server.System)).Items.Select(f => f.Path)];

    private static async Task<IReadOnlyDictionary<string, string>> FilesAsync(SetzereiFixture server)
    {
        var paths = (await server.Folders().TreeAsync(server.System)).Items.ToDictionary(f => f.Id, f => f.Path);
        return (await server.Db.ReadAsync(r => r.QueryAsync<Row>("SELECT f.folder_id, f.name, v.content_sha256 AS sha256 FROM library_files f JOIN library_revisions v ON v.id = f.latest_id WHERE f.trash_id IS NULL"))).ToDictionary(f => $"{paths[f.FolderId]}/{f.Name}", f => f.Sha256);
    }

    private sealed class Row
    {
        public string FolderId { get; set; } = "";
        public string Name { get; set; } = "";
        public string Sha256 { get; set; } = "";
    }
}
