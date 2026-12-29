// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Tests.History;

/// <summary>Druckverlauf: was aufgezeichnet wird, wer es sieht, wie man es findet.</summary>
public sealed class HistoryTests
{
    internal static Task<SetzereiFixture> StartAsync(DatabaseKind kind, FakePrinters? printers = null) => SetzereiFixture.StartAsync(kind, services: s =>
    {
        printers ??= new FakePrinters();
        s.Remove(s.Single(d => d.ImplementationType == typeof(PrinterGroupTree))); // sonst gäbe es zwei Bäume mit Druckergruppen
        s.AddSingleton<IPrinterDirectory>(printers).AddSingleton<IPrinterStatusSource>(printers).AddSingleton<IHierarchySource>(printers);
    });

    /// <summary>Benutzer mit allgemeinen Rechten und einem Recht an einer Druckergruppe; <c>null</c> = an allen.</summary>
    internal static async Task<TestClient> OperatorAsync(SetzereiFixture server, string? group, PrinterRight right, params string[] permissions)
    {
        var name = "b" + Guid.NewGuid().ToString("N")[..8];
        var user = await server.CreateUserAsync(name);
        await server.Get<RoleService>().CreateAsync(server.System, new RoleInput
        {
            Name = $"Bereich {name}", Permissions = new Optional<IReadOnlyList<string>>(permissions, true), PrinterGroupRights = group is null ? new RoleTree<PrinterRight>([right], []) : new RoleTree<PrinterRight>([], [new(group, null, [right])]),
            Members = new Optional<IReadOnlyList<MemberRef>>([new MemberRef(PrincipalKind.User, user.Id)], true),
        });
        return await server.SignInAsync(name);
    }

    internal static Task SetAsync(SetzereiFixture server, string key, Action<JsonObject> change) => SetAsync(server, server.System, key, change);

    private static async Task SetAsync(SetzereiFixture server, IAccess access, string key, Action<JsonObject> change)
    {
        var service = server.Get<SettingsService>();
        var state = await service.ReadAsync(access, key);
        var value = JsonNode.Parse(SetzereiJson.Write(state.Value))!.AsObject();
        change(value);
        await service.WriteAsync(access, key, value, state.Version);
    }

    [DbTheory]
    public async Task A_job_is_recorded_with_steps_values_and_metadata(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind);
        var admin = await server.SignInAsync();
        var job = await new FakePrinting(server).PrintAsync(record: FakePrinting.Labels("Name", "Müller", "Schmidt"));

        var detail = await admin.GetAsync($"/history/jobs/{job.Id}").Ok();
        Assert.Equal(["queued", "sending", "sent"], detail["steps"]!.AsArray().Select(s => (string)s!["state"]!));
        Assert.Equal("stored", (string)detail["values"]!);
        Assert.Equal(2, (int)detail["labelRows"]!);
        Assert.Equal("good", (string)detail["job"]!["group"]!);
        Assert.Equal("4711", (string)detail["job"]!["metadata"]!["Auftrag"]!);
        Assert.Equal("100x150", (string)detail["job"]!["material"]!["key"]!);
        Assert.NotNull(detail["job"]!["finishedAt"]);

        var labels = await admin.GetAsync($"/history/jobs/{job.Id}/labels?first=2&count=5").Ok();
        var label = Assert.Single(labels["items"]!.AsArray())!;
        Assert.Equal(2, (int)label["number"]!);
        Assert.Equal("Schmidt", (string)label["values"]!["Name"]!);
        Assert.True(label["values"]!.AsObject().ContainsKey("Kennwort") && label["values"]!["Kennwort"] is null);
        Assert.DoesNotContain("geheim", labels.Text);
        Assert.Equal(0L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM history_values WHERE data LIKE '%geheim%'")));

        // Ohne das Recht an den Werten bleibt der Auftrag sichtbar, sein Inhalt nicht.
        var other = await OperatorAsync(server, null, PrinterRight.See, Permissions.HistoryViewAll);
        Assert.Equal("hidden", (string)(await other.GetAsync($"/history/jobs/{job.Id}/labels").Ok())["values"]!);
    }

    [DbTheory]
    public async Task Jobs_are_found_by_text_value_and_metadata(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind);
        var printing = new FakePrinting(server);
        var one = await printing.PrintAsync(record: FakePrinting.Labels("Name", "Größe 100%", "x"));
        var two = await printing.PrintAsync(j => j with { Name = "Regal", Printer = new NamedRef("p3", "Drucker C"), PrinterGroupId = "halle2" }, FakePrinting.Labels("Name", "Zange"), PrintJobState.Sending);
        await printing.MoveAsync(two, PrintJobState.Failed, new ErrorInfo("SET-6001", "common.notFound"));
        var admin = await server.SignInAsync();

        async Task<IEnumerable<string>> Find(TestClient client, string query) =>
            (await client.GetAsync($"/history/jobs?{query}").Ok())["items"]!.AsArray().Select(j => (string)j!["id"]! == one.Id ? "1" : "2").Order();
        Assert.Equal(["1", "2"], await Find(admin, ""));
        Assert.Equal(["1"], await Find(admin, "q=GRÖ%C3%9FE%20100%25"));
        Assert.Equal(["1"], await Find(admin, "filter.value=größe"));
        Assert.Equal(["2"], await Find(admin, "q=regal"));
        Assert.Equal(["2"], await Find(admin, "filter.group=bad"));
        Assert.Equal(["1"], await Find(admin, "filter.state=sent"));
        Assert.Equal(["2"], await Find(admin, "filter.printer=p3"));
        Assert.Equal(["2"], await Find(admin, "filter.error=common.notFound"));
        Assert.Equal(["1", "2"], await Find(admin, "filter.metadata=auftrag%3D4711"));
        Assert.Equal([], await Find(admin, "filter.metadata=auftrag%3D4712"));
        Assert.Equal(["1", "2"], await Find(admin, "filter.material=100x150&sort=labels"));
        Assert.Equal([], await Find(admin, "filter.createdAt=%3E%3D2099-01-01T00:00:00Z"));

        // Nach Werten sucht nur, wer Werte sehen darf – auch die freie Suche verrät sonst nichts.
        var viewer = await OperatorAsync(server, null, PrinterRight.See, Permissions.HistoryViewAll, Permissions.HistoryExport);
        Assert.Equal([], await Find(viewer, "q=zange"));
        Assert.Equal(["1", "2"], await Find(viewer, "q=versandetikett"));
        await viewer.GetAsync("/history/jobs?filter.value=zange").Fails(CommonErrors.Forbidden);

        var facets = (await admin.GetAsync("/history/jobs/facets/printer").Ok())["items"]!.AsArray();
        Assert.Equal(["Drucker A", "Drucker C"], facets.Select(f => (string)f!["label"]!).Order());
    }

    [DbTheory]
    public async Task Rights_and_privacy_limit_what_is_visible(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind);
        var printing = new FakePrinting(server);
        var hall1 = await printing.PrintAsync(j => j with { Printer = new NamedRef("p2", "Drucker B"), PrinterGroupId = "linie", OnBehalfOf = "nachtschicht" });
        var hall2 = await printing.PrintAsync(j => j with { Printer = new NamedRef("p3", "Drucker C"), PrinterGroupId = "halle2" });
        var foreman = await OperatorAsync(server, "halle1", PrinterRight.See, Permissions.HistoryViewAll, Permissions.HistoryExport);
        var list = await foreman.GetAsync("/history/jobs").Ok();
        Assert.Equal(hall1.Id, (string)Assert.Single(list["items"]!.AsArray())!["id"]!);
        await foreman.GetAsync($"/history/jobs/{hall2.Id}").Fails(CommonErrors.NotFound);
        await foreman.GetAsync($"/history/jobs/{hall2.Id}/labels").Fails(CommonErrors.NotFound);

        // Wer nur Eigenes sieht, sieht fremde Aufträge gar nicht.
        var own = await OperatorAsync(server, "halle1", PrinterRight.See, Permissions.HistoryViewOwn);
        Assert.Empty((await own.GetAsync("/history/jobs").Ok())["items"]!.AsArray());

        // Eigene Werte hat man selbst eingegeben; fremde brauchen das Recht.
        var me = (string)(await own.GetAsync("/me").Ok())["id"]!;
        var mine = await printing.PrintAsync(j => j with { CreatedBy = new PrincipalRef(me, "Otto", ActorKind.User) }, FakePrinting.Labels("Charge", "L-1", "L-2"));
        Assert.Contains("L-2", (await own.GetAsync($"/history/jobs/{mine.Id}/labels?count=5").Ok()).Text);
        Assert.Equal("stored", (string)(await own.GetAsync($"/history/jobs/{mine.Id}").Ok())["values"]!);
        Assert.DoesNotContain("geheim", (await own.GetAsync($"/history/jobs/{mine.Id}/labels?count=5").Ok()).Text);
        var supervisor = await OperatorAsync(server, null, PrinterRight.See, Permissions.HistoryViewAll);
        Assert.DoesNotContain("L-2", (await supervisor.GetAsync($"/history/jobs/{mine.Id}/labels?count=5").Ok()).Text);

        await SetAsync(server, "history.recording", v => v["personNames"] = "nobody");
        list = await foreman.GetAsync("/history/jobs").Ok();
        var job = list["items"]![0]!;
        Assert.True((bool)job["personHidden"]!);
        Assert.Null(job["createdBy"]);
        Assert.DoesNotContain("Anna", list.Text);
        Assert.DoesNotContain("nachtschicht", list.Text);
        Assert.Empty((await foreman.GetAsync("/history/jobs?q=anna").Ok())["items"]!.AsArray()); // auch die Suche verrät den Namen nicht
        Assert.Empty((await foreman.GetAsync($"/history/jobs?filter.person={server.AdminId}").Ok())["items"]!.AsArray());
        Assert.DoesNotContain("Anna", (await foreman.GetAsync("/history/jobs/export").Ok()).Text);
        Assert.Contains("Anna", (await (await server.SignInAsync()).GetAsync("/history/jobs").Ok()).Text); // den eigenen Namen sieht jeder

        await SetAsync(server, "history.recording", v => v["recordPersons"] = false);
        var anonymous = await printing.PrintAsync();
        Assert.Null(await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT person_name FROM history_jobs WHERE id = @Id", new { anonymous.Id })));
    }

    [DbTheory]
    public async Task Values_can_be_switched_off_and_hidden_by_pattern(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind);
        var printing = new FakePrinting(server);
        await SetAsync(server, "history.recording", v => v["hiddenFields"] = new JsonArray("*name*"));
        var hidden = await printing.PrintAsync(record: FakePrinting.Labels("Nachname", "Müller"));
        await SetAsync(server, "history.recording", v => v["recordValues"] = false);
        var off = await printing.PrintAsync(record: FakePrinting.Labels("Artikel", "4711"));
        var admin = await server.SignInAsync();
        var labels = await admin.GetAsync($"/history/jobs/{hidden.Id}/labels").Ok();
        Assert.Null(labels["items"]![0]!["values"]!["Nachname"]);
        labels = await admin.GetAsync($"/history/jobs/{off.Id}/labels").Ok();
        Assert.Equal("notRecorded", (string)labels["values"]!);
        Assert.Equal(1L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(DISTINCT job_id) FROM history_values")));
    }

    [DbTheory]
    public async Task Exports_are_safe_for_spreadsheets_and_logged(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind);
        await new FakePrinting(server).PrintAsync(j => j with { Name = "=HYPERLINK(\"http://boese\")" });
        var admin = await server.SignInAsync();
        var csv = await admin.GetAsync("/history/jobs/export?language=de&filter.state=sent").Ok();
        Assert.StartsWith("text/csv", csv.Headers["Content-Type"]);
        Assert.Contains("'=HYPERLINK", csv.Text);
        Assert.Contains(";Drucker A;", csv.Text);
        Assert.Equal(2, csv.Text.Trim().Split("\r\n").Length);
        var lines = await admin.GetAsync("/history/jobs/export?format=jsonl").Ok();
        Assert.Equal("Drucker A", (string)JsonNode.Parse(lines.Text.Trim())!["printer"]!["name"]!);
        var entries = (await admin.GetAsync("/audit?filter.action=history.exported").Ok())["items"]!.AsArray();
        Assert.Equal(2, entries.Count);
        Assert.Equal(1, (int)entries[1]!["details"]!["count"]!);
        await admin.GetAsync("/history/jobs/export?format=xml").Fails(CommonErrors.BadRequest);
        await (await server.SignInWithAsync(Permissions.HistoryViewAll)).GetAsync("/history/jobs/export").Fails(CommonErrors.Forbidden);
    }

    [DbTheory]
    public async Task Inspection_results_are_counted_once(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind);
        var job = await new FakePrinting(server).PrintAsync(record: FakePrinting.Labels("Name", "a", "b"));
        var admin = await server.SignInAsync();
        await admin.PostAsync($"/history/jobs/{job.Id}/inspections", new { items = new object[] { new { label = 1, passed = true, grade = "A" }, new { label = 2, passed = false } } }).Ok();
        await admin.PostAsync($"/history/jobs/{job.Id}/inspections", new { items = new object[] { new { label = 2, passed = true } } }).Ok();
        var detail = await admin.GetAsync($"/history/jobs/{job.Id}").Ok();
        Assert.Equal(2, (int)detail["job"]!["inspection"]!["passed"]!);
        Assert.Equal(0, (int)detail["job"]!["inspection"]!["failed"]!);
        Assert.Equal("A", (string)(await admin.GetAsync($"/history/jobs/{job.Id}/labels").Ok())["items"]![0]!["inspection"]!["grade"]!);
        Assert.False((await admin.PostAsync($"/history/jobs/{job.Id}/inspections", new { items = new object[] { new { label = 9, passed = true } } })).Status == System.Net.HttpStatusCode.NoContent);
    }

    [DbTheory]
    public async Task Reprints_and_originals_know_each_other(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind);
        var printing = new FakePrinting(server);
        var first = await printing.PrintAsync();
        var second = await printing.PrintAsync(j => j with { ReprintOf = first.Id, Source = PrintSource.Reprint });
        var admin = await server.SignInAsync();
        Assert.Equal(second.Id, (string)(await admin.GetAsync($"/history/jobs/{first.Id}").Ok())["reprints"]![0]!["id"]!);
        Assert.Equal(first.Id, (string)(await admin.GetAsync($"/history/jobs/{second.Id}").Ok())["original"]!["id"]!);
    }

    [DbTheory]
    public async Task Events_open_resolve_and_link(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind);
        var log = server.Get<IEventLog>();
        var job = await new FakePrinting(server).PrintAsync();
        var parent = await AppendAsync(new OperationalEvent("automation", "trigger.failed", EventSeverity.Error) { Computer = "PC-9" });
        var printer = new NamedRef("p1", "Drucker A");
        var offline = await AppendAsync(new OperationalEvent("printers", "printer.offline", EventSeverity.Error) { Printer = printer, PrinterGroupId = "halle1", ConditionKey = "offline:p1", JobId = job.Id, ParentId = parent });
        var admin = await server.SignInAsync();
        var detail = await admin.GetAsync($"/history/events/{offline}").Ok();
        Assert.Equal("open", (string)detail["event"]!["status"]!);
        Assert.Equal(parent, (string)detail["parents"]![0]!["id"]!);
        Assert.Equal(job.Id, (string)detail["job"]!["id"]!);
        Assert.Equal(1, (int)(await admin.GetAsync($"/history/jobs/{job.Id}").Ok())["job"]!["errors"]!);

        // Das Ende des Zustands erledigt die Störung von selbst.
        await AppendAsync(new OperationalEvent("printers", "printer.ready", EventSeverity.Info) { Printer = printer, PrinterGroupId = "halle1", ConditionKey = "offline:p1", Resolved = true });
        detail = await admin.GetAsync($"/history/events/{offline}").Ok();
        Assert.Equal("resolved", (string)detail["event"]!["status"]!);
        Assert.Null(detail["event"]!["resolvedBy"]);

        // Von Hand, auch mehrere: Unbekannte melden sich einzeln.
        var bulk = await admin.PostAsync("/history/events/resolve", new { ids = new[] { parent, Ids.New() }, comment = "Leitung getauscht" }).Ok();
        Assert.Contains(CommonErrors.NotFound.Code, bulk.Text);
        detail = await admin.GetAsync($"/history/events/{parent}").Ok();
        Assert.Equal("Leitung getauscht", (string)detail["event"]!["resolvedComment"]!);
        Assert.Equal("Anna Admin", (string)detail["event"]!["resolvedBy"]!["name"]!);
        Assert.Contains((await admin.GetAsync("/audit?filter.action=history.eventResolved").Ok())["items"]!.AsArray(), e => (string)e!["target"]!["id"]! == parent);

        // Drucker anderer Bereiche bleiben unsichtbar.
        var other = await OperatorAsync(server, "halle2", PrinterRight.See, Permissions.HistoryViewAlerts);
        Assert.DoesNotContain("printer.offline", (await other.GetAsync("/history/events").Ok()).Text);
        await other.GetAsync($"/history/events/{offline}").Fails(CommonErrors.NotFound);
        await other.PostAsync($"/history/events/{parent}/resolve", new { }).Fails(CommonErrors.Forbidden);

        async Task<string> AppendAsync(OperationalEvent entry)
        {
            await server.Db.WriteAsync(tx => log.AppendAsync(tx, entry));
            return (await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT id FROM history_events ORDER BY received_at DESC, id DESC LIMIT 1")))!;
        }
    }

    /// <summary>Wer das Ergebnis eines unklaren Auftrags festhält, hat die Störung damit erledigt; ein zweites Mal unklar ist eine neue.</summary>
    [DbTheory]
    public async Task Recording_the_result_closes_the_event(DatabaseKind kind)
    {
        await using var print = await Printing.PrintServer.StartAsync(kind);
        print.Device.AbortAfterBytes = 100;
        print.Device.Mode = Core.Demo.SimulatorMode.Abort;
        var job = await print.PrintAsync();
        await print.UntilAsync(job.Id, PrintJobState.Unclear);
        var admin = await print.Server.SignInAsync();
        Assert.Equal("open", (string)Assert.Single(await EventsAsync())!["status"]!);
        await admin.PostAsync($"/print/jobs/{job.Id}/control", new { action = "confirmPrinted" }).Ok();
        var entry = Assert.Single(await EventsAsync())!;
        Assert.Equal("resolved", (string)entry["status"]!);
        Assert.Equal("Anna Admin", (string)(await admin.GetAsync($"/history/events/{entry["id"]}").Ok())["event"]!["resolvedBy"]!["name"]!);

        async Task<JsonArray> EventsAsync() => (await admin.GetAsync("/history/events?filter.type=job.unclear").Ok())["items"]!.AsArray();
    }

    /// <summary>Dieselbe Meldung mehrfach zugleich, wie nach einem Verbindungsabbruch: Jeder Auftrag zählt genau einmal.</summary>
    [DbTheory]
    public async Task Simultaneous_reports_count_once(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind);
        var client = await OperatorAsync(server, null, PrinterRight.Print, Permissions.ClientConnect, Permissions.ClientPrint, Permissions.HistoryViewAll, Permissions.HistoryViewAlerts);
        for (var round = 0; round < 3; round++)
        {
            var state = round == 0 ? "sending" : "sent"; // erst neu, dann als Änderung, dann unverändert
            await Task.WhenAll(Enumerable.Range(0, 10).SelectMany(n => Enumerable.Range(0, 4).Select(async _ =>
            {
                var answer = await client.PostAsync("/history/reports", new { items = new object[]
                {
                    new { job = new { id = $"j{n}", state, printer = "Drucker A", labels = 3 } },
                    new { @event = new { id = $"e{n}", severity = "error", message = "Farbband leer" } },
                } }).Ok();
                Assert.All(answer["items"]!.AsArray(), i => Assert.True((bool)i!["ok"]!, i!.ToJsonString()));
            })));
        }
        Assert.Equal((10L, 30L, 10L), await server.Db.ReadAsync(async r => (await r.ScalarAsync<long>("SELECT CAST(SUM(jobs) AS BIGINT) FROM report_daily"),
            await r.ScalarAsync<long>("SELECT CAST(SUM(labels) AS BIGINT) FROM report_daily"), await r.ScalarAsync<long>("SELECT CAST(SUM(errors) AS BIGINT) FROM report_errors"))));

        var job = (string)(await client.GetAsync("/history/jobs?limit=1").Ok())["items"]![0]!["id"]!;
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE history_jobs SET label_rows = 20 WHERE id = @job", new { job }));
        await Task.WhenAll(Enumerable.Range(1, 20).Select(n => client.PostAsync($"/history/jobs/{job}/inspections", new { items = new[] { new { label = n, passed = true } } }).Ok()));
        Assert.Equal(20, (int)(await client.GetAsync($"/history/jobs/{job}").Ok())["job"]!["inspection"]!["passed"]!);
    }

    [DbTheory]
    public async Task The_timeline_shows_only_what_each_right_allows(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind);
        await new FakePrinting(server).PrintAsync();
        await server.Db.WriteAsync(tx => server.Get<IEventLog>().AppendAsync(tx, new OperationalEvent("printers", "printer.offline", EventSeverity.Warning) { Printer = new NamedRef("p1", "Drucker A"), PrinterGroupId = "halle1" }));
        async Task<IEnumerable<string>> Kinds(TestClient client, string query = "") =>
            (await client.GetAsync($"/history/activities?limit=200{query}").Ok())["items"]!.AsArray().Select(i => (string)i!["kind"]!).Distinct().Order();
        var admin = await server.SignInAsync();
        Assert.Equal(["audit", "event", "job"], await Kinds(admin));
        Assert.Equal(["event"], await Kinds(admin, "&filter.kind=event"));
        Assert.Equal(["job"], await Kinds(await OperatorAsync(server, null, PrinterRight.See, Permissions.HistoryViewAll)));
        Assert.Equal(["event"], await Kinds(await OperatorAsync(server, null, PrinterRight.See, Permissions.HistoryViewAlerts)));
        Assert.Equal([], await Kinds(await OperatorAsync(server, "halle2", PrinterRight.See, Permissions.HistoryViewAll, Permissions.HistoryViewAlerts)));
        var page = await admin.GetAsync("/history/activities?limit=2").Ok();
        var next = await admin.GetAsync($"/history/activities?limit=2&cursor={Uri.EscapeDataString((string)page["next"]!)}").Ok();
        Assert.Empty(page["items"]!.AsArray().Select(i => (string)i!["id"]!).Intersect(next["items"]!.AsArray().Select(i => (string)i!["id"]!)));
    }

    [DbTheory]
    public async Task Views_are_private_until_shared(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind);
        var admin = await server.SignInAsync();
        var viewer = await server.SignInWithAsync(Permissions.HistoryViewOwn);
        var view = await admin.PostAsync("/history/views", new { list = "history.jobs", name = "Fehler heute", query = new Dictionary<string, string> { ["filter.group"] = "bad" }, columns = new[] { "name" } }).Ok();
        Assert.Empty((await viewer.GetAsync("/history/views?list=history.jobs").Ok())["items"]!.AsArray());
        var id = (string)view["id"]!;
        await admin.PutAsync($"/history/views/{id}", new { list = "history.jobs", name = "Fehler", shared = true, query = new Dictionary<string, string> { ["filter.group"] = "bad" }, version = 1 }).Ok();
        var shared = Assert.Single((await viewer.GetAsync("/history/views?list=history.jobs").Ok())["items"]!.AsArray())!;
        Assert.False((bool)shared["editable"]!);
        Assert.Equal("bad", (string)shared["query"]!["filter.group"]!);
        Assert.Contains((await viewer.DeleteAsync($"/history/views/{id}")).Code, new[] { CommonErrors.Forbidden.Code, CommonErrors.NotFound.Code });
        await viewer.PostAsync("/history/views", new { list = "history.jobs", name = "X", shared = true }).Fails(CommonErrors.Forbidden);
        await admin.DeleteAsync($"/history/views/{id}").Ok();
    }

    [DbTheory]
    public async Task Clients_may_repeat_and_reorder_reports(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind);
        var client = await OperatorAsync(server, null, PrinterRight.Print, Permissions.ClientConnect, Permissions.ClientPrint, Permissions.HistoryViewAll, Permissions.HistoryViewValues, Permissions.HistoryViewAlerts);
        var start = server.Time.GetUtcNow().AddMinutes(-5);
        // Der Abschluss kommt vor dem Beginn an.
        await client.PostAsync("/history/reports", new { items = new object[] { new { job = new { id = "a1", state = "sent", at = start.AddMinutes(1) } } } }).Ok();
        Assert.Empty((await client.GetAsync("/history/jobs").Ok())["items"]!.AsArray());
        var body = new
        {
            items = new object[]
            {
                new { job = new { id = "a1", state = "sending", at = start, createdAt = start, printer = "Drucker A", template = "C:\\Vorlagen\\Regal.plk", computer = "PC-5", items = new[] { new { quantity = 3, values = new { Artikel = "4711" } } } } },
                new { @event = new { id = "e1", severity = "error", message = "Farbband leer", job = "a1", program = "Packplatz" } },
                new { job = new { id = "", state = "sent" } },
            },
        };
        var result = await client.PostAsync("/history/reports", body).Ok();
        Assert.Equal([true, true, false], result["items"]!.AsArray().Select(i => (bool)i!["ok"]!));
        await client.PostAsync("/history/reports", body).Ok();
        var job = Assert.Single((await client.GetAsync("/history/jobs").Ok())["items"]!.AsArray())!;
        Assert.Equal("sent", (string)job["state"]!);
        Assert.Equal(3, (int)job["labels"]!);
        Assert.True((bool)job["reported"]!);
        Assert.Equal("p1", (string)job["printer"]!["id"]!);
        var entry = Assert.Single((await client.GetAsync("/history/events").Ok())["items"]!.AsArray())!;
        Assert.Equal((string)job["id"]!, (string)entry["jobId"]!);
        await (await server.SignInWithAsync(Permissions.HistoryViewAll)).PostAsync("/history/reports", body).Fails(CommonErrors.Forbidden);
    }
}
