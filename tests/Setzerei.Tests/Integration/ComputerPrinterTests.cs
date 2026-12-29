// SPDX-License-Identifier: MIT
using System.Net;
using System.Text;
using Setzerei.Core;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Exchange;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Core.WebApps;
using Setzerei.Tests.Automation;
using Setzerei.Tests.Computers;
using Setzerei.Tests.Exchange;
using Setzerei.Tests.Library;
using Setzerei.Tests.Printing;

namespace Setzerei.Tests.Integration;

/// <summary>Ein Drucker am Computer ist überall ein Drucker: in Web-Anwendungen, Automatiken, Abgleich, Berichten und „Verwendet in“.</summary>
public sealed class ComputerPrinterTests
{
    [DbTheory]
    public async Task Web_apps_automations_and_reports_use_a_printer_at_a_computer(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind, services: s => AutomationServer.Register()(s));
        var (server, admin) = (bench.Server, bench.Admin);
        var site = (string)(await admin.PostAsync("/sites", new { name = "Werk Nord" }).Ok(HttpStatusCode.Created))["id"]!;
        var agent = await bench.AddComputerAsync("Packplatz", siteId: site);
        var printer = await bench.AddPrinterAsync(agent, "Etiketten", "Rampe");
        await admin.PatchAsync($"/printers/{printer}", new { language = "zpl", dpi = 203 }, ("If-Match", $"\"{(int)(await admin.GetAsync($"/printers/{printer}").Ok())["version"]!}\"")).Ok();
        var template = await server.PutAsync("Test/Artikel.plakette", Samples.Bytes(StubTemplates.Simple()));

        // Web-Anwendung: jemand ohne eigene Rechte am Computer druckt.
        var person = await server.CreateUserAsync("olga");
        var app = (string)(await admin.PostAsync("/webapps", new { name = "Rampe", draft = new WebAppDefinition { Sources = [new WebAppSource(WebAppSourceKind.File, template.Id)], Printers = new WebAppPrinters { PrinterIds = [printer] } } }).Ok(HttpStatusCode.Created))["id"]!;
        await admin.PutAsync($"/webapps/{app}/members", new { members = new[] { new WebAppMember { Kind = WebAppMemberKind.User, Id = person.Id } } }, await MatchAsync()).Ok();
        await admin.PostAsync($"/webapps/{app}/publish", null, await MatchAsync()).Ok();
        var olga = await server.SignInAsync("olga");
        var printed = await olga.PostAsync($"/webapps/run/{app}/print?wait=20", new { template = template.Id, printer, values = new { Artikel = "4711" } }).Ok();
        Assert.DoesNotContain("Packplatz", printed.Text, StringComparison.Ordinal); // wo der Drucker steht, geht eine Bedienerin nichts an
        await AgentBench.UntilAsync(() => Task.FromResult(agent.Queues.Sent.Count == 1), "aus der Web-Anwendung gedruckt");
        Assert.Contains("4711", Encoding.UTF8.GetString(agent.Queues.Sent[0].Data), StringComparison.Ordinal);

        // Automatik, Drucker über den Namen.
        var definition = new AutomationDefinition
        {
            Source = new SourceDefinition { Kind = SourceKind.Http, Http = new HttpSource() }, Format = new FormatDefinition { Kind = InputFormat.Json }, Steps = [AutomationServer.Step(printer: "Rampe")],
            RunAs = new RunAsAccount(PrincipalKind.User, server.AdminId), Reply = new ReplyDefinition { Answer = AnswerTime.Accepted, TimeoutSeconds = 20 },
        };
        var created = await admin.PostAsync("/automations", new { name = "Aufträge", definition }).Ok(HttpStatusCode.Created);
        var id = (string)created["id"]!;
        var client = server.Anonymous();
        client.Bearer = (string)(await admin.PostAsync($"/automations/{id}/key").Ok())["key"]!;
        await admin.PostAsync($"/automations/{id}/activate", new { version = (int)(await admin.GetAsync($"/automations/{id}").Ok())["version"]!, trial = false }).Ok();
        await client.PostAsync($"/inputs/{id}", new ByteArrayContent("""{"Artikel":"0815"}"""u8.ToArray())).Ok();
        await AgentBench.UntilAsync(() => Task.FromResult(agent.Queues.Sent.Count == 2), "aus der Automatik gedruckt");
        Assert.Contains("0815", Encoding.UTF8.GetString(agent.Queues.Sent[1].Data), StringComparison.Ordinal);

        // Bericht: welcher Computer, welcher Standort; ohne Recht an Computern fehlt beides.
        var use = Assert.Single((await admin.GetAsync("/reports/printers").Ok())["items"]!.AsArray())!;
        Assert.Equal(("Rampe", "Packplatz", "Werk Nord"), ((string)use["name"]!, (string)use["atComputer"]!["name"]!, (string)use["site"]!["name"]!));
        await AgentBench.UntilAsync(async () => (int)(await admin.GetAsync("/reports/printers").Ok())["items"]![0]!["jobs"]! == 2, "beide im Bericht");
        var export = await admin.GetAsync("/reports/printers/export?format=csv").Ok();
        Assert.Contains("Packplatz", export.Text, StringComparison.Ordinal);
        Assert.Contains("Werk Nord", export.Text, StringComparison.Ordinal);

        // Bevor jemand den Computer entfernt, sieht er, was an seinen Druckern hängt.
        var places = (await admin.PostAsync("/printers/usage", new { ids = new[] { printer } }).Ok())["places"]!.AsArray();
        Assert.Equal(["automation Aufträge", "webApp Rampe"], places.Select(p => $"{p!["kind"]} {p["name"]}"));

        async Task<(string, string)> MatchAsync() => ("If-Match", $"\"{(int)(await admin.GetAsync($"/webapps/{app}").Ok())["version"]!}\"");
    }

    [DbTheory]
    public async Task A_synced_web_app_prints_on_a_printer_at_a_computer_here(DatabaseKind kind)
    {
        await using var pair = await ServerPair.StartAsync(kind);
        var (from, to) = (pair.Source, pair.Target);
        var template = await from.PutAsync("Versand/Artikel.plakette", Samples.Template());
        var there = await from.SignInAsync();
        var far = (string)(await there.PostAsync("/printers", new { name = "Halle 3", address = "127.0.0.1:9", connection = "network", enabled = false }).Ok(HttpStatusCode.Created))["id"]!;
        await there.PostAsync("/webapps", new { name = "Eingang", draft = new WebAppDefinition { Sources = [new WebAppSource(WebAppSourceKind.File, template.Id)], Printers = new WebAppPrinters { PrinterIds = [far] } } }).Ok(HttpStatusCode.Created);
        await from.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE webapps_apps SET published = draft"));

        var admin = await to.SignInAsync();
        var computer = (string)(await admin.PostAsync("/computers", new { name = "Packplatz" }).Ok(HttpStatusCode.Created))["id"]!;
        var near = (string)(await admin.PostAsync("/printers", new { name = "Rampe", address = "Etiketten", connection = "system", computerId = computer }).Ok(HttpStatusCode.Created))["id"]!;
        var source = await pair.AddSourceAsync(new SyncDefinition { Parts = new ExchangeParts { WebApps = true } });
        await pair.PreviewAsync(source);
        var map = Assert.Single((await admin.GetAsync($"/sync/sources/{source.Id}/mappings").Ok())["items"]!.AsArray())!;
        await admin.PutAsync($"/sync/sources/{source.Id}/mappings", new { items = new[] { new { kind = "printer", remoteId = (string)map["remoteId"]!, localId = near } } }).Ok();
        await pair.SyncAsync(source);
        var app = (await to.Get<WebAppService>().ListAsync(to.System, new ListQuery { Limit = 10 })).Items.Single();
        Assert.Equal([near], (await to.Get<WebAppService>().GetAsync(to.System, app.Id)).Draft.Printers.PrinterIds);

        // Wer den Computer samt Druckern löschen will, erfährt vorher vom Abgleich.
        var places = (await admin.PostAsync("/printers/usage", new { ids = new[] { near } }).Ok())["places"]!.AsArray();
        Assert.Equal(["syncSource Entwicklung", "webApp Eingang"], places.Select(p => $"{p!["kind"]} {p["name"]}"));
    }
}
