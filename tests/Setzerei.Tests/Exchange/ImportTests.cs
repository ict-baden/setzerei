// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text;
using Plakette.Core.Data;
using Plakette.Core.Library;
using Plakette.Core.Model;
using Plakette.Core.Printing;
using Plakette.Core.Settings;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Exchange;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;
using Setzerei.Tests.Library;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.Exchange;

/// <summary>Bestände aus Plakette und Archive der Setzerei: einsammeln, prüfen, Pfade umstellen, übernehmen.</summary>
public sealed class ImportTests
{
    [Fact]
    public async Task An_unexpected_error_ends_the_check_and_it_can_be_repeated()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var imports = server.Get<ImportService>();
        var import = await imports.CreateAsync(server.System, new ImportCreate { Name = "Bestand" });
        await UploadAsync(server, import.Id, "Notiz.txt", [65]);
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE exchange_import_items SET kind = 'unbekannt' WHERE import_id = @Id", new { import.Id }));
        await imports.CheckAsync(server.System, import.Id);
        ImportItem now;
        var patience = 600;
        while ((now = await imports.GetAsync(server.System, import.Id)).State == ImportState.Checking && patience-- > 0) await Task.Delay(50);
        Assert.Equal((ImportState.Failed, CommonErrors.Internal.Code), (now.State, now.Error?.Code));
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE exchange_import_items SET kind = 'file' WHERE import_id = @Id", new { import.Id }));
        await imports.StartAsync(server.System, import.Id, now.Version);
        Assert.Equal(0, (await WaitAsync(server, import.Id, ImportState.Ready)).Summary!.Errors);
    }

    [DbTheory]
    public async Task Stock_with_absolute_paths_is_checked_and_imported(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var stock = new Stock()
            .Add("Etiketten/Versand/Paket.plakette", Samples.Template(change: l => Image(l, @"C:\Etiketten\Bilder\logo.png")))
            .Add("Etiketten/Artikel.plakette", Samples.Template(change: l => { Image(l, "Bilder/logo.png"); Image(l, @"\\server\alt\fehlt.png"); }))
            .Add("Etiketten/Bilder/logo.png", Samples.Png())
            .Add("Etiketten/Daten/artikel.csv", Samples.Text("nr;name\n1;Mutter\n"))
            .Add("Etiketten/kaputt.plakette", Samples.Text("{ nicht lesbar"))
            .Add("Etiketten/liesmich.exe", [1, 2, 3])
            .Add("Etiketten/Thumbs.db", [1])
            .Add("einstellungen.json", Settings(new PlaketteSettings
            {
                PicturesFolder = @"C:\Etiketten\Bilder", GlobalVariablesPath = @"\\server\plakette\Firmendaten.json",
                Printers =
                [
                    new PrinterDefinition("a", "Packplatz 1", PrinterKind.Network, "127.0.0.1:9100", 300),
                    new PrinterDefinition("b", "Waage", PrinterKind.Serial, "COM3"),
                    new PrinterDefinition("c", "Versand", PrinterKind.Group, "") { Members = ["a"] },
                ],
            }))
            .Add("Firmendaten.json", VariableFile.Write([new GlobalVariable { Name = "Firma", Value = "Muster GmbH" }]));
        var imports = server.Get<ImportService>();
        var import = await imports.CreateAsync(server.System, new ImportCreate { Name = "Bestand Halle 1", Options = new StockOptions { TargetFolderId = await server.FolderAsync("Alt") } });
        await UploadAsync(server, import.Id, "bestand.zip", stock.Zip());

        var ready = await CheckAsync(server, import.Id);
        var summary = ready.Summary!;
        Assert.Equal((3, 3, 3, 1, 3), (summary.Templates, summary.Files, summary.Printers, summary.Variables, summary.Errors)); // kaputt, exe, Waage
        Assert.Equal(2, summary.Rewritten); // Paket und Artikel
        Assert.Equal([@"\\server\alt\fehlt.png"], summary.Missing.Select(m => m.Path));
        var items = await EntriesAsync(server, import.Id);
        var parcel = items.Single(i => i.Name == "Paket.plakette");
        Assert.Equal(new PathChange(@"C:\Etiketten\Bilder\logo.png", "../Bilder/logo.png", true), Assert.Single(parcel.Paths));
        Assert.Equal((ImportSeverity.Ok, ImportItemState.Pending), (parcel.Severity, parcel.State));
        Assert.Equal("exchange.issue.typeNotAllowed", items.Single(i => i.Name == "liesmich.exe").Issues[0].Key);
        Assert.Equal("exchange.issue.printerSerial", items.Single(i => i.Name == "Waage").Issues[0].Key);

        var done = await RunAsync(server, import.Id, ImportState.Done);
        Assert.Equal((0, 0), (done.Failed, done.Skipped));
        Assert.Empty(await IssuesAsync(server, "Alt/Etiketten/Versand/Paket.plakette"));
        Assert.Equal(["library.issue.fileMissing"], await IssuesAsync(server, "Alt/Etiketten/Artikel.plakette"));
        var printers = (await server.Get<PrinterService>().ListAsync(server.System, new ListQuery())).Items;
        Assert.Equal(["Packplatz 1", "Versand"], printers.Select(p => p.Name).Order());
        Assert.All(printers, p => Assert.False(p.Enabled)); // niemand druckt versehentlich
        Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<int>("SELECT COUNT(*) FROM exchange_import_items WHERE content_sha256 IS NOT NULL")));

        // Noch einmal derselbe Bestand: nichts doppelt.
        var again = await imports.CreateAsync(server.System, new ImportCreate { Options = import.Options with { Existing = ExistingFiles.Rename } });
        await UploadAsync(server, again.Id, "bestand.zip", stock.Zip());
        Assert.Equal((0, 4), ((await CheckAsync(server, again.Id)).Summary!.Existing, (await imports.GetAsync(server.System, again.Id)).Summary!.Same));
        Assert.Equal((7, 7), await CountsAsync(server, again.Id));
    }

    [DbTheory]
    public async Task Archive_carries_revisions_and_properties_to_another_server(DatabaseKind kind)
    {
        await using var from = await SetzereiFixture.StartAsync(kind);
        var file = await from.PutAsync("Versand/Paket.plakette", Samples.Template("eins"), comment: "Erste");
        file = await from.PutAsync("Versand/Paket.plakette", Samples.Template("zwei"), conflict: UploadConflict.Revision, comment: "Zweite");
        await from.Files().UpdateAsync(from.System, file.Id, new FileInput { Description = "Für Pakete", Tags = new[] { "Versand" } }, file.Version);
        await from.PutAsync("Bilder/logo.png", Samples.Png());
        var admin = await from.SignInAsync();
        Assert.Equal("application/zip", (await admin.PostAsync("/library/export", new { all = true }).Ok()).Headers["Content-Type"]);
        var archives = from.Get<ArchiveService>();
        using var written = new MemoryStream();
        await archives.WriteAsync(await archives.PlanAsync(from.System, new ArchiveRequest { All = true }), written);
        var zip = written.ToArray();
        using (var archive = new ZipArchive(new MemoryStream(zip))) Assert.Equal(4, archive.Entries.Count); // Verzeichnis, zwei Dateien, eine ältere Fassung

        await using var to = await SetzereiFixture.StartAsync(kind);
        var imports = to.Get<ImportService>();
        var import = await imports.CreateAsync(to.System, new ImportCreate());
        await UploadAsync(to, import.Id, "ablage.zip", zip);
        var summary = (await CheckAsync(to, import.Id)).Summary!;
        Assert.NotNull(summary.Archive);
        Assert.Equal((1, 1, 1), (summary.Templates, summary.Files, summary.Versions));
        await RunAsync(to, import.Id, ImportState.Done);

        var here = await to.Files().FindAsync(to.System, "Versand/Paket.plakette");
        Assert.Equal(("Für Pakete", "Versand"), (here.Description, Assert.Single(here.Tags)));
        var origin = await to.Get<SyncService>().OriginAsync(to.System, here.Id);
        Assert.Equal(2, origin.Revisions.Count);
        Assert.Equal(file.ContentSha256, (await to.Files().GetAsync(to.System, here.Id)).ContentSha256);
    }

    [DbTheory]
    public async Task Plakette_library_brings_its_history(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var root = Path.Combine(server.Options.DataFolder, "bibliothek");
        Directory.CreateDirectory(root);
        var library = TemplateLibrary.Create(root, new LibraryUser("Greta", "PC-7"), name: "Halle 1");
        library.Add("Versand/Paket.plakette", Samples.Template("eins"), "Angelegt");
        library.Approve("Versand/Paket.plakette", 1, "passt");
        library.Commit("Versand/Paket.plakette", Samples.Template("zwei"), "Schrift größer");
        library.SetDescription("Versand/Paket.plakette", "Paketaufkleber");
        await SettingsAsync(server, new { folders = new[] { server.Options.DataFolder } });

        var imports = server.Get<ImportService>();
        await imports.CreateAsync(server.System, new ImportCreate { Way = ImportWay.Folder, Root = Path.GetTempPath() }).Throws(ExchangeErrors.FolderNotAllowed);
        await imports.CreateAsync(server.System, new ImportCreate { Way = ImportWay.Folder, Root = server.Options.DataFolder, Path = "../.." }).Throws(ExchangeErrors.FolderNotAllowed);
        Assert.Contains(await imports.PlacesAsync(server.System, server.Options.DataFolder, null), p => p is { Name: "bibliothek", Archive: false });
        var import = await imports.CreateAsync(server.System, new ImportCreate { Way = ImportWay.Folder, Root = server.Options.DataFolder, Path = "bibliothek" });
        var ready = await WaitAsync(server, import.Id, ImportState.Ready);
        Assert.Equal(("Halle 1", 1, 1), (Assert.Single(ready.Summary!.Libraries), ready.Summary.Templates, ready.Summary.Versions));
        Assert.Contains((await EntriesAsync(server, import.Id)).Single().Issues, i => i.Key == "exchange.issue.newerThanApproved");
        await RunAsync(server, import.Id, ImportState.Done);

        var file = await server.Files().FindAsync(server.System, "Versand/Paket.plakette");
        Assert.Equal(("2.0", "Paketaufkleber"), (file.Revision, file.Description));
        var origin = await server.Get<SyncService>().OriginAsync(server.System, file.Id);
        Assert.Equal(["Greta", "Greta"], origin.Revisions.Select(r => r.Author));
        Assert.Contains(origin.Revisions, r => r.Publisher == "Greta");
    }

    [DbTheory]
    public async Task Limits_rights_and_hostile_archives_are_refused(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await SettingsAsync(server, new { maxFiles = 3 });
        var imports = server.Get<ImportService>();
        var import = await imports.CreateAsync(server.System, new ImportCreate());
        await imports.UploadAsync(server.System, import.Id, "x.zip", new MemoryStream([1, 2, 3, 4])).Throws(ExchangeErrors.ArchiveInvalid);
        await UploadAsync(server, import.Id, "böse.zip", new Stock().Add("../../außen.png", Samples.Png()).Add("/etc/ab.png", Samples.Png()).Zip());
        Assert.Equal("etc/ab.png", Assert.Single(await EntriesAsync(server, import.Id)).Path); // der Weg nach draußen fällt weg, ein Schrägstrich am Anfang ist ohne Wirkung
        await imports.UploadAsync(server.System, import.Id, "viel.zip", new MemoryStream(new Stock().Add("1.png", Samples.Png()).Add("2.png", Samples.Png()).Add("3.png", Samples.Png()).Zip())).Throws(ExchangeErrors.TooMuch);

        var reader = await server.SignInWithAsync();
        await reader.GetAsync("/imports").Fails(CommonErrors.Forbidden);
        var (_, limited) = await server.AccountAsync([FolderRight.Read], [Permissions.LibraryImport]);
        await imports.CreateAsync(limited, new ImportCreate()).Throws(CommonErrors.Forbidden);
    }

    [DbTheory]
    public async Task A_missing_picture_can_be_added_after_the_check(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var import = await server.Get<ImportService>().CreateAsync(server.System, new ImportCreate());
        await UploadAsync(server, import.Id, "Etiketten/Paket.plakette", Samples.Template(change: l => Image(l, @"D:\Alt\Bilder\logo.png")));
        var path = Assert.Single((await CheckAsync(server, import.Id)).Summary!.Missing).Path;
        Assert.Equal(@"D:\Alt\Bilder\logo.png", path);

        await UploadAsync(server, import.Id, path, Samples.Png());
        Assert.Empty((await CheckAsync(server, import.Id)).Summary!.Missing);
        await RunAsync(server, import.Id, ImportState.Done);
        Assert.Empty(await IssuesAsync(server, "Etiketten/Paket.plakette"));
    }

    [DbTheory]
    public async Task An_import_can_be_stopped_continued_and_reduced(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var imports = server.Get<ImportService>();
        var import = await imports.CreateAsync(server.System, new ImportCreate { Name = "Viel" });
        var stock = new Stock();
        for (var i = 0; i < 150; i++) stock.Add($"Viel/{i:000}.txt", Samples.Text("Zeile " + i));
        await UploadAsync(server, import.Id, "viel.zip", stock.Zip());
        await CheckAsync(server, import.Id);
        var left = (await EntriesAsync(server, import.Id)).Take(2).Select(e => e.Id).ToList();
        await imports.SelectAsync(server.System, import.Id, left, false);

        await imports.StartAsync(server.System, import.Id, (await imports.GetAsync(server.System, import.Id)).Version);
        await imports.CancelAsync(server.System, import.Id);
        var stopped = await WaitAsync(server, import.Id, ImportState.Canceled);
        Assert.InRange(stopped.Done, 0, 147);
        await imports.StartAsync(server.System, import.Id, stopped.Version);
        Assert.Equal(148, (await WaitAsync(server, import.Id, ImportState.Done)).Done);
        Assert.Equal(148, await server.Db.ReadAsync(r => r.ScalarAsync<int>("SELECT COUNT(*) FROM library_files")));
        Assert.All(await EntriesAsync(server, import.Id), e => Assert.Equal(left.Contains(e.Id) ? ImportItemState.Excluded : ImportItemState.Done, e.State));
    }

    [DbTheory]
    public async Task A_folder_on_the_server_is_read_again_when_asked(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var root = Directory.CreateTempSubdirectory("setzerei-bestand-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "eins.txt"), "alt");
            await SettingsAsync(server, new { folders = new[] { root } });
            var imports = server.Get<ImportService>();
            var import = await imports.CreateAsync(server.System, new ImportCreate { Way = ImportWay.Folder, Root = root });
            import = await WaitAsync(server, import.Id, ImportState.Ready);
            Assert.Equal((1, 0), (import.Total, import.Ignored));

            await File.WriteAllTextAsync(Path.Combine(root, "eins.txt"), "neu");
            await File.WriteAllTextAsync(Path.Combine(root, "zwei.txt"), "dazu");
            await File.WriteAllTextAsync(Path.Combine(root, "desktop.ini"), "x");
            import = await CheckAsync(server, import.Id);
            Assert.Equal((2, 1), (import.Total, import.Ignored));
            import = await CheckAsync(server, import.Id);
            Assert.Equal((2, 1), (import.Total, import.Ignored)); // jedes Mal von vorn gezählt
            // Andere Einstellungen allein brauchen kein neues Einlesen.
            await File.WriteAllTextAsync(Path.Combine(root, "drei.txt"), "später");
            await imports.UpdateAsync(server.System, import.Id, new ImportChange { Options = import.Options with { TargetFolderId = await server.FolderAsync("Ziel") } }, import.Version);
            Assert.Equal(2, (await WaitAsync(server, import.Id, ImportState.Ready)).Total);
            await RunAsync(server, import.Id, ImportState.Done);
            Assert.Equal("neu", await TextAsync("Ziel/eins.txt"));
            Assert.Equal("dazu", await TextAsync("Ziel/zwei.txt"));
        }
        finally
        {
            Directory.Delete(root, true);
        }

        async Task<string> TextAsync(string path) => Encoding.UTF8.GetString((await server.Files().ContentAsync(server.System, (await server.Files().FindAsync(server.System, path)).Id, null)).Bytes);
    }

    // ---- Helfer ----

    private static async Task SettingsAsync(SetzereiFixture server, object changes)
    {
        var client = await server.SignInAsync();
        var current = await client.GetAsync("/settings/exchange.imports").Ok();
        await client.PutAsync("/settings/exchange.imports", new { version = (int)current["version"]!, value = changes }).Ok();
    }

    /// <summary>Befunde der Vorlage an ihrem Platz in der Ablage.</summary>
    private static async Task<IReadOnlyList<string>> IssuesAsync(SetzereiFixture server, string path)
    {
        var file = await server.Files().FindAsync(server.System, path);
        var content = await server.Get<IContentStore>().GetAsync(file.ContentSha256, CancellationToken.None);
        return [.. (await server.Get<ITemplateGuard>().InspectAsync(content!, file.FolderId)).Issues.Select(i => i.Key)];
    }

    private static void Image(LabelDefinition label, string path) => Samples.Add(label, new ImageItem { Name = $"Bild {label.Pages[0].Items.Count}", Path = path, X = 2, Y = 2 });

    private static byte[] Settings(PlaketteSettings settings)
    {
        var file = Path.GetTempFileName();
        try
        {
            SettingsStore.Save(settings, file);
            return File.ReadAllBytes(file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static Task<ImportItem> UploadAsync(SetzereiFixture server, string id, string path, byte[] content) => server.Get<ImportService>().UploadAsync(server.System, id, path, new MemoryStream(content));

    private static async Task<ImportItem> CheckAsync(SetzereiFixture server, string id)
    {
        await server.Get<ImportService>().CheckAsync(server.System, id);
        return await WaitAsync(server, id, ImportState.Ready);
    }

    private static async Task<ImportItem> RunAsync(SetzereiFixture server, string id, ImportState expected)
    {
        await server.Get<ImportService>().StartAsync(server.System, id, (await server.Get<ImportService>().GetAsync(server.System, id)).Version);
        return await WaitAsync(server, id, expected);
    }

    private static async Task<(int Done, int Skipped)> CountsAsync(SetzereiFixture server, string id)
    {
        var done = await RunAsync(server, id, ImportState.Done);
        return (done.Done, done.Skipped);
    }

    private static async Task<IReadOnlyList<ImportEntryItem>> EntriesAsync(SetzereiFixture server, string id) => (await server.Get<ImportService>().EntriesAsync(server.System, id, new ListQuery { Limit = 200 })).Items;

    internal static async Task<ImportItem> WaitAsync(SetzereiFixture server, string id, ImportState state)
    {
        for (var i = 0; ; i++)
        {
            var import = await server.Get<ImportService>().GetAsync(server.System, id);
            if (import.State == state) return import;
            if (import.State is ImportState.Failed or ImportState.Partial || i > 600)
                Assert.Fail($"{import.State} statt {state}: {import.Error?.Key} {SetzereiJson.Write(import.Error)} {string.Join(" / ", (await EntriesAsync(server, id)).Where(e => e.Error is not null).Select(e => e.Name + " " + SetzereiJson.Write(e.Error)))}");
            await Task.Delay(50);
        }
    }

    internal sealed class Stock
    {
        private readonly List<(string Path, byte[] Content)> _files = [];

        public Stock Add(string path, byte[] content)
        {
            _files.Add((path, content));
            return this;
        }

        public byte[] Zip()
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
            {
                foreach (var (path, content) in _files)
                {
                    using var entry = zip.CreateEntry(path).Open();
                    entry.Write(content);
                }
            }
            return stream.ToArray();
        }
    }
}
