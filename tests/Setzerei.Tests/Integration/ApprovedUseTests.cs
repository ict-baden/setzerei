// SPDX-License-Identifier: MIT
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Data;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Library;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;
using Setzerei.Core.WebApps;
using Setzerei.Tests.Approval;
using Setzerei.Tests.Automation;
using Setzerei.Tests.Library;
using Setzerei.Tests.Printing;
using SkiaSharp;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.Integration;

/// <summary>Was die Freigabe entscheidet, gilt auch in Web-Anwendungen und Automatiken.</summary>
public sealed class ApprovedUseTests
{
    private static readonly byte[] Black = Samples.Png(SKColors.Black);
    private static readonly byte[] Bar = Samples.Png(SKColors.Black, 40, 4);

    [DbTheory]
    public async Task Only_what_is_approved_leaves_a_web_app_or_an_automation(DatabaseKind kind)
    {
        await using var plant = await Plant.StartAsync(kind);
        var bench = plant.Bench;
        await bench.Server.PutAsync("Logos/logo.png", Black, bench.System);
        await bench.RefreshAsync();
        var file = await bench.Server.PutAsync("Versand/Schild.plakette", Label("Eins", "../Logos/logo.png"), bench.Greta);

        // Noch nie freigegeben: Eine Automatik damit lässt sich nicht einschalten, und wer danach fragt, erfährt den Grund, nicht „gibt es nicht“.
        await plant.OpenAsync(file.Id, automation: false);
        Assert.Equal(ApprovalErrors.NotReleased.Code, (string)Assert.Single((await plant.DetailAsync())["blocked"]!.AsArray())!["reason"]!["code"]!);
        await plant.PrintAsync(file.Id).Fails(ApprovalErrors.NotReleased);
        Assert.Contains("approval.notReleased", (await plant.StartAutomationAsync(file.Id).Fails(AutomationErrors.Incomplete)).FieldErrors("steps[0].template"));

        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        await plant.PrintAsync(file.Id).Fails(ApprovalErrors.NotReleased);
        await bench.MoveAsync(bench.Frank, file.Id, "released");
        await plant.OpenAsync(file.Id);
        var first = await plant.PrintsAsync(file.Id, "Eins");

        // Ein Bild, das danach jemand allein tauscht, kommt auf keinem Weg auf das Etikett.
        await bench.Server.PutAsync("Logos/logo.png", Bar, bench.System, UploadConflict.Revision);
        Assert.Equal(first, await plant.PrintsAsync(file.Id, "Eins"));

        // Ein neuer Entwurf ändert nichts, bis er freigegeben ist. Dann gilt er überall, auch mit einem Bild aus einem Ordner, den es beim
        // Veröffentlichen der Web-Anwendung noch gar nicht gab.
        await bench.Server.PutAsync("Logos/Neu/logo.png", Bar, bench.System);
        await bench.RefreshAsync();
        await bench.Server.Files().SaveAsync(bench.Greta, file.Id, Label("Zwei", "../Logos/Neu/logo.png"), null, null);
        Assert.Equal(first, await plant.PrintsAsync(file.Id, "Eins"));
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        await bench.MoveAsync(bench.Frank, file.Id, "released");
        await plant.PrintsAsync(file.Id, "Zwei");

        var job = (await plant.Operator.GetAsync($"/webapps/run/{plant.App}/jobs").Ok())["items"]![0]!;
        await bench.MoveAsync(bench.Frank, file.Id, "withdrawn", "Rückruf", released: true);
        await plant.RefusesAsync(file.Id, ApprovalErrors.Withdrawn);
        await plant.Operator.PostAsync($"/webapps/run/{plant.App}/jobs/{job["id"]}/reprint", new { reason = "x" }).Fails(ApprovalErrors.Withdrawn);

        await bench.MoveAsync(bench.Fiona, file.Id, "released");
        await plant.PrintsAsync(file.Id, "Zwei");
        await bench.Server.Files().UpdateAsync(bench.System, file.Id, new FileInput { Retired = true }, null);
        await plant.RefusesAsync(file.Id, LibraryErrors.Retired);
        await plant.Operator.PostAsync($"/webapps/run/{plant.App}/jobs/{job["id"]}/reprint", new { reason = "x" }).Fails(LibraryErrors.Retired);
    }

    [DbTheory]
    public async Task Data_recorded_with_the_approval_counts_in_web_apps_and_automations(DatabaseKind kind)
    {
        await using var plant = await Plant.StartAsync(kind);
        var bench = plant.Bench;
        await bench.Server.PutAsync("Daten/texte.csv", Samples.Text("Text\nGeprüft\n"), bench.System);
        await bench.RefreshAsync();
        var document = StubTemplates.Document(60, 30, [], new TextItem { X = 3, Y = 3, Content = "{Texte.Text}", FontHeightMm = 4 });
        document.Labels[0].Databases.Add(new DatabaseSource
        {
            Name = "Texte", Kind = Plakette.Core.Data.DatabaseKind.Csv, Connection = new DatabaseConnection { FilePath = "../Daten/texte.csv" }, Tables = [new DatabaseTable { Name = "Texte", Fields = [new DatabaseField { Name = "Text" }] }],
        });
        var file = await bench.Server.PutAsync("Versand/Text.plakette", Samples.Bytes(document), bench.Greta);
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        await bench.MoveAsync(bench.Frank, file.Id, "released");
        await plant.OpenAsync(file.Id);
        await plant.PrintsAsync(file.Id, "Geprüft");
        await bench.Server.PutAsync("Daten/texte.csv", Samples.Text("Text\nUntergeschoben\n"), bench.System, UploadConflict.Revision);
        await plant.PrintsAsync(file.Id, "Geprüft");
    }

    [DbTheory]
    public async Task A_folder_offers_only_what_is_approved_and_drafts_need_the_setting(DatabaseKind kind)
    {
        await using var plant = await Plant.StartAsync(kind);
        var bench = plant.Bench;
        var folder = await bench.Server.FolderAsync("Versand");
        var done = await bench.ReleasedAsync("Versand/Fertig.plakette");
        var open = await bench.Server.PutAsync("Versand/Offen.plakette", Samples.Template("Offen"), bench.Greta);
        await plant.OpenAsync(done.Id, d => d with { Sources = [new WebAppSource(WebAppSourceKind.Folder, folder)] });
        var detail = await plant.DetailAsync();
        Assert.Equal(["Fertig"], detail["templates"]!.AsArray().Select(t => (string)t!["name"]!));
        Assert.Empty(detail["blocked"]!.AsArray()); // was in einem Ordner noch in Arbeit ist, geht den Bediener nichts an
        await plant.PrintAsync(open.Id).Fails(ApprovalErrors.NotReleased);

        // Eine Web-Anwendung für Entwürfe umgeht die Freigabe nicht; erst die Einstellung erlaubt es.
        await plant.OpenAsync(done.Id, d => d with { Sources = [new WebAppSource(WebAppSourceKind.Folder, folder)], Drafts = true });
        await plant.PrintAsync(open.Id).Fails(ApprovalErrors.NotReleased);
        var settings = await plant.Admin.GetAsync("/settings/approval.general").Ok();
        var value = settings["value"]!.DeepClone();
        value["draftPrints"] = true;
        await plant.Admin.PutAsync("/settings/approval.general", new { version = (int)settings["version"]!, value }).Ok();
        await plant.PrintAsync(open.Id).Ok();
    }

    private static byte[] Label(string text, string picture) =>
        Samples.Template(text, l => Samples.Add(l, new ImageItem { Id = "bild", X = 2, Y = 2, WidthMm = 20, HeightMm = 10, Path = picture }));

    /// <summary>Freigabe, eine Web-Anwendung für eine Person ohne Rolle und eine Automatik, die unter dem Konto einer Bedienerin druckt.</summary>
    private sealed class Plant : IAsyncDisposable
    {
        private PrinterSimulator _device = null!;
        private string _printer = "";
        private (string Id, string Key) _automation;

        public required ApprovalBench Bench { get; init; }
        public TestClient Admin { get; private set; } = null!;
        public TestClient Operator { get; private set; } = null!;
        public string App { get; private set; } = "";

        public static async Task<Plant> StartAsync(DatabaseKind kind)
        {
            var plant = new Plant { Bench = await ApprovalBench.StartAsync(kind, AutomationServer.Register()) };
            var (bench, server) = (plant.Bench, plant.Bench.Server);
            plant._device = PrinterSimulator.Start("Lager");
            plant._printer = (await server.Get<PrinterService>().CreateAsync(bench.System, new PrinterInput { Name = "Lager", Connection = PrinterConnection.Network, Address = new Optional<string?>(plant._device.Address, true), Language = PrinterLanguage.Zpl, Dpi = 203 })).Id;
            await bench.FolderAsync("Versand", BuiltInWorkflows.Withdrawal);
            plant.Admin = await server.SignInAsync();
            await server.CreateUserAsync("bernd");
            plant.Operator = await server.SignInAsync("bernd");
            return plant;
        }

        /// <summary>Verwendet die Vorlage in einer neuen Web-Anwendung und auf Wunsch in einer neuen Automatik.</summary>
        public async Task OpenAsync(string template, Func<WebAppDefinition, WebAppDefinition>? change = null, bool automation = true)
        {
            var definition = new WebAppDefinition { Sources = [new WebAppSource(WebAppSourceKind.File, template)], Printers = new WebAppPrinters { PrinterIds = [_printer] }, Options = new WebAppOptions { Reprint = true } };
            var app = await Admin.PostAsync("/webapps", new { name = "App " + Ids.New()[^8..], draft = change?.Invoke(definition) ?? definition }).Ok(HttpStatusCode.Created);
            App = (string)app["id"]!;
            var bernd = (string)(await Admin.GetAsync("/users?q=bernd").Ok())["items"]![0]!["id"]!;
            var version = (int)(await Admin.PutAsync($"/webapps/{App}/members", new { members = new[] { new WebAppMember { Kind = WebAppMemberKind.User, Id = bernd } } }, Match((int)app["version"]!)).Ok())["version"]!;
            await Admin.PostAsync($"/webapps/{App}/publish", null, Match(version)).Ok();

            if (automation) await StartAutomationAsync(template).Ok();

            static (string, string) Match(int version) => ("If-Match", $"\"{version}\"");
        }

        /// <summary>Neue Automatik, die diese Vorlage druckt; liefert die Antwort auf das Einschalten.</summary>
        public async Task<Answer> StartAutomationAsync(string template)
        {
            var http = new AutomationDefinition
            {
                Source = new SourceDefinition { Kind = SourceKind.Http, Http = new HttpSource() }, Format = new FormatDefinition { Kind = InputFormat.None },
                Steps = [new PrintStep { Template = new ValueRule { Source = template }, Printer = new ValueRule { Source = "Lager" } }],
                RunAs = new RunAsAccount(PrincipalKind.User, Bench.Olga.Actor.Id!), Reply = new ReplyDefinition { Answer = AnswerTime.Printed, TimeoutSeconds = 20 },
            };
            var automation = (string)(await Admin.PostAsync("/automations", new { name = "Eingang " + Ids.New()[^8..], definition = http }).Ok(HttpStatusCode.Created))["id"]!;
            var key = (string)(await Admin.PostAsync($"/automations/{automation}/key").Ok())["key"]!;
            _automation = (automation, key);
            return await Admin.PostAsync($"/automations/{automation}/activate", new { version = (int)(await Admin.GetAsync($"/automations/{automation}").Ok())["version"]!, trial = false });
        }

        public Task<Answer> DetailAsync() => Operator.GetAsync($"/webapps/run/{App}").Ok();

        public Task<Answer> PrintAsync(string template) => Operator.PostAsync($"/webapps/run/{App}/print?wait=20", new { template, printer = _printer, values = new { } });

        /// <summary>Stößt die Automatik an und liefert ihre jüngste Ausführung aus dem Verlauf.</summary>
        public async Task<System.Text.Json.Nodes.JsonNode> RunAsync()
        {
            var client = Bench.Server.Anonymous();
            client.Bearer = _automation.Key;
            await client.PostAsync($"/inputs/{_automation.Id}", new StringContent(Ids.New()));
            return (await Admin.GetAsync($"/automation-runs?filter.automation={_automation.Id}&sort=-receivedAt&limit=1").Ok())["items"]![0]!;
        }

        /// <summary>Beide Wege drucken diesen Text; liefert die Druckdaten der Web-Anwendung.</summary>
        public async Task<byte[]> PrintsAsync(string template, string text)
        {
            var before = _device.Jobs.Count;
            await PrintAsync(template).Ok();
            var run = await RunAsync();
            Assert.True((string)run["state"]! == "done", run.ToJsonString());
            var jobs = _device.Jobs.Skip(before).ToList();
            Assert.Equal(2, jobs.Count);
            Assert.All(jobs, j => Assert.Contains(text, System.Text.Encoding.UTF8.GetString(j.Data)));
            return jobs[0].Data;
        }

        /// <summary>Auf keinem Weg kommt etwas aus dem Drucker, und beide nennen diesen Grund.</summary>
        public async Task RefusesAsync(string template, ErrorCode reason)
        {
            var before = _device.Jobs.Count;
            var detail = await DetailAsync();
            Assert.Empty(detail["templates"]!.AsArray());
            Assert.Equal(reason.Code, (string)Assert.Single(detail["blocked"]!.AsArray())!["reason"]!["code"]!);
            await Operator.GetAsync($"/webapps/run/{App}/form?template={template}").Fails(reason);
            await PrintAsync(template).Fails(reason);
            var run = await RunAsync();
            Assert.True(("failed", reason.Code) == ((string)run["state"]!, (string)run["error"]!["error"]!["code"]!), run.ToJsonString());
            Assert.Equal(before, _device.Jobs.Count);
        }

        public async ValueTask DisposeAsync()
        {
            await Bench.DisposeAsync();
            await _device.DisposeAsync();
        }
    }
}
