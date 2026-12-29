// SPDX-License-Identifier: MIT
using System.Net;
using System.Text.Json.Nodes;
using Setzerei.Core;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Security;
using Setzerei.Tests.WebApps;
using SourceKind = Setzerei.Core.Automation.SourceKind;

namespace Setzerei.Tests.Integration;

/// <summary>Verlauf, Meldungen, Alarme und Auswertung kennen Web-Anwendungen und Automatiken als Auslöser und führen dorthin zurück.</summary>
public sealed class SourceTests
{
    [DbTheory]
    public async Task Web_apps_and_automations_are_sources_everywhere(DatabaseKind kind)
    {
        await using var s = await WebAppServer.StartAsync(kind);
        var admin = s.Admin;
        var app = await s.PublishAsync(s.Definition());
        await admin.PatchAsync($"/webapps/{app}", new { name = "Artikel drucken" }, await s.MatchAsync(app)).Ok();
        var (automation, key) = await AutomationAsync(s);
        foreach (var source in new[] { "webapps", "automation" })
        {
            var definition = new { events = new { minSeverity = "error", types = Array.Empty<string>(), sources = new[] { source } }, recipients = new[] { new { address = "technik@werk.example" } } };
            await admin.PostAsync("/alert-rules", new { name = source, enabled = true, definition }).Ok(HttpStatusCode.Created);
        }
        var desk = await s.OperatorAsync();
        await s.PrintAsync(desk, app).Ok();
        await SendAsync("200");
        // Bevor der Drucker abbricht, muss er beide Aufträge bestätigt haben: Was nur gesendet ist, wird mit dem Abbruch zu Recht unklar.
        await Automation.AutomationServer.UntilAsync(async () => (await ItemsAsync("/history/jobs")).Count(j => (string)j!["state"]! == "printed") == 2, "beide Aufträge gedruckt");
        s.FirstDevice.AbortAfterBytes = 40;
        s.FirstDevice.Mode = SimulatorMode.Abort;
        await s.PrintAsync(desk, app, new { Artikel = "300" });
        await SendAsync("400");

        foreach (var (source, module, kindOf, id, name) in new[] { ("webApp", "webapps", "webapp", app, "Artikel drucken"), ("automation", "automation", "trigger", automation, "Eingang ERP") })
        {
            // Verlauf: Quelle und Auslöser mit Verweis, als Filter wie am Eintrag.
            JsonArray jobs = [];
            await Automation.AutomationServer.UntilAsync(async () => (jobs = await ItemsAsync($"/history/jobs?filter.source={source}&sort=createdAt")).Count == 2 && (string)jobs[1]!["state"]! == "unclear", $"zwei Aufträge aus {source}");
            Assert.All(jobs, j => Assert.Equal((kindOf, id, name), ((string)j!["origin"]!["kind"]!, (string)j["origin"]!["id"]!, (string)j["origin"]!["name"]!)));
            Assert.Equal(2, (await ItemsAsync($"/history/jobs?filter.origin={id}")).Count);

            // Die Meldung zum fehlgeschlagenen Auftrag gehört zu dem Bereich, der gedruckt hat, und löst dessen Alarm aus, nicht den anderen.
            var failure = Assert.Single(await ItemsAsync($"/history/events?filter.source={module}&filter.type=job.unclear"))!;
            Assert.Equal((id, name, (string)jobs[1]!["id"]!), ((string)failure["origin"]!["id"]!, (string)failure["origin"]!["name"]!, (string)failure["jobId"]!));
            Assert.Contains(await ItemsAsync($"/history/events?filter.origin={id}"), e => (string)e!["id"]! == (string)failure["id"]!);
            Assert.Contains(await ItemsAsync($"/alerts?filter.ruleName={module}"), a => (string)a!["eventId"]! == (string)failure["id"]!);
            Assert.DoesNotContain(await ItemsAsync($"/alerts?filter.ruleName={(module == "webapps" ? "automation" : "webapps")}"), a => (string)a!["eventId"]! == (string)failure["id"]!);

            // Auswertung nach Quelle und nach Auslöser.
            Assert.Equal(1, await LabelsAsync("source", source));
            Assert.Equal(1, await LabelsAsync("origin", id));
        }

        // Ein Nachdruck aus dem Verlauf nennt weiter, woher der Auftrag kam.
        s.FirstDevice.Mode = SimulatorMode.Normal;
        var first = (await ItemsAsync($"/history/jobs?filter.origin={automation}&sort=createdAt"))[0]!;
        var again = (await admin.PostAsync($"/print/jobs/{first["id"]}/reprint", new { reason = "Etikett beschädigt" }).Ok(HttpStatusCode.Created))["id"]!;
        var detail = await admin.GetAsync($"/history/jobs/{again}").Ok();
        Assert.Equal(("reprint", (string)first["id"]!), ((string)detail["job"]!["source"]!, (string)detail["original"]!["id"]!));

        async Task<JsonArray> ItemsAsync(string path) => (await admin.GetAsync(path).Ok())["items"]!.AsArray();

        async Task<int> LabelsAsync(string by, string value)
        {
            var today = DateOnly.FromDateTime(s.Server.Time.GetUtcNow().UtcDateTime);
            var report = await admin.GetAsync($"/reports?by={by}&from={today.AddDays(-1):yyyy-MM-dd}&to={today.AddDays(1):yyyy-MM-dd}").Ok();
            return (int)report["rows"]!.AsArray().Single(r => (string?)r!["key"] == value)!["numbers"]!["labels"]!;
        }

        async Task SendAsync(string article)
        {
            var client = s.Server.Anonymous();
            client.Bearer = key;
            await client.PostAsync($"/inputs/{automation}", new { Artikel = article }).Ok(HttpStatusCode.Accepted);
        }
    }

    private static async Task<(string Id, string Key)> AutomationAsync(WebAppServer s)
    {
        var definition = new AutomationDefinition
        {
            Source = new SourceDefinition { Kind = SourceKind.Http, Http = new HttpSource() }, Format = new FormatDefinition { Kind = InputFormat.Json },
            Steps = [new PrintStep { Template = new ValueRule { Source = s.Template.Id }, Printer = new ValueRule { Source = s.One.Id }, Values = new Dictionary<string, ValueRule> { ["Artikel"] = new() { Source = "{Artikel}" } } }],
            RunAs = new RunAsAccount(PrincipalKind.User, s.Server.AdminId),
        };
        var id = (string)(await s.Admin.PostAsync("/automations", new { name = "Eingang ERP", definition }).Ok(HttpStatusCode.Created))["id"]!;
        var key = (string)(await s.Admin.PostAsync($"/automations/{id}/key").Ok())["key"]!;
        await s.Admin.PostAsync($"/automations/{id}/activate", new { version = (int)(await s.Admin.GetAsync($"/automations/{id}").Ok())["version"]!, trial = false }).Ok();
        return (id, key);
    }
}
