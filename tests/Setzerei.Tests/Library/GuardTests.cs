// SPDX-License-Identifier: MIT
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Data;
using Plakette.Core.Data.Databases;
using Plakette.Core.Devices.Serial;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;
using SkiaSharp;
using DatabaseKind = Plakette.Core.Data.DatabaseKind;

namespace Setzerei.Tests.Library;

/// <summary>
/// Kein Weg führt aus einer Vorlage zu Dateien, Datenbanken, Netz oder Programmen des Servers – je Weg ein Test. Die „geheime“ Datei liegt
/// wirklich im Dateisystem: Ein Test, der nur das Fehlen prüft, würde auch bestehen, wenn die Vorlage sie lesen könnte.
/// </summary>
public sealed class GuardTests : IAsyncLifetime
{
    private const string Secret = "GEHEIM-0815";
    private readonly TempFolder _outside = new();
    private readonly FakeConnections _connections = new(new DataConnectionInfo("con-1", "Artikelstamm", "postgreSql", true), new DataConnectionInfo("con-2", "Alt", "postgreSql", false));
    private SetzereiFixture _server = null!;
    private string _secretFile = "";
    private string _secretImage = "";

    public async Task InitializeAsync()
    {
        _server = await SetzereiFixture.StartAsync(services: s => s.AddSingleton<IDataConnections>(_connections).AddSingleton<IGlobalVariables>(new FakeGlobals(new GlobalVariable { Name = "Charge", Value = "77" })));
        _secretFile = Path.Combine(_outside.Path, "geheim.txt");
        _secretImage = Path.Combine(_outside.Path, "geheim.png");
        await File.WriteAllTextAsync(_secretFile, Secret);
        await File.WriteAllBytesAsync(_secretImage, Samples.Png(SKColors.Black));
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _outside.Dispose();
    }

    /// <summary>Schreibweisen, mit denen eine Vorlage aus der Ablage hinauszeigen könnte.</summary>
    private IEnumerable<string> OutsidePaths(string file)
    {
        yield return file;
        yield return file.Replace('\\', '/');
        yield return new Uri(file).AbsoluteUri;
        yield return @"\\127.0.0.1\C$\" + file[3..];
        yield return "//127.0.0.1/freigabe/datei.txt";
        yield return @"\\?\" + file;
        yield return @"\\.\" + file;
        yield return "/etc/passwd";
        yield return "~/.ssh/id_rsa";
        yield return "../../../../../../../../../../" + file[3..].Replace('\\', '/');
        yield return "bilder/../../" + Path.GetFileName(file);
        yield return "http://127.0.0.1:9/x.png";
        yield return "logo.png:geheim";
    }

    // ---- Bilder ----

    [Fact]
    public async Task Image_paths_outside_the_library_are_refused_on_upload_preview_and_print()
    {
        foreach (var path in OutsidePaths(_secretImage)) await RefusedAsync(Image(path), "library.issue.pathOutside", path);
    }

    [Fact]
    public async Task Background_paths_outside_the_library_are_refused()
    {
        foreach (var path in OutsidePaths(_secretImage)) await RefusedAsync(Samples.Template(change: l => l.Setup.Background = new LabelBackground { ImagePath = path, Print = true }), "library.issue.pathOutside", path);
    }

    [Fact]
    public async Task Images_nested_in_groups_and_tables_are_checked_too()
    {
        var group = Samples.Template(change: l => Samples.Add(l, new Plakette.Core.Model.GroupItem { Name = "Gruppe", Items = [new ImageItem { Name = "Bild", Path = _secretImage }] }));
        await RefusedAsync(group, "library.issue.pathOutside", "Gruppe");
        var page = Samples.Template(change: l => l.Pages.Add(new LabelPage { Id = "page-2", Side = PageSide.Back, Items = [new ImageItem { Name = "Bild", Path = _secretImage }] }));
        await RefusedAsync(page, "library.issue.pathOutside", "Rückseite");
    }

    [Fact]
    public async Task Image_paths_from_values_never_leave_the_library()
    {
        await _server.PutAsync("Test/logo.png", Samples.Png(SKColors.Black));
        var template = await StoreAsync(Image("{Datei}", variable: "Datei"));
        Assert.True(IsFilled(await DrawAsync(template, ("Datei", "logo.png"))));
        foreach (var path in OutsidePaths(_secretImage)) Assert.False(IsFilled(await DrawOrEmptyAsync(template, ("Datei", path))), path);
    }

    [Fact]
    public async Task Graphics_from_functions_never_leave_the_library()
    {
        await _server.PutAsync("Test/logo.png", Samples.Png(SKColors.Black));
        var template = await StoreAsync(Samples.Template(" ", l =>
        {
            l.Variables.Add(new PromptVariable { Name = "Datei", DefaultValue = "" });
            l.Functions.Add(new FileLinkFunction { Name = "Logo", FileName = "{Datei}", Content = FileLinkContent.Graphic });
            Samples.Add(l, new ImageItem { Name = "Bild", Path = "{Logo}", X = 5, Y = 5, WidthMm = 20, HeightMm = 10 });
        }));
        Assert.True(IsFilled(await DrawAsync(template, ("Datei", "logo.png"))));
        foreach (var path in OutsidePaths(_secretImage)) Assert.False(IsFilled(await DrawOrEmptyAsync(template, ("Datei", path))), path);
    }

    [Fact]
    public async Task Fixed_start_of_a_path_from_values_may_not_lead_outside()
    {
        foreach (var path in new[] { _outside.Path + @"\{Datei}.png", "../../{Datei}", "//127.0.0.1/{Datei}", "http://127.0.0.1:9/{Datei}", "C:{Datei}" }) await RefusedAsync(Image(path, variable: "Datei"), "library.issue.pathOutside", path);
        await RefusedAsync(FileLink(_outside.Path + @"\{Datei}.txt"), "library.issue.pathOutside", "Textdatei");
    }

    [Fact]
    public async Task Values_may_carry_the_image_itself()
    {
        var template = await StoreAsync(Image("{Datei}", variable: "Datei"));
        var data = Convert.ToBase64String(Samples.Png(SKColors.Black));
        Assert.True(IsFilled(await DrawAsync(template, ("Datei", "data:image/png;base64," + data))));
        Assert.True(IsFilled(await DrawAsync(template, ("Datei", data))));
    }

    [Fact]
    public async Task Vector_images_cannot_load_anything()
    {
        var uri = new Uri(_secretImage).AbsoluteUri;
        string Svg(string start, string content) => $"""{start}<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" width="100" height="100">{content}</svg>""";
        TemplateFile template;
        foreach (var svg in new[]
        {
            Svg("", $"""<image href="{uri}" xlink:href="{uri}" width="100" height="100"/>"""),
            Svg("", $"""<image href="{_secretImage}" width="100" height="100"/>"""),
            Svg("", $"""<use href="{uri}#a"/><rect width="100" height="100" style="fill:url({uri})"/>"""),
            Svg("", $"""<style>@import url({uri}); @font-face [ src: url({uri}) ]</style><foreignObject width="100" height="100"><img xmlns="http://www.w3.org/1999/xhtml" src="{uri}"/></foreignObject>"""),
            Svg($"""<!DOCTYPE svg [<!ENTITY e SYSTEM "{new Uri(_secretFile).AbsoluteUri}">]>""", """<text x="5" y="50" font-size="300" font-weight="bold">&e;</text>"""),
        })
        {
            template = await StoreAsync(Samples.Template(" ", l => Samples.Add(l, new ImageItem { Name = "Bild", ImageBase64 = Convert.ToBase64String(Samples.Text(svg)), WidthMm = 25, HeightMm = 25 })));
            Assert.False(IsFilled(await DrawOrEmptyAsync(template)), svg);
        }
        // Gegenprobe: Was in der Datei selbst steht, wird gezeichnet.
        template = await StoreAsync(Samples.Template(" ", l => Samples.Add(l, new ImageItem { Name = "Bild", ImageBase64 = Convert.ToBase64String(Samples.Text(Svg("", """<rect width="100" height="100"/>"""))), WidthMm = 25, HeightMm = 25 })));
        Assert.True(IsFilled(await DrawAsync(template)));
    }

    [Fact]
    public async Task Tracing_images_are_dropped()
    {
        using var guarded = await OpenAsync(await StoreAsync(Samples.Template(change: l => Samples.Add(l, new TracingImageItem { Name = "Vorlage", Path = _secretImage }))));
        Assert.All(ItemTree.All(guarded.Document).Select(i => i.Item).OfType<TracingImageItem>(), i => Assert.Null(i.Path));
    }

    // ---- Textdateien ----

    [Fact]
    public async Task Linked_files_outside_the_library_are_refused_or_stay_unread()
    {
        foreach (var path in OutsidePaths(_secretFile))
        {
            var content = FileLink(path);
            Assert.True((await Guard.InspectAsync(content, null)).Blocked, path);
            var (value, error) = await ReadAsync(await StoreAsync(FileLink("{Datei}")), "Inhalt", ("Datei", path));
            Assert.True(value is not Secret && (error is not null || string.IsNullOrEmpty(value)), $"{path} → {value}");
            Assert.DoesNotContain(Secret, value ?? "");
        }
    }

    [Fact]
    public async Task Errors_do_not_reveal_inner_paths()
    {
        var template = await StoreAsync(FileLink("{Datei}"));
        using var guarded = await OpenAsync(template);
        var (_, error) = Read(guarded, "Inhalt", ("Datei", "fehlt.txt"));
        Assert.NotNull(error);
        var clean = guarded.CleanMessage(error);
        Assert.DoesNotContain("setzerei-ablage", clean);
        Assert.Contains("fehlt.txt", clean);
        var failure = await Assert.ThrowsAsync<ApiException>(() => _server.Get<PreviewRenderer>().RenderAsync(_server.System, new PreviewRequest { Template = template, Values = new Dictionary<string, string> { ["Datei"] = "fehlt.txt" } }, strict: true, default));
        Assert.DoesNotContain("setzerei-ablage", string.Concat(failure.Fields!.SelectMany(f => f.Value).SelectMany(v => v.Args!.Values)));
    }

    [Fact]
    public async Task Files_of_the_library_are_read_relative_to_the_template()
    {
        await _server.PutAsync("Test/texte/007.txt", Samples.Text("Bond"));
        await _server.PutAsync("Allgemein/hinweis.txt", Samples.Text("Bitte trocken lagern"));
        Assert.Equal("Bond", (await ReadAsync(await StoreAsync(FileLink("texte/{Datei}.txt")), "Inhalt", ("Datei", "007"))).Value);
        Assert.Equal("Bond", (await ReadAsync(await StoreAsync(FileLink(@"texte\007.txt")), "Inhalt")).Value);
        Assert.Equal("Bitte trocken lagern", (await ReadAsync(await StoreAsync(FileLink("../Allgemein/{Datei}")), "Inhalt", ("Datei", "hinweis.txt"))).Value);
        Assert.Equal("Bitte trocken lagern", (await ReadAsync(await StoreAsync(FileLink("../Allgemein/hinweis.txt")), "Inhalt")).Value);
    }

    [Fact]
    public async Task Files_are_read_with_the_rights_of_whoever_prints()
    {
        await _server.PutAsync("Personal/gehalt.txt", Samples.Text(Secret));
        await _server.PutAsync("Personal/foto.png", Samples.Png(SKColors.Black));
        var personal = await _server.FolderAsync("Personal");
        var text = await StoreAsync(FileLink("../Personal/{Datei}"));
        var image = await StoreAsync(Image("../Personal/foto.png"));
        Assert.Equal(Secret, (await ReadAsync(text, "Inhalt", ("Datei", "gehalt.txt"))).Value);

        var reader = await _server.AccessAsync(Samples.Reader, (personal, []));
        using var guarded = await Guard.OpenAsync(reader, text, TemplateUse.Print);
        Assert.Null(Read(guarded, "Inhalt", ("Datei", "gehalt.txt")).Value);
        var refused = await Guard.OpenAsync(reader, image, TemplateUse.Print).Throws(LibraryErrors.TemplateInvalid);
        Assert.Equal("library.issue.fileMissing", Assert.Single(refused.Fields!["template"]).Key);
        // In der Vorschau fehlt das Bild einfach.
        Assert.False(IsFilled((await _server.Get<IPreviewRenderer>().RenderAsync(reader, new PreviewRequest { Template = image })).Png));
    }

    // ---- Datenbanken ----

    [Fact]
    public async Task Database_targets_of_the_template_are_refused()
    {
        foreach (var kind in Enum.GetValues<DatabaseKind>().Except([DatabaseKind.Csv, DatabaseKind.Excel, DatabaseKind.Sqlite, DatabaseKind.Dbase]))
        {
            var content = Database(kind, new DatabaseConnection { Server = "127.0.0.1", Database = "x", Dsn = "x", FilePath = _secretFile, Parameters = new() { ["Driver"] = "x" } });
            await RefusedAsync(content, "library.issue.databaseTarget", kind.ToString());
        }
    }

    [Fact]
    public async Task Database_files_outside_the_library_are_refused()
    {
        foreach (var kind in new[] { DatabaseKind.Csv, DatabaseKind.Excel, DatabaseKind.Sqlite, DatabaseKind.Dbase })
        {
            foreach (var path in OutsidePaths(_secretFile)) await RefusedAsync(Database(kind, new DatabaseConnection { FilePath = path }), "library.issue.pathOutside", $"{kind} {path}");
        }
    }

    [Fact]
    public async Task Tables_of_the_library_are_read_from_a_private_copy()
    {
        await _server.PutAsync("Test/artikel.csv", Samples.Text("Nr,Name\n1,Schraube\n2,Mutter\n"));
        var content = Database(DatabaseKind.Csv, new DatabaseConnection { FilePath = "artikel.csv", Server = "127.0.0.1" });
        string copy;
        using (var guarded = await OpenAsync(await StoreAsync(content)))
        {
            var connection = guarded.Document.Labels[0].Databases[0].Connection;
            copy = connection.FilePath!;
            Assert.StartsWith(_server.Options.DataFolder, copy, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(copy) && connection.Server is null);
            var job = DatabaseJob.Load(guarded.Document, guarded.Databases!, new Dictionary<string, string>(), new Dictionary<string, long>(), new FixedTime(DateTimeOffset.UnixEpoch), null, default);
            Assert.Empty(job.Errors);
            Assert.Equal(2, job.LabelCount);
        }
        Assert.False(File.Exists(copy) || Directory.Exists(Path.GetDirectoryName(copy)));
    }

    [Theory]
    [InlineData("SELECT * FROM geheim")]
    [InlineData("ATTACH DATABASE '{0}' AS g")]
    [InlineData("SELECT load_extension('{0}')")]
    [InlineData("SELECT 1; ATTACH DATABASE '{0}' AS g; SELECT * FROM g.geheim")]
    [InlineData("SELECT readfile('{0}') AS Name")]
    [InlineData("SELECT writefile('{0}.neu', 'x') AS Name")]
    [InlineData("VACUUM INTO '{0}.neu'")]
    public async Task Queries_of_the_template_reach_only_the_copied_database(string query)
    {
        var secret = SqliteFile("geheim", Secret);
        var stolen = Path.Combine(_outside.Path, "aussen.db");
        await File.WriteAllBytesAsync(stolen, secret);
        await _server.PutAsync("Test/artikel.db", SqliteFile("artikel", "Schraube"));
        var sql = query.Replace("{0}", stolen, StringComparison.Ordinal);
        using var guarded = await OpenAsync(await StoreAsync(Database(DatabaseKind.Sqlite, new DatabaseConnection { FilePath = "artikel.db" }, sql)));
        var values = new List<string>();
        try
        {
            var job = DatabaseJob.Load(guarded.Document, guarded.Databases!, new Dictionary<string, string>(), new Dictionary<string, long>(), new FixedTime(DateTimeOffset.UnixEpoch), null, default);
            Assert.NotEmpty(job.Errors);
        }
        catch (DatabaseException ex)
        {
            values.Add(ex.Message);
        }
        Assert.DoesNotContain(values, v => v.Contains(Secret, StringComparison.Ordinal));
        Assert.False(File.Exists(stolen + ".neu"));
    }

    [Fact]
    public async Task Own_queries_on_library_databases_work()
    {
        await _server.PutAsync("Test/artikel.db", SqliteFile("artikel", "Schraube"));
        using var guarded = await OpenAsync(await StoreAsync(Database(DatabaseKind.Sqlite, new DatabaseConnection { FilePath = "artikel.db" }, "SELECT 1 AS Nr, Name FROM artikel")));
        var job = DatabaseJob.Load(guarded.Document, guarded.Databases!, new Dictionary<string, string>(), new Dictionary<string, long>(), new FixedTime(DateTimeOffset.UnixEpoch), null, default);
        Assert.Empty(job.Errors);
        Assert.Equal(1, job.LabelCount);
    }

    [Theory]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c) SELECT count(*) AS Name FROM c")]
    [InlineData(null)] // die endlose Abfrage steckt in einer Sicht der Datei
    public async Task Endless_queries_give_their_place_back(string? query)
    {
        await _server.PutAsync("Test/artikel.db", SqliteFile("artikel", "Schraube", endless: query is null));
        var bomb = await StoreAsync(Database(DatabaseKind.Sqlite, new DatabaseConnection { FilePath = "artikel.db", TimeoutSeconds = 1 }, query));
        using (var guarded = await OpenAsync(bomb))
        {
            var (job, timedOut) = LabelDatabases.Load(guarded.Document, guarded.Databases!, new Dictionary<string, string>(), new Dictionary<string, long>(), new FixedTime(DateTimeOffset.UnixEpoch), default);
            Assert.True(timedOut && job.Errors.Count > 0);
            using var cancel = new CancellationTokenSource(100);
            Assert.ThrowsAny<OperationCanceledException>(() => LabelDatabases.Load(guarded.Document, guarded.Databases!, new Dictionary<string, string>(), new Dictionary<string, long>(), new FixedTime(DateTimeOffset.UnixEpoch), cancel.Token));
        }
        // Mehr Vorschauen, als es Plätze gibt: Ein anderes Konto kommt sofort an die Reihe, und danach sind alle Plätze wieder frei.
        var renderer = _server.Get<PreviewRenderer>();
        var designer = await _server.AccessAsync(Samples.Editor);
        var bombs = Enumerable.Range(0, 12).Select(i => renderer.RenderAsync(designer, new PreviewRequest { Template = bomb, Values = new Dictionary<string, string> { ["Artikel"] = $"{i}" } }, strict: true, default)).ToList();
        await renderer.RenderAsync(_server.System, new PreviewRequest { Template = await StoreAsync(Samples.Template()) }).WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var render in bombs) await render.WaitAsync(TimeSpan.FromSeconds(45)).Throws(LibraryErrors.TimedOut);
        await renderer.RenderAsync(designer, new PreviewRequest { Template = await StoreAsync(Samples.Template("danach")) }).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Saved_sources_only_work_as_approved_connections()
    {
        var foreign = new DatabaseConnection { Server = "127.0.0.1", UserName = "sa", CredentialKey = "schluessel", Parameters = new() { ["ApplicationName"] = "x" } };
        byte[] Saved(string id, string name) => Samples.Template(change: l => l.Databases.Add(new DatabaseSource { Name = "Daten", Kind = DatabaseKind.PostgreSql, Connection = foreign, SavedSource = new DataSourceReference { Id = id, Name = name } }));
        var template = await StoreAsync(Saved("fremd", "Artikelstamm"));
        using (var guarded = await OpenAsync(template))
        {
            var source = guarded.Document.Labels[0].Databases[0];
            Assert.Equal("con-1", source.SavedSource!.Id);
            Assert.True(source.Connection is { Server: null, UserName: null, CredentialKey: null, Parameters.Count: 0 });
            Assert.Equal(["con-1"], _connections.Opened);
            Assert.True(guarded.ReadsOutside);
        }
        Assert.Equal(1, _connections.Closed);
        await FailsAsync(Saved("", "Unbekannt"), "library.issue.connectionMissing");
        await FailsAsync(Saved("con-2", ""), "library.issue.connectionDisabled");
    }

    // ---- Programme, Geräte, Ausgabe ----

    [Fact]
    public async Task Forms_actions_serial_ports_and_print_to_file_are_removed()
    {
        var action = new FormAction { Type = "runProgram", Id = "a", Name = "Start" };
        var label = new LabelDefinition { PrintFormId = "form-1", StoreFormId = "form-1" };
        label.Setup.Print.OutputFile = Path.Combine(_outside.Path, "ausgabe.prn");
        label.Setup.Print.AppendToFile = true;
        label.Variables.Add(new PromptVariable { Name = "Waage", OnChange = [action], SerialInput = new SerialInputSettings { Port = new SerialPortSettings { PortName = "COM1" } } });
        var document = new LabelDocument { Labels = [label], StartFormId = "form-1", Forms = [new FormDefinition { Id = "form-1", Name = "Start", Databases = [new DatabaseSource { Kind = DatabaseKind.PostgreSql, Connection = new DatabaseConnection { Server = "127.0.0.1" } }] }] };
        using var guarded = await OpenAsync(await StoreAsync(Samples.Bytes(document)));
        var result = guarded.Document;
        Assert.Empty(result.Forms);
        Assert.Null(result.StartFormId);
        Assert.Null(result.Labels[0].PrintFormId ?? result.Labels[0].StoreFormId);
        Assert.Null(result.Labels[0].Setup.Print.OutputFile);
        Assert.False(result.Labels[0].Setup.Print.AppendToFile);
        Assert.True(result.Labels[0].Variables.OfType<PromptVariable>().Single() is { SerialInput: null, OnChange.Count: 0 });
    }

    // ---- Grenzen ----

    [Fact]
    public async Task Broken_and_oversized_templates_are_refused()
    {
        await RefusedAsync(Samples.Text("{ kein json"), "library.issue.unreadable", "kein JSON");
        await RefusedAsync([0xFF, 0xFE, 0x00, 0x01], "library.issue.unreadable", "keine Zeichen");
        await RefusedAsync(Samples.Bytes(new LabelDocument { Labels = [.. Enumerable.Range(0, 101).Select(_ => new LabelDefinition())] }), "library.issue.tooManyLabels", "Etiketten");
        await RefusedAsync(Samples.Template(change: l => l.Pages[0].Items.AddRange(Enumerable.Range(0, 10_001).Select(i => new LineItem()))), "library.issue.tooManyItems", "Objekte");
        await RefusedAsync(Samples.Template(change: l => l.Variables.AddRange(Enumerable.Range(0, 5_001).Select(i => new ConstantVariable { Name = $"v{i}" }))), "library.issue.tooManySources", "Variablen");
        await RefusedAsync(Samples.Template(change: l => l.Databases.AddRange(Enumerable.Range(0, 51).Select(i => new DatabaseSource { Name = $"d{i}" }))), "library.issue.tooManyDatabases", "Datenbanken");
        await RefusedAsync(Samples.Template(change: l => (l.Setup.Dpi, l.Setup.Layout.Columns) = (600, 100), width: 800, height: 3000), "library.issue.tooLarge", "Fläche");
    }

    [Fact]
    public async Task Deeply_nested_content_does_not_end_the_server()
    {
        var nested = """{"labels":[{"pages":[{"items":[""" + string.Concat(Enumerable.Repeat("""{"type":"group","items":[""", 20_000));
        await RefusedAsync(Samples.Text(nested), "library.issue.unreadable", "Tiefe");
    }

    [Fact]
    public async Task Missing_references_are_reported_but_can_be_stored()
    {
        var content = Samples.Template(change: l =>
        {
            Samples.Add(l, new ImageItem { Name = "Bild", Path = "fehlt.png" });
            l.Variables.Add(new GlobalVariableReference { Name = "Charge", GlobalName = "Charge" });
            l.Variables.Add(new GlobalVariableReference { Name = "Schicht", GlobalName = "Schicht" });
        });
        var report = await Guard.InspectAsync(content, null);
        Assert.False(report.Blocked);
        Assert.Contains(report.Issues, i => i.Key == "library.issue.fileMissing" && i.Severity == TemplateIssueSeverity.Error);
        Assert.Contains(report.Issues, i => i.Key == "library.issue.globalMissing" && (string?)i.Args["name"] == "Schicht");
        Assert.DoesNotContain(report.Issues, i => i.Key == "library.issue.globalMissing" && (string?)i.Args["name"] == "Charge");
        Assert.Equal([("connection", 0), ("file", 1), ("global", 2)], new[] { "connection", "file", "global" }.Select(k => (k, report.Dependencies.Count(d => d.Kind == k))));
        await FailsAsync(content, "library.issue.fileMissing");
    }

    /// <summary>Plakette ab 1.7 druckt auf Wunsch alle Etiketten einer Datei, der Server das erste: Das steht schon beim Hochladen da.</summary>
    [Fact]
    public async Task A_file_with_several_labels_says_that_only_the_first_is_printed()
    {
        var document = new LabelDocument { Labels = [.. new[] { "Vorne", "Hinten" }.Select(n => new LabelDefinition { Name = n, Setup = new LabelSetup { WidthMm = 50, HeightMm = 25 } })] };
        var report = await Guard.InspectAsync(Samples.Bytes(document), null);
        var issue = Assert.Single(report.Issues, i => i.Key == "library.issue.firstLabelOnly");
        Assert.Equal((TemplateIssueSeverity.Warning, 2, "Vorne"), (issue.Severity, (int)issue.Args["count"]!, (string)issue.Args["label"]!));
        Assert.DoesNotContain((await Guard.InspectAsync(Samples.Template(), null)).Issues, i => i.Key == "library.issue.firstLabelOnly");
    }

    /// <summary>Was der Server nicht druckt, kommt trotzdem in die Ablage und von dort zu Plakette: Auch hintere Etiketten greifen nicht nach außen.</summary>
    [Fact]
    public async Task Labels_after_the_first_are_checked_as_well()
    {
        await BlockedAsync(l => l.Pages[0].Items.Add(new ImageItem { Name = "Bild", Path = _secretImage }), "library.issue.pathOutside");
        await BlockedAsync(l => l.Setup.Background = new LabelBackground { ImagePath = _secretImage }, "library.issue.pathOutside");
        await BlockedAsync(l => l.Functions.Add(new FileLinkFunction { Name = "Text", FileName = _secretFile, Content = FileLinkContent.Text }), "library.issue.pathOutside");
        await BlockedAsync(l => l.Databases.Add(new DatabaseSource { Name = "db", Kind = DatabaseKind.PostgreSql, Connection = new DatabaseConnection { Server = "127.0.0.1" } }), "library.issue.databaseTarget");
        await BlockedAsync(l => (l.Setup.WidthMm, l.Setup.HeightMm, l.Setup.Dpi, l.Setup.Layout.Columns) = (800, 3000, 600, 100), "library.issue.tooLarge");
        var report = await Guard.InspectAsync(Two(l => l.Setup.ZplBefore = new CustomCode { Enabled = true, Code = "^XA^JUF^XZ" }), null);
        Assert.NotNull(report.PrinterCommands);

        async Task BlockedAsync(Action<LabelDefinition> change, string issue)
        {
            var content = Two(change);
            Assert.Contains((await Guard.InspectAsync(content, null)).Issues, i => i.Key == issue && i.Severity == TemplateIssueSeverity.Blocked);
            Assert.Contains((await _server.PutAsync("a.plakette", content).Throws(issue.EndsWith("tooLarge", StringComparison.Ordinal) ? LibraryErrors.TemplateInvalid : LibraryErrors.TemplateBlocked)).Fields!["template"], f => f.Key == issue);
        }

        static byte[] Two(Action<LabelDefinition> change)
        {
            var labels = new[] { "Vorne", "Hinten" }.Select(n => new LabelDefinition { Name = n, Setup = new LabelSetup { WidthMm = 50, HeightMm = 25 }, Pages = [new LabelPage()] }).ToList();
            change(labels[1]);
            return Samples.Bytes(new LabelDocument { Labels = labels });
        }
    }

    [Fact]
    public async Task Only_access_to_the_outside_is_reported_as_such()
    {
        await _server.PutAsync("a.plakette", Image(_secretImage)).Throws(LibraryErrors.TemplateBlocked);
        foreach (var content in new[] { Samples.Text("{ kein json"), Samples.Template(change: l => l.Databases.AddRange(Enumerable.Range(0, 51).Select(i => new DatabaseSource { Name = $"d{i}" }))) })
            Assert.NotEmpty((await _server.PutAsync("a.plakette", content).Throws(LibraryErrors.TemplateInvalid)).Fields!["template"]);
    }

    // ---- Eigene Druckerbefehle ----

    public static TheoryData<string> CommandPlaces => ["before", "after", "variableBefore", "variableAfter", "item", "nested", "solution"];

    [Theory]
    [MemberData(nameof(CommandPlaces))]
    public async Task New_printer_commands_need_the_right_to_send_them(string place)
    {
        await _server.FolderAsync("Test");
        var editor = await _server.AccessAsync(Samples.Editor);
        var (_, sender) = await _server.AccountAsync(Samples.Editor, [Permissions.PrintSubmit, Permissions.PrintRaw]);
        var refused = await _server.PutAsync("Test/a.plakette", Commands(place, "^XA^KPGEHEIM^JUS^XZ"), editor).Throws(LibraryErrors.PrinterCommands);
        Assert.Equal("^XA ^KP ^JU ^XZ", Assert.Single(refused.Fields!["template"]).Args!["commands"]?.ToString());

        // Wer sie senden darf, legt sie ab. Danach ändern andere den Rest der Vorlage, aber nicht die Befehle.
        var file = await _server.PutAsync("Test/a.plakette", Commands(place, "^XA^KPGEHEIM^JUS^XZ"), sender);
        await _server.Files().SaveAsync(editor, file.Id, Commands(place, "^XA^KPGEHEIM^JUS^XZ", "neuer Text"), null, null);
        await _server.Files().SaveAsync(editor, file.Id, Commands(place, "^XA^JUF^XZ"), null, null).Throws(LibraryErrors.PrinterCommands);
        await _server.Files().CheckOutAsync(editor, file.Id);
        await _server.Files().SaveWorkingCopyAsync(editor, file.Id, Commands(place, "~JR")).Throws(LibraryErrors.PrinterCommands);
        await _server.Files().CheckInAsync(editor, file.Id, Commands(place, "~JR"), null).Throws(LibraryErrors.PrinterCommands);
        await _server.Files().CheckInAsync(editor, file.Id, Samples.Template("ohne Befehle"), null);
        // Einmal entfernt, braucht auch die Rückkehr zur alten Fassung das Recht.
        await _server.Files().RollbackAsync(editor, file.Id, "1.0", null).Throws(LibraryErrors.PrinterCommands);
        await _server.Files().RollbackAsync(sender, file.Id, "1.0", null);
    }

    [Fact]
    public async Task Switched_off_commands_are_no_commands()
    {
        var editor = await _server.AccessAsync(Samples.Editor);
        var content = Samples.Template(change: l => l.Setup.ZplBefore = new CustomCode { Enabled = false, Code = "^JUS" });
        await _server.PutAsync("Test/aus.plakette", content, editor);
        Assert.Null((await Guard.InspectAsync(content, null)).PrinterCommands);
    }

    // ---- Hilfen ----

    private static byte[] Commands(string place, string code, string text = "Artikel {Artikel}")
    {
        var custom = new CustomCode { Code = code };
        var solution = new ConstantVariable { Name = "Fest", Value = "x", ZplBefore = place == "solution" ? custom : null };
        var label = new LabelDefinition { Name = "Etikett", Setup = new LabelSetup { WidthMm = 60, HeightMm = 30, Dpi = 203 } };
        label.Variables.Add(new PromptVariable { Name = "Artikel", DefaultValue = "4711", ZplBefore = place == "variableBefore" ? custom : null, ZplAfter = place == "variableAfter" ? custom : null });
        Samples.Add(label, new TextItem { Name = "Titel", Content = text, X = 2, Y = 2, FieldZpl = place == "item" ? custom : null });
        Samples.Add(label, new Plakette.Core.Model.GroupItem { Name = "Gruppe", Items = [new TextItem { Id = "innen", Content = "innen", X = 2, Y = 10, FieldZpl = place == "nested" ? custom : null }] });
        if (place == "before") label.Setup.ZplBefore = custom;
        if (place == "after") label.Setup.ZplAfter = custom;
        return Samples.Bytes(new LabelDocument { Labels = [label], SolutionVariables = [solution] });
    }

    private ITemplateGuard Guard => _server.Get<ITemplateGuard>();

    private static byte[] Image(string path, string? variable = null) => Samples.Template(" ", l =>
    {
        if (variable is not null) l.Variables.Add(new PromptVariable { Name = variable, DefaultValue = "" });
        Samples.Add(l, new ImageItem { Name = "Bild", Path = path, X = 5, Y = 5, WidthMm = 20, HeightMm = 10 });
    });

    private static byte[] FileLink(string path) => Samples.Template("{Inhalt}", l =>
    {
        l.Variables.Add(new PromptVariable { Name = "Datei", DefaultValue = "" });
        l.Functions.Add(new FileLinkFunction { Name = "Inhalt", FileName = path });
    });

    private static byte[] Database(DatabaseKind kind, DatabaseConnection connection, string? query = null) => Samples.Template("{Daten.Name}", l => l.Databases.Add(new DatabaseSource
    {
        Name = "Daten", Kind = kind, Connection = connection, Query = query,
        Tables = [new DatabaseTable { Name = kind == DatabaseKind.Sqlite ? "artikel" : "", Fields = [new DatabaseField { Name = "Nr" }, new DatabaseField { Name = "Name" }] }],
    }));

    private byte[] SqliteFile(string table, string name, bool endless = false)
    {
        var path = Path.Combine(_outside.Path, Guid.NewGuid().ToString("N") + ".db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = endless
                ? $"CREATE VIEW {table} AS WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c) SELECT 1 AS Nr, count(*) AS Name FROM c;"
                : $"CREATE TABLE {table} (Nr INTEGER, Name TEXT); INSERT INTO {table} VALUES (1, '{name}');";
            command.ExecuteNonQuery();
        }
        var bytes = File.ReadAllBytes(path);
        File.Delete(path);
        return bytes;
    }

    /// <summary>Vorlage im Ordner „Test“, an der Prüfung beim Hochladen vorbei wie ein Altbestand.</summary>
    private async Task<TemplateFile> StoreAsync(byte[] content) => new()
    {
        File = new LibraryFileRef { Id = "x", Name = "x.plakette", FolderId = await _server.FolderAsync("Test"), Path = "Test/x.plakette", Kind = LibraryFileKind.Template, Revision = "0.1" },
        RevisionId = "r", Revision = "0.1", Published = true, ContentSha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content)), TemplateHash = "", Content = content,
    };

    private async Task<GuardedTemplate> OpenAsync(TemplateFile template)
    {
        try
        {
            return await Guard.OpenAsync(_server.System, template, TemplateUse.Print);
        }
        catch (ApiException ex) when (ex.Fields is { } fields)
        {
            throw new InvalidOperationException(SetzereiJson.Write(fields), ex);
        }
    }

    /// <summary>Weder hochladen noch ansehen noch drucken.</summary>
    private async Task RefusedAsync(byte[] content, string key, string what)
    {
        var report = await Guard.InspectAsync(content, null);
        Assert.True(report.Blocked && report.Issues.Any(i => i.Key == key && i.Severity == TemplateIssueSeverity.Blocked), $"{what}: {string.Join(", ", report.Issues.Select(i => i.Key))}");
        await Assert.ThrowsAsync<ApiException>(() => _server.PutAsync($"{Guid.NewGuid():N}.plakette", content));
        var template = await StoreAsync(content);
        foreach (var use in Enum.GetValues<TemplateUse>())
        {
            // Aus dem Ordner „Test“ führt „bilder/../../datei“ noch nicht aus der Ablage hinaus; dann fehlt die Datei nur.
            var failure = await Record.ExceptionAsync(async () => (await Guard.OpenAsync(_server.System, template, use)).Dispose());
            if (failure is null && what.Contains("bilder/", StringComparison.Ordinal)) continue;
            Assert.IsType<ApiException>(failure);
        }
    }

    /// <summary>Ablegen und ansehen ja, drucken nein.</summary>
    private async Task FailsAsync(byte[] content, string key)
    {
        var template = await StoreAsync(content);
        var failure = await Guard.OpenAsync(_server.System, template, TemplateUse.Print).Throws(LibraryErrors.TemplateInvalid);
        Assert.Contains(failure.Fields!["template"], e => e.Key == key);
        (await Guard.OpenAsync(_server.System, template, TemplateUse.Preview)).Dispose();
    }

    private async Task<(string? Value, string? Error)> ReadAsync(TemplateFile template, string name, params (string Name, string Value)[] values)
    {
        using var guarded = await OpenAsync(template);
        return Read(guarded, name, values);
    }

    private static (string? Value, string? Error) Read(GuardedTemplate guarded, string name, params (string Name, string Value)[] values)
    {
        var engine = new LabelDataEngine(guarded.Document, values.ToDictionary(v => v.Name, v => v.Value), new Dictionary<string, long>(), new FixedTime(DateTimeOffset.UnixEpoch),
            new DataContext { ReadFile = guarded.ReadFile, Culture = CultureInfo.InvariantCulture });
        var value = engine.Preview(name, 0, out var error);
        return (value, error);
    }

    private async Task<byte[]> DrawAsync(TemplateFile template, params (string Name, string Value)[] values) =>
        (await _server.Get<IPreviewRenderer>().RenderAsync(_server.System, new PreviewRequest { Template = template, Values = values.ToDictionary(v => v.Name, v => v.Value) })).Png;

    private async Task<byte[]> DrawOrEmptyAsync(TemplateFile template, params (string Name, string Value)[] values)
    {
        try
        {
            return await DrawAsync(template, values);
        }
        catch (ApiException)
        {
            return Samples.Png(SKColors.White);
        }
    }

    /// <summary>
    /// Das Bild ist als schwarze Fläche zu sehen. Fehlende Bilder zeichnet Plakette als Rahmen mit Kreuz, das sind deutlich weniger Punkte.
    /// </summary>
    private static bool IsFilled(byte[] png)
    {
        using var bitmap = SKBitmap.Decode(png);
        return bitmap.Pixels.Count(p => p.Red + p.Green + p.Blue < 120) > 9000;
    }
}
