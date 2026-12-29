// SPDX-License-Identifier: MIT
using System.Net;
using System.Text.Json.Nodes;
using Setzerei.Core;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Automation;

/// <summary>Anlegen, prüfen, aktivieren, wer was darf.</summary>
public sealed class ManagementTests
{
    [DbTheory]
    public async Task A_draft_may_be_incomplete_and_says_what_is_missing(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var draft = await server.Admin.PostAsync("/automations", new { name = "Neu" }).Ok(HttpStatusCode.Created);
        var id = (string)draft["id"]!;
        Assert.Equal("draft", (string)draft["state"]!);
        Assert.Contains("steps[0].template", draft["problems"]!.AsObject().Select(p => p.Key));
        Assert.Contains("source.folder.root", draft["problems"]!.AsObject().Select(p => p.Key));
        var refused = await server.Admin.PostAsync($"/automations/{id}/activate", new { version = 1, trial = false }).Fails(AutomationErrors.Incomplete);
        Assert.NotEmpty(refused.FieldErrors("steps[0].template"));
        await server.Admin.PostAsync("/automations", new { name = " neu " }).Fails(CommonErrors.NameTaken);

        // Eine Vorlage, ein Drucker und ein Feld, die es nicht gibt, fallen vor dem ersten Druck auf.
        var definition = server.Folder() with { Steps = [AutomationServer.Step("Menge", "Test/Gibt es nicht", "Nirgends"), AutomationServer.Step() with { Values = new Dictionary<string, ValueRule> { ["Farbe"] = new() { Source = "rot" } } }] };
        var saved = await server.Admin.PatchAsync($"/automations/{id}", new { version = 1, definition }).Ok();
        Assert.Equal(["steps[0].printer", "steps[0].template", "steps[1].values.Farbe"], saved["problems"]!.AsObject().Select(p => p.Key).Order());
        await server.Admin.PatchAsync($"/automations/{id}", new { version = 1, description = "alt" }).Fails(CommonErrors.Changed);
    }

    [DbTheory]
    public async Task Draft_active_state_and_history(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var (id, _) = await server.ActivateAsync(server.Folder());
        var changed = await server.Admin.PatchAsync($"/automations/{id}", new { version = await VersionAsync(server, id), definition = server.Folder(f => f with { Pattern = "*.txt" }) }).Ok();
        Assert.True((bool)changed["hasChanges"]!);
        Assert.Equal("*.csv", (string)changed["active"]!["source"]!["folder"]!["pattern"]!);
        server.Drop("a.csv", "Artikel;Menge\n1;1\n"); // der aktive Stand arbeitet weiter
        await server.RunsAsync(id);

        await server.Admin.PostAsync($"/automations/{id}/activate", new { version = await VersionAsync(server, id), trial = false }).Ok();
        server.Drop("b.txt", "Artikel;Menge\n2;1\n");
        await server.RunsAsync(id, 2);
        var versions = (await server.Admin.GetAsync($"/automations/{id}/versions").Ok())["items"]!.AsArray();
        Assert.Equal([(2, true), (1, false)], versions.Select(v => ((int)v!["number"]!, (bool)v["active"]!)));

        await server.Admin.PostAsync($"/automations/{id}/versions/1/restore", new { version = await VersionAsync(server, id) }).Ok();
        var restored = await server.DetailAsync(id);
        Assert.Equal(("*.csv", true, 2), ((string)restored["definition"]!["source"]!["folder"]!["pattern"]!, (bool)restored["hasChanges"]!, (int)restored["activeNumber"]!));
        await server.Admin.PostAsync($"/automations/{id}/discard", new { version = await VersionAsync(server, id) }).Ok();
        Assert.False((bool)(await server.DetailAsync(id))["hasChanges"]!);

        var audit = await server.Admin.GetAsync("/audit?filter.area=automation&limit=100").Ok();
        Assert.Equal(["automation.activated", "automation.activated", "automation.created", "automation.discarded", "automation.updated", "automation.updated"], audit["items"]!.AsArray().Select(e => (string)e!["action"]!).Where(a => a.StartsWith("automation.", StringComparison.Ordinal)).Order());
    }

    [DbTheory]
    public async Task Two_automations_never_share_a_source(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        await server.ActivateAsync(server.Folder(), "Erste");
        var second = (string)(await server.Admin.PostAsync("/automations", new { name = "Zweite", definition = server.Folder(f => f with { Pattern = "a*.csv" }) }).Ok(HttpStatusCode.Created))["id"]!;
        var refused = await server.Admin.PostAsync($"/automations/{second}/activate", new { version = 1, trial = false }).Fails(AutomationErrors.SourceInUse);
        Assert.Contains("Erste", refused.Text);
        await server.Admin.PatchAsync($"/automations/{second}", new { version = 1, definition = server.Folder(f => f with { Pattern = "*.xml" }) }).Ok();
        await server.Admin.PostAsync($"/automations/{second}/activate", new { version = 2, trial = false }).Ok();
    }

    [DbTheory]
    public async Task Nobody_gains_rights_through_an_automation(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var connection = await server.ConnectionAsync();
        var http = await server.ActivateAsync(server.Http(AnswerTime.Printed));
        var run = (string)(await server.SendAsync(http, """{"Artikel":"47110815"}""").Ok())["run"]!;
        var maker = await server.Server.SignInWithAsync(Permissions.AutomationView, Permissions.AutomationManage, Permissions.PrintSubmit);

        // Unter einem mächtigeren Konto drucken, dessen Automatik ändern oder ihren Schlüssel holen: nein.
        await maker.PostAsync("/automations", new { name = "Fremd", definition = server.Http() }).Fails(SecurityErrors.CannotGrant);
        await maker.PatchAsync($"/automations/{http.Id}", new { version = await VersionAsync(server, http.Id), definition = server.Http() }).Fails(SecurityErrors.CannotGrant);
        await maker.PostAsync($"/automations/{http.Id}/key").Fails(SecurityErrors.CannotGrant);
        // Datenverbindungen ohne das Recht dazu: nein, auch nicht über die Probe.
        var own = server.Folder() with { RunAs = null, Source = new SourceDefinition { Kind = SourceKind.Database, Database = new DatabaseTableSource { ConnectionId = connection, Table = "lohn", KeyColumn = "nr" } } };
        await maker.PostAsync("/automations", new { name = "Daten", definition = own }).Fails(CommonErrors.Forbidden);
        await maker.PostAsync("/automations/test-source", new { definition = own }).Fails(CommonErrors.Forbidden);

        var viewer = await server.Server.SignInWithAsync(Permissions.AutomationView);
        var seen = await viewer.GetAsync($"/automation-runs/{run}").Ok();
        Assert.DoesNotContain("47110815", seen.Text); // so lang, dass die Ziffern in keiner Kennung zufällig vorkommen
        Assert.False((bool)seen["inputAvailable"]!);
        await viewer.GetAsync($"/automation-runs/{run}/input").Fails(CommonErrors.Forbidden);
        await viewer.GetAsync("/automation-runs?filter.sender=10").Fails(CommonErrors.Forbidden);
        await viewer.PostAsync($"/automations/{http.Id}/stop").Fails(CommonErrors.Forbidden);

        var keeper = await server.Server.SignInWithAsync(Permissions.AutomationView, Permissions.AutomationControl);
        await keeper.PostAsync($"/automations/{http.Id}/stop").Ok();
        await keeper.PostAsync($"/automations/{http.Id}/start", new { trial = false }).Ok();
        await keeper.DeleteAsync($"/automations/{http.Id}").Fails(CommonErrors.Forbidden);
    }

    [DbTheory]
    public async Task A_new_key_ends_the_old_one_and_copies_have_none(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var http = await server.ActivateAsync(server.Http());
        var key = (string)(await server.Admin.PostAsync($"/automations/{http.Id}/key").Ok())["key"]!;
        await server.SendAsync(http, "{}").Fails(AutomationErrors.KeyInvalid);
        await server.SendAsync((http.Id, key), """{"Artikel":"1"}""").Ok();
        Assert.DoesNotContain(key, (await server.Admin.GetAsync($"/automations/{http.Id}").Ok()).Text);
        Assert.DoesNotContain(key, (await server.Admin.GetAsync("/audit?limit=100").Ok()).Text);
        // Der Schlüssel öffnet nur diese eine Automatik, sonst nichts.
        var client = server.Server.Anonymous();
        client.Bearer = key;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/automations")).Status);

        // Eine Übergangszeit auf Wunsch: beide gelten, und es ist zu sehen, ob der alte noch benutzt wird.
        var renewed = await server.Admin.PostAsync($"/automations/{http.Id}/key", new { graceHours = 24 }).Ok();
        var next = (string)renewed["key"]!;
        Assert.Equal(key[..10], (string)renewed["automation"]!["oldKey"]!["keyStart"]!);
        Assert.Null(renewed["automation"]!["keyUsedAt"]);
        Assert.NotNull(renewed["automation"]!["oldKey"]!["usedAt"]); // von eben
        await server.SendAsync((http.Id, key), """{"Artikel":"2"}""").Ok();
        await server.SendAsync((http.Id, next), """{"Artikel":"3"}""").Ok();
        var both = await server.DetailAsync(http.Id);
        Assert.NotNull(both["keyUsedAt"]);
        Assert.DoesNotContain(SecretKeys.Hash(key), both.ToJsonString());
        server.Server.Time.Advance(TimeSpan.FromHours(25));
        await server.SignInAgainAsync();
        await server.SendAsync((http.Id, key), "{}").Fails(AutomationErrors.KeyInvalid);
        await server.SendAsync((http.Id, next), """{"Artikel":"4"}""").Ok();
        Assert.Null((await server.DetailAsync(http.Id))["oldKey"]);
        // Zweimal hintereinander: Nur der jeweils letzte bekommt eine Übergangszeit, der ältere endet sofort.
        await server.Admin.PostAsync($"/automations/{http.Id}/key", new { graceHours = 24 }).Ok();
        key = (string)(await server.Admin.PostAsync($"/automations/{http.Id}/key", new { graceHours = 24 }).Ok())["key"]!;
        await server.SendAsync((http.Id, next), "{}").Fails(AutomationErrors.KeyInvalid);
        await server.Admin.PostAsync($"/automations/{http.Id}/key", new { graceHours = 721 }).Fails(CommonErrors.Invalid);

        var copy = await server.Admin.PostAsync($"/automations/{http.Id}/copy", new { name = "Kopie" }).Ok(HttpStatusCode.Created);
        Assert.Null(copy["keyStart"]);
        Assert.Equal("draft", (string)copy["state"]!);
        await server.SendAsync(((string)copy["id"]!, key), "{}").Fails(AutomationErrors.KeyInvalid);
    }

    [DbTheory]
    public async Task Errors_show_input_values_only_to_those_who_may_see_them(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var (id, _) = await server.ActivateAsync(server.Folder());
        server.Drop("a.csv", "Artikel;Menge\n4711;Geheim77\n"); // die Menge ist keine Zahl
        server.Drop("b.csv", "Artikel;Menge\nGeheim88;1\n"); // die Vorlage nimmt nur Ziffern
        var runs = await server.RunsAsync(id, 2);
        var paths = new[] { "/automation-runs", $"/automation-runs/{runs[0]["id"]}", $"/automation-runs/{runs[1]["id"]}", "/automations", $"/automations/{id}" };
        var viewer = await server.Server.SignInWithAsync(Permissions.AutomationView);
        foreach (var path in paths) Assert.DoesNotContain("Geheim", (await viewer.GetAsync(path).Ok()).Text);
        // Der Fehler selbst bleibt erkennbar.
        var error = (await viewer.GetAsync(paths[1]).Ok())["error"]!["error"]!;
        Assert.Equal((AutomationErrors.NumberInvalid.Code, "Menge", "…"), ((string)error["code"]!, (string)error["args"]!["field"]!, (string)error["args"]!["value"]!));
        Assert.Contains("Geheim77", (await server.Admin.GetAsync(paths[1]).Ok()).Text);
        Assert.DoesNotContain("Geheim", string.Join(" ", await server.Server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT COALESCE(error, '') || COALESCE(args, '') FROM history_events"))));
    }

    [DbTheory]
    public async Task Guessing_keys_is_slowed_down(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var http = await server.ActivateAsync(server.Http());
        var last = HttpStatusCode.OK;
        for (var i = 0; i < 40 && last != HttpStatusCode.TooManyRequests; i++) last = (await server.SendAsync((http.Id, "sta_" + new string((char)('a' + i % 26), 43)), "{}", address: "10.9.9.9")).Status;
        Assert.Equal(HttpStatusCode.TooManyRequests, last);
        await server.SendAsync(http, """{"Artikel":"1"}""", address: "10.9.9.8").Ok();
    }

    [DbTheory]
    public async Task The_preview_shows_values_jobs_and_label(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var text = "Artikel;Menge;Ziel\n4711;2;A\nABC;1;A\n4713;1;B\n";
        var definition = server.Folder() with { SkipUnmatched = true, Steps = [AutomationServer.Step("Menge") with { Conditions = [new FieldCondition("Ziel", ConditionOperator.Equals, "A")] }] };
        var preview = await server.Admin.PostAsync("/automations/preview", new { definition, text, fileName = "a.csv" }).Ok();
        Assert.Equal((3, 1), ((int)preview["recordCount"]!, (int)preview["skipped"]!));
        Assert.Equal("4711", (string)preview["records"]![0]!["Artikel"]!);
        var problem = preview["errors"]!.AsArray().Single()!;
        Assert.Equal((2, "Artikel"), ((int)problem["record"]!, problem["fields"]!.AsObject().Single().Key));
        var picture = await server.Admin.PostAsync("/automations/preview/label?maxSize=400", new { definition, text }).Ok();
        Assert.Equal("image/png", picture.Headers["Content-Type"]);
        Assert.Empty(server.Device.Jobs);

        var suggested = await server.Admin.PostAsync("/automations/suggest", new { text, fileName = "a.csv" }).Ok();
        Assert.Equal(("csv", ";"), ((string)suggested["kind"]!, (string)suggested["delimiter"]!));

        server.Drop("probe.csv", text);
        var test = await server.Admin.PostAsync("/automations/test-source", new { definition }).Ok();
        Assert.Equal((true, "probe.csv", 1), ((bool)test["ok"]!, (string)test["sampleName"]!, (int)test["count"]!));
        Assert.True(File.Exists(Path.Combine(server.In, "probe.csv")));
        var missing = await server.Admin.PostAsync("/automations/test-source", new { definition = server.Folder(f => f with { Path = "weg" }) }).Ok();
        Assert.Equal(AutomationErrors.FolderUnavailable.Code, (string)missing["error"]!["code"]!);
    }

    [DbTheory]
    public async Task Samples_options_lists_and_bulk_actions(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        await server.ConnectionAsync();
        var (id, _) = await server.ActivateAsync(server.Folder(), "Ordner Halle 1");
        await server.ActivateAsync(server.Http(), "ERP");
        await server.Admin.PutAsync($"/automations/{id}/sample?name=../b.csv", new ByteArrayContent("Artikel\n1\n"u8.ToArray())).Ok();
        Assert.Equal("Artikel\n1\n", (await server.Admin.GetAsync($"/automations/{id}/sample").Ok()).Text);
        Assert.DoesNotContain("/", (string)(await server.DetailAsync(id))["sampleName"]!);

        var options = await server.Admin.GetAsync("/automations/options").Ok();
        Assert.Equal(server.Root, (string)options["folders"]![0]!);
        Assert.Contains(options["accounts"]!.AsArray(), a => (string)a!["id"]! == server.Server.AdminId);
        Assert.Single(options["connections"]!.AsArray());

        Assert.Equal(["ERP"], Names(await server.Admin.GetAsync("/automations?filter.source=http").Ok()));
        Assert.Equal(["ERP", "Ordner Halle 1"], Names(await server.Admin.GetAsync("/automations?filter.state=running&sort=name").Ok()));
        Assert.Equal(["Ordner Halle 1"], Names(await server.Admin.GetAsync("/automations?q=halle").Ok()));
        var ids = (await server.Admin.GetAsync("/automations").Ok())["items"]!.AsArray().Select(a => (string)a!["id"]!).ToList();
        await server.Admin.PostAsync("/automations/bulk", new { action = "stop", ids }).Ok();
        Assert.Equal(2, Names(await server.Admin.GetAsync("/automations?filter.state=stopped").Ok()).Count);
        await server.Admin.PostAsync("/automations/bulk", new { action = "delete", ids }).Ok();
        Assert.Empty(Names(await server.Admin.GetAsync("/automations").Ok()));
    }

    [DbTheory]
    public async Task Errors_are_counted_until_someone_looks(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var (id, _) = await server.ActivateAsync(server.Folder());
        server.Drop("a.csv", "Artikel;Menge\nABC;1\n");
        await server.RunsAsync(id);
        Assert.Equal(1, (int)(await server.DetailAsync(id))["errors"]!);
        var events = await server.Admin.GetAsync("/history/events?filter.type=trigger.failed").Ok();
        var failed = events["items"]![0]!;
        Assert.Equal("Test", (string)failed["origin"]!["name"]!);
        // Die Meldung führt zur Ausführung und nennt Feld und Grund, aber nicht den Wert: Den darf nicht jeder sehen, der Meldungen sieht.
        Assert.Equal((string)(await server.RunsAsync(id))[0]["id"]!, (string)failed["args"]!["run"]!);
        Assert.Equal(AutomationErrors.ValuesInvalid.Code, (string)failed["error"]!["code"]!);
        var reason = Assert.Single(failed["error"]!["args"]!["reasons"]!.AsArray())!;
        Assert.Equal(("automation.fieldReason", "Artikel"), ((string)reason["key"]!, (string)reason["args"]!["field"]!));
        Assert.StartsWith("printing.", (string)reason["args"]!["reason"]!["key"]!, StringComparison.Ordinal);
        Assert.DoesNotContain("ABC", events.Text);
        await server.Admin.PostAsync($"/automations/{id}/acknowledge").Ok();
        Assert.Equal(0, (int)(await server.DetailAsync(id))["errors"]!);
    }

    [Fact]
    public async Task Folders_outside_the_registered_ones_are_refused()
    {
        await using var server = await AutomationServer.StartAsync();
        var created = await server.Admin.PostAsync("/automations", new { name = "Raus", definition = server.Folder(f => f with { Root = Path.GetTempPath() }) }).Ok(HttpStatusCode.Created);
        Assert.Equal("automation.folderNotAllowed", (string)created["problems"]!["source.folder.root"]![0]!["key"]!);
        var up = await server.Admin.PostAsync("/automations", new { name = "Hoch", definition = server.Folder(f => f with { Path = "../.." }) }).Ok(HttpStatusCode.Created);
        Assert.Equal("automation.pathInvalid", (string)up["problems"]!["source.folder.path"]![0]!["key"]!);

        // Nimmt der Verwalter den Ordner weg, endet auch eine laufende Automatik daran.
        var (id, _) = await server.ActivateAsync(server.Folder());
        await server.SettingsAsync("automation.access", new { folders = Array.Empty<string>(), mailServers = Array.Empty<string>(), tcpAddress = "127.0.0.1", tcpFrom = 9200, tcpTo = 9299 });
        await server.Admin.PostAsync($"/automations/{id}/stop").Ok();
        await server.Admin.PostAsync($"/automations/{id}/start", new { trial = false }).Ok();
        await AutomationServer.UntilAsync(async () => (string)(await server.DetailAsync(id))["state"]! == "problem", "nicht mehr erlaubt");
    }

    private static async Task<int> VersionAsync(AutomationServer server, string id) => (int)(await server.DetailAsync(id))["version"]!;

    private static List<string> Names(Answer answer) => [.. answer["items"]!.AsArray().Select(a => (string)a!["name"]!)];
}
