// SPDX-License-Identifier: MIT
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Data;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Library;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;
using Setzerei.Core.WebApps;
using Setzerei.Tests.Library;
using Setzerei.Tests.Printing;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.WebApps;

/// <summary>Server mit echter Ablage, simulierten Druckern, einer Artikelliste und einem Bediener ohne eigene Rechte.</summary>
internal sealed class WebAppServer : IAsyncDisposable
{
    private readonly List<PrinterSimulator> _devices = [];

    private WebAppServer(SetzereiFixture server) => Server = server;

    public SetzereiFixture Server { get; }
    public TestClient Admin { get; private set; } = null!;

    /// <summary>Person ohne Rolle; alles, was sie darf, kommt aus Anwendungen.</summary>
    public UserDetail Operator { get; private set; } = null!;
    public PrinterDetail One { get; private set; } = null!;
    public PrinterDetail Two { get; private set; } = null!;
    public PrinterSimulator FirstDevice => _devices[0];
    public PrinterSimulator SecondDevice => _devices[1];

    /// <summary>Vorlage „Lager/Artikel“ mit den Feldern Artikel (Pflicht), Name und Einheit.</summary>
    public FileDetail Template { get; private set; } = null!;
    public string ConnectionId { get; private set; } = "";

    public static async Task<WebAppServer> StartAsync(DatabaseKind kind = DatabaseKind.Sqlite)
    {
        var result = new WebAppServer(await SetzereiFixture.StartAsync(kind, services: s => s.AddSingleton(PrintServer.FastTimes)));
        var server = result.Server;
        result.Admin = await server.SignInAsync();
        result.One = await result.AddPrinterAsync("Tor 1");
        result.Two = await result.AddPrinterAsync("Tor 2");
        result.Operator = await server.CreateUserAsync("olga");
        result.Template = await server.PutAsync("Lager/Artikel.plakette", Label());
        await server.PutAsync("Daten/Artikel.csv", Samples.Text("Nr;Name;Einheit;Gruppe;Menge\n100;Schraube;Stück;Eisen;2\n200;Mutter;Stück;Eisen;1\n300;Kabel;Meter;Elektro;3\n"));
        result.ConnectionId = (string)(await result.Admin.PostAsync("/connections", new { name = "Artikel", kind = "csv", textFile = new { delimiter = ";" }, targets = new[] { new { file = "Daten/Artikel.csv" } } }).Ok(HttpStatusCode.Created))["id"]!;
        return result;
    }

    /// <summary>Etikett mit drei Eingaben, deren Werte lesbar in den Druckdaten stehen.</summary>
    public static byte[] Label(string title = "Lager") => Samples.Bytes(StubTemplates.Document(60, 30,
    [
        new PromptVariable { Name = "Artikel", Prompt = "Artikelnummer", Required = true, PromptOrder = 1 },
        new PromptVariable { Name = "Name", Prompt = "Bezeichnung", DefaultValue = "ohne", PromptOrder = 2 },
        new PromptVariable { Name = "Einheit", Prompt = "Einheit", DefaultValue = "Stück", PromptOrder = 3 },
    ], new TextItem { X = 3, Y = 3, Content = title + " <{Artikel}|{Name}|{Einheit}>", FontHeightMm = 4 }));

    public async Task<PrinterDetail> AddPrinterAsync(string name)
    {
        var device = PrinterSimulator.Start(name);
        _devices.Add(device);
        return await Server.Get<PrinterService>().CreateAsync(Server.System, new PrinterInput { Name = name, Connection = PrinterConnection.Network, Address = new Optional<string?>(device.Address, true), Language = PrinterLanguage.Zpl, Dpi = 203 });
    }

    /// <summary>Beschreibung mit der einen Vorlage und beiden Druckern.</summary>
    public WebAppDefinition Definition(params WebAppField[] fields) => new()
    {
        Sources = [new WebAppSource(WebAppSourceKind.File, Template.Id)], Printers = new WebAppPrinters { PrinterIds = [One.Id, Two.Id] }, Fields = fields,
    };

    /// <summary>Legt eine Anwendung an, trägt die Berechtigten ein und veröffentlicht sie.</summary>
    public async Task<string> PublishAsync(WebAppDefinition definition, params WebAppMember[] members)
    {
        var app = await Admin.PostAsync("/webapps", new { name = "App " + Ids.New()[^8..], draft = definition }).Ok(HttpStatusCode.Created);
        var id = (string)app["id"]!;
        await MembersAsync(id, members.Length > 0 ? members : [Person(Operator.Id)]);
        await PublishAsync(id);
        return id;
    }

    public async Task PublishAsync(string id) => await Admin.PostAsync($"/webapps/{id}/publish", null, await MatchAsync(id)).Ok();

    public async Task ChangeAsync(string id, WebAppDefinition definition)
    {
        await Admin.PatchAsync($"/webapps/{id}", new { draft = definition }, await MatchAsync(id)).Ok();
        await PublishAsync(id);
    }

    public async Task<Answer> MembersAsync(string id, params WebAppMember[] members) => await Admin.PutAsync($"/webapps/{id}/members", new { members }, await MatchAsync(id)).Ok();

    public async Task<(string, string)> MatchAsync(string id) => ("If-Match", $"\"{(int)(await Admin.GetAsync($"/webapps/{id}").Ok())["version"]!}\"");

    public static WebAppMember Person(string id, params WebAppMemberValue[] values) => new() { Kind = WebAppMemberKind.User, Id = id, Values = values };

    public Task<TestClient> OperatorAsync() => Server.SignInAsync("olga");

    /// <summary>Druckt und liefert den fertigen Auftrag.</summary>
    public Task<Answer> PrintAsync(TestClient client, string app, object? values = null, string? printer = null, int? quantity = null, object? records = null, int? copies = null) =>
        client.PostAsync($"/webapps/run/{app}/print?wait=20", new { template = Template.Id, printer = printer ?? One.Id, values = values ?? new { Artikel = "100" }, quantity, records, copies });

    public string Printed(int device = 0) => Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(string.Join("\n", _devices[device].Jobs.Select(j => j.Text))));

    public static IReadOnlyList<string> Names(JsonNode? items, string property = "name") => [.. items!.AsArray().Select(i => (string)i![property]!)];

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        foreach (var device in _devices) await device.DisposeAsync();
    }
}
