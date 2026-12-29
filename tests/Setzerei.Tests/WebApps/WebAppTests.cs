// SPDX-License-Identifier: MIT
using System.Net;
using Plakette.Core.Data;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Core.WebApps;
using Setzerei.Tests.Library;
using Setzerei.Tests.Printing;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.WebApps;

/// <summary>Anwendungen verwalten und benutzen.</summary>
public sealed class WebAppTests
{
    [DbTheory]
    public async Task An_operator_without_any_role_prints_through_a_web_app_and_nothing_else(DatabaseKind kind)
    {
        await using var s = await WebAppServer.StartAsync(kind);
        var id = await s.PublishAsync(s.Definition() with { Options = new WebAppOptions { Reprint = true } });
        var olga = await s.OperatorAsync();

        Assert.Equal(id, (string)(await olga.GetAsync("/webapps/run").Ok())["apps"]![0]!["id"]!);
        var form = await olga.GetAsync($"/webapps/run/{id}/form?template={s.Template.Id}").Ok();
        Assert.Equal(["Tor 1", "Tor 2"], WebAppServer.Names(form["printers"]));
        Assert.Equal(["Artikel", "Name", "Einheit"], form["fields"]!.AsArray().Select(f => (string)f!["field"]!["name"]!));

        var job = await s.PrintAsync(olga, id, new { Artikel = "4711", Name = "Bolzen" }, quantity: 2).Ok(HttpStatusCode.Created);
        Assert.Contains((string)job["state"]!, new[] { "sent", "printed" });
        Assert.Contains("<4711|Bolzen|Stück>", s.Printed());
        var jobId = (string)job["id"]!;

        // Im Verlauf stehen Person und Anwendung.
        var history = await s.Admin.GetAsync($"/history/jobs/{jobId}").Ok();
        Assert.Equal(("webApp", "webapp", id, "Name olga"), ((string)history["job"]!["source"]!, (string)history["job"]!["origin"]!["kind"]!, (string)history["job"]!["origin"]!["id"]!, (string)history["job"]!["createdBy"]!["name"]!));

        // Alles außerhalb der Anwendung bleibt zu.
        await olga.PostAsync("/print/jobs", new { template = s.Template.Id, printer = s.One.Id, values = new { Artikel = "1" } }).Fails(CommonErrors.Forbidden);
        await olga.GetAsync($"/webapps/{id}").Fails(CommonErrors.Forbidden);
        var other = await s.Server.PutAsync("Lager/Anderes.plakette", WebAppServer.Label());
        await olga.GetAsync($"/webapps/run/{id}/form?template={other.Id}").Fails(CommonErrors.NotFound);
        await olga.PostAsync($"/webapps/run/{id}/print", new { template = other.Id, printer = s.One.Id, values = new { Artikel = "1" } }).Fails(CommonErrors.NotFound);
        var third = await s.AddPrinterAsync("Tor 3");
        Assert.Equal(["webapps.printerNotOffered"], (await s.PrintAsync(olga, id, printer: third.Id).Fails(CommonErrors.Invalid)).FieldErrors("printer"));

        // Letzte Aufträge und Nachdruck, nur die eigenen und auf erlaubten Druckern.
        var jobs = await olga.GetAsync($"/webapps/run/{id}/jobs").Ok();
        Assert.Equal((jobId, true), ((string)jobs["items"]![0]!["id"]!, (bool)jobs["items"]![0]!["canReprint"]!));
        var again = await olga.PostAsync($"/webapps/run/{id}/jobs/{jobId}/reprint?wait=20", new { printer = s.Two.Id, reason = "verschmiert" }).Ok(HttpStatusCode.Created);
        Assert.Contains("<4711|Bolzen|Stück>", s.Printed(1));
        Assert.Equal((string)again["id"]!, (string)(await olga.GetAsync($"/webapps/run/{id}/jobs").Ok())["items"]![0]!["id"]!);
        await s.Admin.PostAsync($"/webapps/run/{id}/jobs/{jobId}/reprint", new { }).Fails(CommonErrors.NotFound);
        await olga.PostAsync($"/webapps/run/{id}/jobs/{jobId}/reprint", new { printer = third.Id }).Fails(CommonErrors.Invalid);
    }

    [Fact]
    public async Task The_server_decides_fixed_hidden_and_required_values()
    {
        await using var s = await WebAppServer.StartAsync();
        var id = await s.PublishAsync(s.Definition(
            new WebAppField { Name = "name", Label = "Was ist drin?", Help = "Kurz und deutlich", Required = true, Value = "" },
            new WebAppField { Name = "Artikel", Mode = WebAppFieldMode.ReadOnly, Value = "900" },
            new WebAppField { Name = "Einheit", Mode = WebAppFieldMode.Hidden, Value = "Karton" }));
        var olga = await s.OperatorAsync();
        var fields = (await olga.GetAsync($"/webapps/run/{id}/form?template={s.Template.Id}").Ok())["fields"]!.AsArray();
        Assert.Equal([("Name", "Was ist drin?", false), ("Artikel", "Artikelnummer", true)], fields.Select(f => ((string)f!["field"]!["name"]!, (string)f["field"]!["label"]!, (bool)f["readOnly"]!)));
        Assert.DoesNotContain("Karton", (await olga.GetAsync($"/webapps/run/{id}/form?template={s.Template.Id}")).Text);

        Assert.Equal(["common.required"], (await s.PrintAsync(olga, id, new { Name = "" }).Fails(CommonErrors.Invalid)).FieldErrors("values.Name"));
        // Feste Werte lassen sich auch an der Seite vorbei nicht ändern.
        var refused = await s.PrintAsync(olga, id, new { Name = "Nägel", Artikel = "1", Einheit = "Palette" }).Fails(CommonErrors.Invalid);
        foreach (var field in new[] { "values.Artikel", "values.Einheit" }) Assert.Equal(["webapps.fieldNotOffered"], refused.FieldErrors(field));
        await s.PrintAsync(olga, id, new { Name = "Nägel" }).Ok();
        Assert.Contains("<900|Nägel|Karton>", s.Printed());
    }

    [Fact]
    public async Task Values_of_a_person_go_before_those_of_a_group()
    {
        await using var s = await WebAppServer.StartAsync();
        var groups = s.Server.Get<GroupService>();
        var first = await groups.CreateAsync(s.Server.System, new GroupInput { Name = "Frühschicht", MemberIds = new Optional<IReadOnlyList<string>>([s.Operator.Id], true) });
        var second = await groups.CreateAsync(s.Server.System, new GroupInput { Name = "Halle 2", MemberIds = new Optional<IReadOnlyList<string>>([s.Operator.Id], true) });
        var id = await s.PublishAsync(s.Definition(new WebAppField { Name = "Einheit", Value = "Kiste" }),
            new WebAppMember { Kind = WebAppMemberKind.Group, Id = first.Id, PrinterIds = [s.Two.Id], Values = [new("Name", "früh", true), new("Einheit", "Sack", false)] },
            new WebAppMember { Kind = WebAppMemberKind.Group, Id = second.Id, Values = [new("Name", "halle", false)] },
            WebAppServer.Person(s.Operator.Id, new WebAppMemberValue("einheit", "Fass", false)));
        var olga = await s.OperatorAsync();
        var form = await olga.GetAsync($"/webapps/run/{id}/form?template={s.Template.Id}").Ok();
        Assert.Equal([("Einheit", "Fass", false), ("Artikel", "", false), ("Name", "früh", true)], form["fields"]!.AsArray().Select(f => ((string)f!["field"]!["name"]!, (string)f["field"]!["default"]!, (bool)f["readOnly"]!)));
        Assert.Equal(["Tor 2"], WebAppServer.Names(form["printers"]));
        Assert.Equal(s.Two.Id, (string)form["printerId"]!);
        await s.PrintAsync(olga, id, printer: s.Two.Id).Ok();
        Assert.Contains("<100|früh|Fass>", s.Printed(1));
        await s.PrintAsync(olga, id, printer: s.One.Id).Fails(CommonErrors.Invalid);

        var effective = await s.Admin.GetAsync($"/webapps/{id}/effective/{s.Operator.Id}").Ok();
        Assert.Equal(["Name olga", "Frühschicht", "Halle 2"], WebAppServer.Names(effective["through"]));
        var name = effective["values"]!.AsArray().Single(v => (string)v!["name"]! == "Name")!;
        Assert.Equal(("früh", "Frühschicht", "Halle 2"), ((string)name["value"]!, (string)name["from"]!, (string)name["overruled"]![0]!));
    }

    [DbTheory]
    public async Task Choices_come_from_a_data_connection_and_fill_other_fields(DatabaseKind kind)
    {
        await using var s = await WebAppServer.StartAsync(kind);
        var id = await s.PublishAsync(s.Definition(
            new WebAppField { Name = "Einheit", Lookup = new WebAppLookup { ConnectionId = s.ConnectionId, Column = "Einheit" } },
            new WebAppField { Name = "Artikel", Lookup = new WebAppLookup { ConnectionId = s.ConnectionId, Column = "Nr", LabelColumn = "Name", Filters = [new("Einheit", "Einheit")], Fill = [new("Name", "Name")] } },
            new WebAppField { Name = "Name", Mode = WebAppFieldMode.Hidden }));
        var olga = await s.OperatorAsync();

        var units = await olga.PostAsync($"/webapps/run/{id}/lookup", new { template = s.Template.Id, field = "Einheit" }).Ok();
        Assert.Equal(["Meter", "Stück"], WebAppServer.Names(units["items"], "value"));
        var articles = await olga.PostAsync($"/webapps/run/{id}/lookup", new { template = s.Template.Id, field = "Artikel", values = new { Einheit = "Stück" } }).Ok();
        Assert.Equal([("200", "Mutter"), ("100", "Schraube")], articles["items"]!.AsArray().Select(a => ((string)a!["value"]!, (string)a["label"]!)));
        Assert.Single((await olga.PostAsync($"/webapps/run/{id}/lookup", new { template = s.Template.Id, field = "Artikel", values = new { Einheit = "Stück" }, search = "schr" }).Ok())["items"]!.AsArray());
        await olga.PostAsync($"/webapps/run/{id}/lookup", new { template = s.Template.Id, field = "Name" }).Fails(WebAppsErrors.NotOffered);

        await s.PrintAsync(olga, id, new { Einheit = "Stück", Artikel = "100" }).Ok();
        Assert.Contains("<100|Schraube|Stück>", s.Printed());
        // Der Artikel gehört nicht zur gewählten Einheit bzw. steht in keiner Zeile.
        Assert.Equal(["webapps.valueUnknown"], (await s.PrintAsync(olga, id, new { Einheit = "Meter", Artikel = "100" }).Fails(CommonErrors.Invalid)).FieldErrors("values.Artikel"));
        Assert.Equal(["webapps.valueUnknown"], (await s.PrintAsync(olga, id, new { Einheit = "Stück", Artikel = "999" }).Fails(CommonErrors.Invalid)).FieldErrors("values.Artikel"));
    }

    [DbTheory]
    public async Task Chosen_records_are_printed_with_their_quantities(DatabaseKind kind)
    {
        await using var s = await WebAppServer.StartAsync(kind);
        var definition = s.Definition() with
        {
            Records = new WebAppRecords { ConnectionId = s.ConnectionId, KeyColumn = "Nr", Columns = ["Nr", "Name"], Fields = [new("Nr", "Artikel"), new("Name", "Name")], QuantityColumn = "Menge" }, Options = new WebAppOptions { MaxLabels = 6 },
        };
        var id = await s.PublishAsync(definition);
        var olga = await s.OperatorAsync();
        var form = await olga.GetAsync($"/webapps/run/{id}/form?template={s.Template.Id}").Ok();
        Assert.Equal("Einheit", (string)form["fields"]!.AsArray().Single()!["field"]!["name"]!);
        var records = await olga.PostAsync($"/webapps/run/{id}/records", new { template = s.Template.Id }).Ok();
        Assert.Equal([("100", 2), ("200", 1), ("300", 3)], records["items"]!.AsArray().Select(r => ((string)r!["key"]!, (int)r["quantity"]!)));

        var none = new Dictionary<string, string>();
        var job = await s.PrintAsync(olga, id, none, records: new[] { new { key = "300", quantity = 2 }, new { key = "100", quantity = 1 } }).Ok();
        Assert.Equal(3, (int)job["labels"]!);
        var printed = s.Printed();
        Assert.True(printed.IndexOf("<300|Kabel|Stück>", StringComparison.Ordinal) < printed.IndexOf("<100|Schraube|Stück>", StringComparison.Ordinal), printed);

        Assert.Equal(["webapps.recordRequired"], (await s.PrintAsync(olga, id, none).Fails(CommonErrors.Invalid)).FieldErrors("records"));
        Assert.Equal(["webapps.tooManyLabels"], (await s.PrintAsync(olga, id, none, records: new[] { new { key = "300", quantity = 4 }, new { key = "100", quantity = 3 } }).Fails(CommonErrors.Invalid)).FieldErrors("records"));
        await s.PrintAsync(olga, id, none, records: new[] { new { key = "777" } }).Fails(WebAppsErrors.RecordsGone);
    }

    [Fact]
    public async Task Drafts_stay_drafts_until_they_are_published()
    {
        await using var s = await WebAppServer.StartAsync();
        var id = await s.PublishAsync(s.Definition());
        var olga = await s.OperatorAsync();
        await s.Admin.PatchAsync($"/webapps/{id}", new { draft = s.Definition(new WebAppField { Name = "Name", Mode = WebAppFieldMode.Hidden }) }, await s.MatchAsync(id)).Ok();
        Assert.True((bool)(await s.Admin.GetAsync("/webapps").Ok())["items"]![0]!["changed"]!);
        Assert.Equal(3, (await olga.GetAsync($"/webapps/run/{id}/form?template={s.Template.Id}").Ok())["fields"]!.AsArray().Count);
        await s.PublishAsync(id);
        Assert.Equal(2, (await olga.GetAsync($"/webapps/run/{id}/form?template={s.Template.Id}").Ok())["fields"]!.AsArray().Count);

        await s.Admin.PostAsync($"/webapps/{id}/withdraw").Ok();
        await s.PrintAsync(olga, id).Fails(WebAppsErrors.NotPublished);
        Assert.Empty((await olga.GetAsync("/webapps/run").Ok())["apps"]!.AsArray());
        await s.Admin.PostAsync($"/webapps/{id}/resume").Ok();
        await s.PrintAsync(olga, id).Ok();
        await s.MembersAsync(id);
        await s.PrintAsync(olga, id).Fails(CommonErrors.NotFound);

        // Ohne Vorlage lässt sich nichts veröffentlichen, und der Grund steht am Feld.
        var empty = await s.Admin.PostAsync("/webapps", new { name = "Leer" }).Ok(HttpStatusCode.Created);
        var refused = await s.Admin.PostAsync($"/webapps/{(string)empty["id"]!}/publish", null, ("If-Match", "\"1\"")).Fails(CommonErrors.Invalid);
        Assert.Equal(["webapps.hint.noSource"], refused.FieldErrors("draft.sources"));
    }

    [Fact]
    public async Task A_folder_offers_new_templates_at_once_and_drafts_only_on_request()
    {
        await using var s = await WebAppServer.StartAsync();
        var folder = await s.Server.FolderAsync("Lager");
        var definition = s.Definition() with { Sources = [new WebAppSource(WebAppSourceKind.Folder, folder)] };
        var id = await s.PublishAsync(definition);
        var olga = await s.OperatorAsync();
        await s.Server.PutAsync("Lager/Regal/Fach.plakette", WebAppServer.Label());
        var detail = await olga.GetAsync($"/webapps/run/{id}").Ok();
        Assert.Equal([("Artikel", "Lager"), ("Fach", "Lager/Regal")], detail["templates"]!.AsArray().Select(t => ((string)t!["name"]!, (string)t["folder"]!)));
        Assert.Equal(["Fach"], WebAppServer.Names((await olga.GetAsync($"/webapps/run/{id}?q=regal").Ok())["templates"]));
        await s.ChangeAsync(id, definition with { Sources = [new WebAppSource(WebAppSourceKind.Folder, folder) { Subfolders = false }] });
        Assert.Equal(["Artikel"], WebAppServer.Names((await olga.GetAsync($"/webapps/run/{id}").Ok())["templates"]));
        await olga.GetAsync($"/webapps/run/{id}/image?template={s.Template.Id}").Ok();
    }

    [Fact]
    public async Task Nobody_shares_what_he_may_not_use_himself()
    {
        await using var s = await WebAppServer.StartAsync();
        var folder = await s.Server.FolderAsync("Geheim");
        var secret = await s.Server.PutAsync("Geheim/Plan.plakette", WebAppServer.Label());
        var (name, _) = await s.Server.AccountAsync(Samples.Reader, [Permissions.WebAppsView, Permissions.WebAppsManage], (folder, []));
        var editor = await s.Server.SignInAsync(name);
        var refused = await editor.PostAsync("/webapps", new { name = "Schlau", draft = new { sources = new[] { new { kind = "file", id = secret.Id } } } }).Fails(WebAppsErrors.CannotShare);
        Assert.DoesNotContain("Geheim", refused.Text);
        await editor.PostAsync("/webapps", new { name = "Schlau", draft = new { printers = new { printerIds = new[] { s.One.Id } } } }).Fails(WebAppsErrors.CannotShare);
        await editor.PostAsync("/webapps/variables", new { sources = new[] { new { kind = "file", id = secret.Id } } }).Fails(CommonErrors.NotFound);
        await editor.PostAsync("/webapps", new { name = "Schlau", draft = new { fields = new[] { new { name = "Artikel", lookup = new { connectionId = s.ConnectionId, column = "Nr" } } } } }).Fails(WebAppsErrors.CannotWidenData);

        // Was ein anderer freigegeben hat, darf er weiter bearbeiten, aber nicht erweitern.
        var id = await s.PublishAsync(s.Definition());
        await editor.PatchAsync($"/webapps/{id}", new { draft = s.Definition(new WebAppField { Name = "Name", Label = "Inhalt" }) }, await s.MatchAsync(id)).Ok();
        var third = await s.AddPrinterAsync("Tor 3");
        await editor.PatchAsync($"/webapps/{id}", new { draft = s.Definition() with { Printers = new WebAppPrinters { PrinterIds = [s.One.Id, third.Id] } } }, await s.MatchAsync(id)).Fails(WebAppsErrors.CannotShare);
        await editor.PutAsync($"/webapps/{id}/members", new { members = new[] { new { kind = "user", id = s.Operator.Id, printerIds = new[] { third.Id } } } }, await s.MatchAsync(id)).Fails(WebAppsErrors.CannotShare);
    }

    [DbTheory]
    public async Task Who_may_change_a_template_does_not_read_files_with_the_rights_of_the_publisher(DatabaseKind kind)
    {
        await using var s = await WebAppServer.StartAsync(kind);
        var (labels, secret, pictures) = (await s.Server.FolderAsync("Etiketten"), await s.Server.FolderAsync("Geheim"), await s.Server.FolderAsync("Bilder"));
        await s.Server.PutAsync("Geheim/loehne.csv", Samples.Text("Nr,Name\n1,GEHALT-XYZ\n"));
        await s.Server.PutAsync("Bilder/namen.csv", Samples.Text("Nr,Name\n1,OFFEN-XYZ\n"));
        var template = await s.Server.PutAsync("Etiketten/Harmlos.plakette", Samples.Template());
        var (eve, rights) = await s.Server.AccountAsync([], [Permissions.PrintSubmit], (labels, Samples.Editor), (pictures, Samples.Reader));
        var id = await s.PublishAsync(s.Definition() with { Sources = [new WebAppSource(WebAppSourceKind.File, template.Id)] }, WebAppServer.Person(rights.Actor.UserId!));
        var client = await s.Server.SignInAsync(eve);
        Task<Answer> PrintAsync() => client.PostAsync($"/webapps/run/{id}/print?wait=20", new { template = template.Id, printer = s.One.Id, values = new { Artikel = "1" } });
        await PrintAsync().Ok();

        // Der Verfasser darf den Ordner nicht lesen: nichts davon kommt aufs Etikett, weder im Druck noch im Bild.
        await s.Server.PutAsync("Etiketten/Harmlos.plakette", With("../Geheim/loehne.csv"), rights, UploadConflict.Revision);
        Assert.Contains("library.issue.fileMissing", (await PrintAsync()).Text, StringComparison.Ordinal);
        Assert.NotEqual(HttpStatusCode.OK, (await client.GetAsync($"/webapps/run/{id}/image?template={template.Id}")).Status);
        Assert.DoesNotContain("GEHALT-XYZ", s.Printed(), StringComparison.Ordinal);
        // Wer jetzt veröffentlicht, gibt den Ordner frei und erfährt das vorher.
        var hint = Assert.Single((await s.Admin.GetAsync($"/webapps/{id}").Ok())["hints"]!.AsArray(), h => (string)h!["text"]!["key"]! == "webapps.hint.assetFolder");
        Assert.Equal("Geheim", (string)hint!["text"]!["args"]!["folder"]!);

        // Was er lesen darf, kommt von selbst dazu und bleibt, auch wenn sein Konto später gesperrt ist.
        await s.Server.PutAsync("Etiketten/Harmlos.plakette", With("../Bilder/namen.csv"), rights, UploadConflict.Revision);
        await PrintAsync().Ok();
        Assert.Contains("OFFEN-XYZ", s.Printed(), StringComparison.Ordinal);
        Assert.DoesNotContain((await s.Admin.GetAsync($"/webapps/{id}").Ok())["hints"]!.AsArray(), h => (string)h!["text"]!["key"]! == "webapps.hint.assetFolder");
        Assert.Equal(1L, await s.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'webApp.assetsAdded'")));
        await s.MembersAsync(id, WebAppServer.Person(s.Operator.Id));
        await s.Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE security_users SET status = 'locked' WHERE id = @UserId", new { rights.Actor.UserId }));
        client = await s.OperatorAsync();
        await PrintAsync().Ok();

        // Ausdrücklich freigegeben gilt.
        await s.Server.PutAsync("Etiketten/Harmlos.plakette", With("../Geheim/loehne.csv"), conflict: UploadConflict.Revision);
        await PrintAsync().Fails(LibraryErrors.TemplateInvalid);
        await s.PublishAsync(id);
        await PrintAsync().Ok();
        Assert.Contains("GEHALT-XYZ", s.Printed(), StringComparison.Ordinal);

        static byte[] With(string file) => Samples.Template("{Daten.Name}", l => l.Databases.Add(new DatabaseSource
        {
            Name = "Daten", Kind = Plakette.Core.Data.DatabaseKind.Csv, Connection = new DatabaseConnection { FilePath = file },
            Tables = [new DatabaseTable { Name = "", Fields = [new DatabaseField { Name = "Nr" }, new DatabaseField { Name = "Name" }] }],
        }));
    }

    [Fact]
    public async Task Networks_limits_and_recorded_values_are_respected()
    {
        await using var s = await WebAppServer.StartAsync();
        var definition = s.Definition() with { Networks = ["10.1.0.0/16"], Options = new WebAppOptions { RecordValues = false, AskQuantity = false, Quantity = 2, MaxLabels = 5 } };
        var id = await s.PublishAsync(definition);
        var outside = await s.Server.SignInAsync("olga", address: "192.168.7.7");
        await outside.GetAsync($"/webapps/run/{id}").Fails(WebAppsErrors.NetworkDenied);
        Assert.Empty((await outside.GetAsync("/webapps/run").Ok())["apps"]!.AsArray());
        var inside = await s.Server.SignInAsync("olga", address: "10.1.2.3");
        var job = await s.PrintAsync(inside, id, quantity: 5).Ok(); // die Stückzahl steht fest
        Assert.Equal(2, (int)job["labels"]!);
        var history = await s.Admin.GetAsync($"/history/jobs/{(string)job["id"]!}").Ok();
        Assert.Equal("notRecorded", (string)history["values"]!);
        Assert.Equal(0L, await s.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM print_job_inputs WHERE job_id = @id AND input LIKE '%100%'", new { id = (string)job["id"]! })));
        Assert.Equal(1L, await s.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'webApp.valuesOff'")));

        var refused = await s.Admin.PatchAsync($"/webapps/{id}", new { draft = definition with { Networks = [] } }, await s.MatchAsync(id)).Fails(CommonErrors.Invalid);
        Assert.Equal(["webapps.networksEmpty"], refused.FieldErrors("draft.networks"));
    }

    [Fact]
    public async Task Pressing_print_twice_prints_once()
    {
        await using var s = await WebAppServer.StartAsync();
        var id = await s.PublishAsync(s.Definition());
        var olga = await s.OperatorAsync();
        var body = new { template = s.Template.Id, printer = s.One.Id, values = new { Artikel = "1" } };
        var first = await olga.PostAsync($"/webapps/run/{id}/print?wait=20", body, ("Idempotency-Key", "taste-1")).Ok(HttpStatusCode.Created);
        var second = await olga.PostAsync($"/webapps/run/{id}/print?wait=20", body, ("Idempotency-Key", "taste-1")).Ok(HttpStatusCode.OK);
        Assert.Equal((string)first["id"]!, (string)second["id"]!);
        Assert.Single(s.FirstDevice.Jobs);

        // Nach dem Neuladen der Seite: Ist dieser Druck angekommen? Nur der eigene ist zu sehen.
        await s.PrintAsync(olga, id).Ok(HttpStatusCode.Created);
        async Task<string[]> FindAsync(TestClient client, string key) => [.. WebAppServer.Names((await client.GetAsync($"/webapps/run/{id}/jobs?key={key}").Ok())["items"], "id")];
        Assert.Equal([(string)first["id"]!], await FindAsync(olga, "taste-1"));
        Assert.Empty(await FindAsync(olga, "taste-2"));
        await s.MembersAsync(id, WebAppServer.Person(s.Operator.Id), WebAppServer.Person((string)(await s.Admin.GetAsync("/me").Ok())["id"]!));
        Assert.Empty(await FindAsync(s.Admin, "taste-1"));
    }

    [Fact]
    public async Task Many_new_people_need_a_confirmation_and_assignments_work_from_the_person()
    {
        await using var s = await WebAppServer.StartAsync();
        var id = await s.PublishAsync(s.Definition(), new WebAppMember { Kind = WebAppMemberKind.User, Id = s.Server.AdminId });
        var people = new List<string>();
        for (var i = 0; i < 20; i++) people.Add((await s.Server.CreateUserAsync($"p{i}")).Id);
        var group = await s.Server.Get<GroupService>().CreateAsync(s.Server.System, new GroupInput { Name = "Alle", MemberIds = new Optional<IReadOnlyList<string>>(people, true) });
        var members = new[] { new { kind = "group", id = group.Id } };
        var refused = await s.Admin.PutAsync($"/webapps/{id}/members", new { members }, await s.MatchAsync(id)).Fails(WebAppsErrors.ConfirmMany);
        Assert.Contains("20", refused.Text);
        await s.Admin.PutAsync($"/webapps/{id}/members", new { members, confirmed = true }, await s.MatchAsync(id)).Ok();

        var through = await s.Admin.GetAsync($"/webapps/assignments/user/{people[0]}").Ok();
        Assert.Equal((false, "Alle"), ((bool)through["items"]![0]!["direct"]!, (string)through["items"]![0]!["through"]![0]!));
        await s.Admin.PutAsync($"/webapps/assignments/user/{s.Operator.Id}", new { appIds = new[] { id } }).Ok();
        await s.PrintAsync(await s.OperatorAsync(), id).Ok();
        await s.Admin.PutAsync($"/webapps/assignments/user/{s.Operator.Id}", new { appIds = Array.Empty<string>() }).Ok();
        await s.PrintAsync(await s.OperatorAsync(), id).Fails(CommonErrors.NotFound);
    }

    [Fact]
    public async Task Members_go_out_and_come_back_as_a_table()
    {
        await using var s = await WebAppServer.StartAsync();
        var id = await s.PublishAsync(s.Definition());
        var name = (string)(await s.Admin.GetAsync($"/webapps/{id}").Ok())["name"]!;
        var file = await s.Admin.GetAsync("/webapps/members/export?language=en").Ok();
        Assert.Contains("olga", file.Text);
        Assert.Equal("same", (string)(await s.Admin.PostAsync("/webapps/members/import/preview", new { text = file.Text }).Ok())["rows"]![0]!["action"]!);

        var group = await s.Server.Get<GroupService>().CreateAsync(s.Server.System, new GroupInput { Name = "Versand" });
        var text = $"app;kind;member;printers\n{name};user;OLGA;Tor 2\n{name};group;Versand;\n{name};user;niemand;\nGibt es nicht;user;olga;\n{name};role;Administrator;Tor 9\n";
        var preview = await s.Admin.PostAsync("/webapps/members/import/preview", new { text }).Ok();
        Assert.Equal(["update", "add", "error", "error", "error"], WebAppServer.Names(preview["rows"], "action"));
        await s.Admin.PostAsync("/webapps/members/import", new { text }).Ok();
        var detail = await s.Admin.GetAsync($"/webapps/{id}").Ok();
        Assert.Equal([(s.Operator.Id, 1), (group.Id, 0)], detail["memberList"]!.AsArray().Select(m => ((string)m!["id"]!, m["printerIds"]!.AsArray().Count)));
        await s.Admin.PostAsync("/webapps/members/import", new { text = "a;b\n1;2" }).Fails(WebAppsErrors.FileInvalid);
    }

    [Fact]
    public async Task A_missing_file_is_reported_and_unknown_fields_are_pointed_out()
    {
        await using var s = await WebAppServer.StartAsync();
        var id = await s.PublishAsync(s.Definition(new WebAppField { Name = "Farbe" }));
        Assert.Contains("webapps.hint.fieldUnknown", (await s.Admin.GetAsync($"/webapps/{id}").Ok())["hints"]!.ToJsonString());
        await s.Server.Get<TrashService>().DeleteAsync(s.Server.System, [s.Template.Id], []);
        Assert.True((bool)(await s.Admin.GetAsync("/webapps").Ok())["items"]![0]!["broken"]!);
        Assert.Contains("webapps.hint.fileMissing", (await s.Admin.GetAsync($"/webapps/{id}").Ok())["hints"]!.ToJsonString());
        await s.PrintAsync(await s.OperatorAsync(), id).Fails(CommonErrors.NotFound);
        await s.Admin.PostAsync($"/webapps/{id}/publish", null, await s.MatchAsync(id)).Fails(CommonErrors.Invalid);
    }

    [Fact]
    public async Task Values_the_template_refuses_are_pointed_out()
    {
        await using var s = await WebAppServer.StartAsync();
        var template = await s.Server.PutAsync("Lager/Auswahl.plakette", Samples.Bytes(StubTemplates.Document(60, 30,
            [new PromptVariable { Name = "Einheit", Prompt = "Einheit", DefaultValue = "Stück", Choices = ["Stück", "Meter"], ChoicesOnly = true }, new PromptVariable { Name = "Platz", Prompt = "Platz", MaxLength = 3 }],
            new TextItem { X = 3, Y = 3, Content = "{Einheit} {Platz}", FontHeightMm = 4 })));
        WebAppDefinition With(string unit, string place) => s.Definition(new WebAppField { Name = "Einheit", Mode = WebAppFieldMode.ReadOnly, Value = unit }, new WebAppField { Name = "Platz", Value = place }) with { Sources = [new WebAppSource(WebAppSourceKind.File, template.Id)] };
        async Task<string[]> RefusedAsync(string id) => [.. (await s.Admin.GetAsync($"/webapps/{id}").Ok())["hints"]!.AsArray().Where(h => (string)h!["text"]!["key"]! == "webapps.hint.valueRefused").Select(h => (string)h!["text"]!["args"]!["value"]!)];

        var id = await s.PublishAsync(With("Meter", "A12"));
        Assert.Empty(await RefusedAsync(id));
        await s.ChangeAsync(id, With("Karton", "A123"));
        Assert.Equal(["Karton", "A123"], await RefusedAsync(id));
    }

    [Fact]
    public async Task Roles_can_be_chosen_without_the_right_to_manage_them()
    {
        await using var s = await WebAppServer.StartAsync();
        await s.Server.CreateUserAsync("gerda", Permissions.WebAppsManage);
        var gerda = await s.Server.SignInAsync("gerda");
        Assert.Contains("security.role.operator", (await gerda.GetAsync("/webapps/roles").Ok()).Text);
        await (await s.OperatorAsync()).GetAsync("/webapps/roles").Fails(CommonErrors.Forbidden);
    }

    [Fact]
    public async Task Copies_changes_and_bulk_actions_behave_like_everywhere()
    {
        await using var s = await WebAppServer.StartAsync();
        var id = await s.PublishAsync(s.Definition());
        var name = (string)(await s.Admin.GetAsync($"/webapps/{id}").Ok())["name"]!;
        await s.Admin.PostAsync("/webapps", new { name = name.ToUpperInvariant() }).Fails(CommonErrors.NameTaken);
        await s.Admin.PatchAsync($"/webapps/{id}", new { name = "Neu", version = 1 }).Fails(CommonErrors.Changed);
        var copy = await s.Admin.PostAsync($"/webapps/{id}/duplicate", new { name = "Kopie" }).Ok(HttpStatusCode.Created);
        Assert.Equal(("draft", 1), ((string)copy["state"]!, (int)copy["members"]!));
        var bulk = await s.Admin.PostAsync("/webapps/bulk", new { action = "withdraw", ids = new[] { id, (string)copy["id"]! } }).Ok();
        Assert.Contains("SET-5000", bulk.Text);
        await s.Admin.PostAsync("/webapps/bulk", new { action = "delete", ids = new[] { id, (string)copy["id"]! } }).Ok();
        Assert.Empty((await s.Admin.GetAsync("/webapps").Ok())["items"]!.AsArray());
    }
}
