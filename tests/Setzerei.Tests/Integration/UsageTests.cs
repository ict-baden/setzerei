// SPDX-License-Identifier: MIT
using System.Net;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Exchange;
using Setzerei.Core.Library;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;
using Setzerei.Core.WebApps;
using Setzerei.Tests.Exchange;
using Setzerei.Tests.Library;
using SourceKind = Setzerei.Core.Automation.SourceKind;

namespace Setzerei.Tests.Integration;

/// <summary>„Verwendet in“ kennt Web-Anwendungen, Arbeitsplätze, Automatiken und Datenverbindungen.</summary>
public sealed class UsageTests
{
    [DbTheory]
    public async Task Templates_printers_connections_and_replacements_name_what_uses_them(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var hall = (string)(await admin.PostAsync("/printer-groups", new { name = "Halle" }).Ok(HttpStatusCode.Created))["id"]!;
        var line = (string)(await admin.PostAsync("/printer-groups", new { name = "Linie", parentId = hall }).Ok(HttpStatusCode.Created))["id"]!;
        var printer = (await server.Get<PrinterService>().CreateAsync(server.System, new PrinterInput { Name = "Lager 1", GroupId = new Optional<string?>(line, true), Connection = PrinterConnection.Network, Address = new Optional<string?>("127.0.0.1:9", true), Language = PrinterLanguage.Zpl, Dpi = 203 })).Id;
        var file = await server.PutAsync("Versand/Paket.plakette", Samples.Template("Paket"));
        var folder = await server.FolderAsync("Versand");
        var csv = await server.PutAsync("Daten/Artikel.csv", Samples.Text("Nr;Name\n1;Schraube\n"));
        var connection = (string)(await admin.PostAsync("/connections", new { name = "Artikel", kind = "csv", targets = new[] { new { file = "Daten/Artikel.csv" } } }).Ok(HttpStatusCode.Created))["id"]!;
        var table = (string)(await admin.PostAsync("/replacements", new { name = "Sprachen", entries = new[] { new { search = "de", replacement = "Deutsch" } } }).Ok(HttpStatusCode.Created))["id"]!;

        // Nirgends verwendet.
        Assert.Empty(await PlacesAsync(admin, "/library", new { fileIds = new[] { file.Id } }));
        Assert.Empty(await PlacesAsync(admin, "/printers", new { ids = new[] { printer } }));

        await AppAsync("Einzeln", new WebAppDefinition { Sources = [new WebAppSource(WebAppSourceKind.File, file.Id)], Printers = new WebAppPrinters { PrinterIds = [printer] }, Records = new WebAppRecords { ConnectionId = connection, KeyColumn = "Nr", Fields = [new("Name", "Name")] } });
        await AppAsync("Ordner", new WebAppDefinition { Sources = [new WebAppSource(WebAppSourceKind.Folder, folder)], Printers = new WebAppPrinters { GroupIds = [hall] } });
        await AutomationAsync("Über Namen", new PrintStep { Template = new ValueRule { Source = "versand/PAKET" }, Printer = new ValueRule { Source = "lager 1" } });
        await AutomationAsync("Über Kennung", new PrintStep { Template = new ValueRule { Source = file.Id }, Printer = new ValueRule { Source = printer }, Values = new Dictionary<string, ValueRule> { ["Sprache"] = new() { Source = "{Lang}", Replacements = table } } });
        await AutomationAsync("Aus den Daten", new PrintStep { Template = new ValueRule { Source = "{Vorlage}" }, Printer = new ValueRule { Source = "{Drucker}" } });

        await admin.PostAsync("/webapps/stations", new { name = "Packtisch", printerIds = new[] { printer } }).Ok(HttpStatusCode.Created);

        string[] all = ["automation Über Kennung direct", "automation Über Namen name", "webApp Einzeln direct", "webApp Ordner group"];
        Assert.Equal(all, await PlacesAsync(admin, "/library", new { fileIds = new[] { file.Id } }));
        Assert.Equal([.. all[..2], "station Packtisch direct", .. all[2..]], await PlacesAsync(admin, "/printers", new { ids = new[] { printer } }));
        // Der Ordner nennt auch, was seine Vorlagen einzeln verwendet; die Web-Anwendung für den ganzen Ordner meint ihn selbst.
        Assert.Equal([.. all[..3], "webApp Ordner direct"], await PlacesAsync(admin, "/library", new { folderIds = new[] { folder } }));
        Assert.Equal(["webApp Einzeln direct"], await PlacesAsync(admin, "/connections", new { ids = new[] { connection } }));
        Assert.Equal(["automation Über Kennung direct"], await PlacesAsync(admin, "/replacements", new { ids = new[] { table } }));
        Assert.Equal(["connection Artikel direct"], await PlacesAsync(admin, "/library", new { fileIds = new[] { csv.Id } }));

        // Umbenennen und Verschieben: Wer über den Namen verweist, findet sie nicht mehr; die anderen folgen.
        await server.Files().UpdateAsync(server.System, file.Id, new FileInput { Name = new Optional<string>("Karton.plakette", true) }, null);
        Assert.Equal(["automation Über Kennung direct", "webApp Einzeln direct", "webApp Ordner group"], await PlacesAsync(admin, "/library", new { fileIds = new[] { file.Id } }));

        // Ohne Recht auf den Bereich fehlt der Name, nicht die Zahl.
        var reader = await server.SignInWithAsync(Permissions.VariablesView);
        var hidden = await reader.PostAsync("/connections/usage", new { ids = new[] { connection } }).Ok();
        Assert.Equal(1, (int)hidden["total"]!);
        Assert.Empty(hidden["places"]!.AsArray());
        await reader.PostAsync("/printers/usage", new { ids = new[] { printer } }).Fails(CommonErrors.NotFound);
        await reader.PostAsync("/library/usage", new { fileIds = new[] { file.Id } }).Fails(CommonErrors.NotFound);

        Task AppAsync(string name, WebAppDefinition draft) => admin.PostAsync("/webapps", new { name, draft }).Ok(HttpStatusCode.Created);
        Task AutomationAsync(string name, PrintStep step) => admin.PostAsync("/automations", new { name, definition = new AutomationDefinition { Source = new SourceDefinition { Kind = SourceKind.Http, Http = new HttpSource() }, Format = new FormatDefinition { Kind = InputFormat.Json }, Steps = [step] } }).Ok(HttpStatusCode.Created);
    }

    [DbTheory]
    public async Task Syncs_name_the_folders_and_the_mapped_devices(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        var (from, to) = (pair.Source, pair.Target);
        var template = await from.PutAsync("Versand/Artikel.plakette", Samples.Template());
        var far = (await from.Get<PrinterService>().CreateAsync(from.System, new PrinterInput { Name = "Halle 3", Connection = PrinterConnection.Network, Address = new Optional<string?>("127.0.0.1:9", true), Enabled = false })).Id;
        var near = (await to.Get<PrinterService>().CreateAsync(to.System, new PrinterInput { Name = "Rampe", Connection = PrinterConnection.Network, Address = new Optional<string?>("127.0.0.1:9", true), Enabled = false })).Id;
        await from.Get<WebAppService>().CreateAsync(from.System, new WebAppInput { Name = "Eingang", Draft = new WebAppDefinition { Sources = [new WebAppSource(WebAppSourceKind.File, template.Id)], Printers = new WebAppPrinters { PrinterIds = [far] } } });
        await from.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE webapps_apps SET published = draft"));
        var (target, admin) = (await to.FolderAsync("Zentrale"), await to.SignInAsync());
        var source = await pair.AddSourceAsync(new SyncDefinition { Parts = new ExchangeParts { WebApps = true }, TargetFolderId = target });
        await pair.PreviewAsync(source);
        Assert.Empty(await PlacesAsync(admin, "/printers", new { ids = new[] { near } }));
        var map = Assert.Single(await pair.Sources.MappingsAsync(to.System, source.Id));
        await pair.Sources.SetMappingsAsync(to.System, source.Id, [new MappingInput(map.Kind, map.RemoteId, near)]);
        Assert.Equal(["syncSource Entwicklung direct"], await PlacesAsync(admin, "/printers", new { ids = new[] { near } }));
        Assert.Equal(["syncSource Entwicklung direct"], await PlacesAsync(admin, "/library", new { folderIds = new[] { target } }));

        // Auf der anderen Seite nennt der Ordner, welchen Servern er gezeigt wird; ein Zugang zu allem nennt nichts.
        var there = await from.SignInAsync();
        Assert.DoesNotContain(await PlacesAsync(there, "/library", new { fileIds = new[] { template.Id } }), p => p.StartsWith("syncPartner", StringComparison.Ordinal));
        var folder = await from.FolderAsync("Versand");
        await from.Get<PartnerService>().CreateAsync(from.System, new PartnerInput { Name = "Werk Nord", FolderIds = new[] { folder } });
        Assert.Contains("syncPartner Werk Nord direct", await PlacesAsync(there, "/library", new { folderIds = new[] { folder } }));
        Assert.Contains("syncPartner Werk Nord group", await PlacesAsync(there, "/library", new { fileIds = new[] { template.Id } }));
    }

    private static async Task<IReadOnlyList<string>> PlacesAsync(TestClient client, string path, object body)
    {
        var usage = await client.PostAsync(path + "/usage", body).Ok();
        var places = usage["places"]!.AsArray().Select(p => $"{p!["kind"]} {p["name"]} {p["via"]}").ToList();
        Assert.Equal(places.Count, (int)usage["total"]!);
        return places;
    }
}
