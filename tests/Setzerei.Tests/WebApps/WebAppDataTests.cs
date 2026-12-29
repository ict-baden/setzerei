// SPDX-License-Identifier: MIT
using System.Net;
using Setzerei.Core;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Core.WebApps;
using Setzerei.Tests.Library;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.WebApps;

/// <summary>Daten aus Verbindungen: Es wird die gewählte Zeile gedruckt, niemand sieht fremde, und niemand gibt mehr frei, als er darf.</summary>
public sealed class WebAppDataTests
{
    private const string Orders = "Nr;Charge;Lager;Kunde\n4711;Charge 08 (alt);Nord;Eisen\n4711;Charge 12 (neu);Süd;Eisen\n5000;Charge 20;Nord;Elektro\n6000;gleich;Ost;Eisen\n6000;gleich;West;Eisen\nABC;Großes;Nord;Eisen\n";

    private static async Task<string> ConnectAsync(WebAppServer s, string name, string text)
    {
        await s.Server.PutAsync($"Daten/{name}.csv", Samples.Text(text));
        return (string)(await s.Admin.PostAsync("/connections", new { name, kind = "csv", textFile = new { delimiter = ";" }, targets = new[] { new { file = $"Daten/{name}.csv" } } }).Ok(HttpStatusCode.Created))["id"]!;
    }

    private static Task<Answer> LookupAsync(WebAppServer s, TestClient client, string id, string field, object? values = null, string? search = null, bool exact = false, string? template = null) =>
        client.PostAsync($"/webapps/run/{id}/lookup", new { template = template ?? s.Template.Id, field, values, search, exact }).Ok();

    private static string[] Values(Answer answer, string property = "value") => [.. WebAppServer.Names(answer["items"], property)];

    [DbTheory]
    public async Task The_chosen_row_is_printed_when_a_value_occurs_twice(DatabaseKind kind)
    {
        await using var s = await WebAppServer.StartAsync(kind);
        var orders = await ConnectAsync(s, "Aufträge", Orders);
        var id = await s.PublishAsync(s.Definition(
            new WebAppField { Name = "Artikel", Lookup = new WebAppLookup { ConnectionId = orders, Column = "Nr", LabelColumn = "Charge", Fill = [new("Charge", "Name"), new("Lager", "Einheit")] } },
            new WebAppField { Name = "Name", Mode = WebAppFieldMode.ReadOnly }, new WebAppField { Name = "Einheit", Mode = WebAppFieldMode.Hidden }));
        var olga = await s.OperatorAsync();
        Task<Answer> PrintAsync(object values, object? rows = null) => olga.PostAsync($"/webapps/run/{id}/print?wait=20", new { template = s.Template.Id, printer = s.One.Id, values, rows });

        var found = await LookupAsync(s, olga, id, "Artikel", search: "4711");
        Assert.Equal(["Charge 08 (alt)", "Charge 12 (neu)"], Values(found, "label"));
        Assert.DoesNotContain("Süd", found.Text); // Verborgenes bleibt verborgen
        var row = (string)found["items"]![1]!["row"]!;
        await PrintAsync(new { Artikel = "4711" }, new { Artikel = row }).Ok();
        Assert.Contains("<4711|Charge 12 (neu)|Süd>", s.Printed());

        // Die Vorschau zeigt kein Etikett, das so nicht gedruckt würde.
        Assert.Equal(["webapps.valueAmbiguous"], (await olga.PostAsync($"/webapps/run/{id}/preview", new { template = s.Template.Id, values = new { Artikel = "4711" } }).Fails(CommonErrors.Invalid)).FieldErrors("values.Artikel"));

        // Ohne gewählte Zeile wird nicht geraten, und die Zeile eines anderen Werts zählt nicht.
        Assert.Equal(["webapps.valueAmbiguous"], (await PrintAsync(new { Artikel = "4711" }).Fails(CommonErrors.Invalid)).FieldErrors("values.Artikel"));
        Assert.Equal(["webapps.choiceChanged"], (await PrintAsync(new { Artikel = "5000" }, new { Artikel = row }).Fails(CommonErrors.Invalid)).FieldErrors("values.Artikel"));
        // Zwei Zeilen, die sich nur in Verborgenem unterscheiden, kann der Bediener nicht auseinanderhalten.
        var same = await LookupAsync(s, olga, id, "Artikel", search: "6000", exact: true);
        Assert.Null((string?)Assert.Single(same["items"]!.AsArray())!["row"]);
        await PrintAsync(new { Artikel = "6000" }).Fails(CommonErrors.Invalid);
        Assert.Empty(Values(await LookupAsync(s, olga, id, "Artikel", search: "West"))); // auch die Suche verrät sie nicht
        await PrintAsync(new { Artikel = "5000" }).Ok();
        Assert.Contains("<5000|Charge 20|Nord>", s.Printed());
        Assert.Equal(2, s.FirstDevice.Jobs.Count);

        // Die Einrichtung weist auf solche Spalten hin.
        var check = await s.Admin.PostAsync("/webapps/data-check", new { connectionId = orders, column = "Nr", columns = new[] { "Charge", "Lager" } }).Ok();
        Assert.Equal(["4711", "6000"], check["ambiguous"]!.AsArray().Select(v => (string)v!));
        Assert.Empty((await s.Admin.PostAsync("/webapps/data-check", new { connectionId = orders, column = "Nr", columns = new[] { "Charge" }, within = new[] { "Lager" } }).Ok())["ambiguous"]!.AsArray());
    }

    [DbTheory]
    public async Task The_spelling_of_the_list_is_printed_and_exact_values_are_always_found(DatabaseKind kind)
    {
        await using var s = await WebAppServer.StartAsync(kind);
        // Eine Tabelle in der Datenbank vergleicht je nach Art ohne Groß- und Kleinschreibung; in Textdateien tut das Setzerei selbst.
        var places = await ConnectAsync(s, "Plätze", "Platz;Text\n" + string.Join("\n", Enumerable.Range(1, 700).Select(i => $"R{i};A{i % 7} Regal {i}")) + "\n");
        var id = await s.PublishAsync(s.Definition(new WebAppField { Name = "Artikel", Lookup = new WebAppLookup { ConnectionId = places, Column = "Platz", LabelColumn = "Text", Fill = [new("Text", "Name")] } }));
        var olga = await s.OperatorAsync();
        Assert.Equal("R5", Values(await LookupAsync(s, olga, id, "Artikel", search: "R5"))[0]);
        Assert.Equal(["R5"], Values(await LookupAsync(s, olga, id, "Artikel", search: "R5", exact: true)));
        Assert.Empty(Values(await LookupAsync(s, olga, id, "Artikel", search: "R", exact: true)));
        var other = await LookupAsync(s, olga, id, "Artikel", search: "r5", exact: true);
        if (other["items"]!.AsArray().Count > 0)
        {
            await s.PrintAsync(olga, id, new { Artikel = "r5" }).Ok();
            Assert.Contains("<R5|A5 Regal 5|", s.Printed());
        }
        else
        {
            await s.PrintAsync(olga, id, new { Artikel = "r5" }).Fails(CommonErrors.Invalid);
        }
    }

    [DbTheory]
    public async Task A_filter_without_its_value_shows_nothing_instead_of_everything(DatabaseKind kind)
    {
        await using var s = await WebAppServer.StartAsync(kind);
        var definition = s.Definition(new WebAppField { Name = "Artikel", Lookup = new WebAppLookup { ConnectionId = s.ConnectionId, Column = "Nr", Filters = [new("Gruppe", "Kunde")], Fill = [new("Name", "Name")] } });
        // Die Vorlage kennt kein Feld „Kunde“; der feste Wert des Berechtigten gilt trotzdem.
        var id = await s.PublishAsync(definition, WebAppServer.Person(s.Operator.Id, new WebAppMemberValue("Kunde", "Eisen", true)));
        var olga = await s.OperatorAsync();
        Assert.Equal(["100", "200"], Values(await LookupAsync(s, olga, id, "Artikel")));
        Assert.Equal(["webapps.valueUnknown"], (await s.PrintAsync(olga, id, new { Artikel = "300" }).Fails(CommonErrors.Invalid)).FieldErrors("values.Artikel"));
        await s.PrintAsync(olga, id).Ok();

        foreach (var members in new WebAppMemberValue[][] { [], [new("Kunde", "", true)] })
        {
            await s.MembersAsync(id, WebAppServer.Person(s.Operator.Id, members));
            var none = await LookupAsync(s, olga, id, "Artikel");
            Assert.True((bool)none["filterMissing"]!);
            Assert.Empty(Values(none));
            Assert.Equal(["webapps.filterMissing"], (await s.PrintAsync(olga, id).Fails(CommonErrors.Invalid)).FieldErrors("values.Artikel"));
        }
        // Fester Wert der Anwendung und fester Wert im Filter selbst.
        await s.ChangeAsync(id, definition with { Fields = [.. definition.Fields, new WebAppField { Name = "Kunde", Mode = WebAppFieldMode.Hidden, Value = "Elektro" }] });
        await s.MembersAsync(id, WebAppServer.Person(s.Operator.Id));
        Assert.Equal(["300"], Values(await LookupAsync(s, olga, id, "Artikel")));
        await s.ChangeAsync(id, s.Definition(new WebAppField { Name = "Artikel", Lookup = new WebAppLookup { ConnectionId = s.ConnectionId, Column = "Nr", Filters = [new("Gruppe", Value: "Eisen")] } }));
        Assert.Equal(["100", "200"], Values(await LookupAsync(s, olga, id, "Artikel")));
        // Ein sichtbares, noch leeres Feld schränkt nicht ein, ein verborgenes ohne Wert schon.
        foreach (var (mode, expected) in new[] { (WebAppFieldMode.Ask, 3), (WebAppFieldMode.Hidden, 0) })
        {
            await s.ChangeAsync(id, s.Definition(new WebAppField { Name = "Artikel", Mode = mode }, new WebAppField { Name = "Name", Lookup = new WebAppLookup { ConnectionId = s.ConnectionId, Column = "Name", Filters = [new("Nr", "Artikel")] } }));
            Assert.Equal(expected, Values(await LookupAsync(s, olga, id, "Name")).Length);
        }
    }

    [Fact]
    public async Task A_missing_filter_field_is_pointed_out_for_the_single_template()
    {
        await using var s = await WebAppServer.StartAsync();
        await s.Server.PutAsync("Lager/Ohne.plakette", Samples.Bytes(Printing.StubTemplates.Document(60, 30, [new Plakette.Core.Data.PromptVariable { Name = "Artikel", Prompt = "Artikel" }], new Plakette.Core.Model.TextItem { X = 3, Y = 3, Content = "{Artikel}", FontHeightMm = 4 })));
        var definition = s.Definition(new WebAppField { Name = "Artikel", Lookup = new WebAppLookup { ConnectionId = s.ConnectionId, Column = "Nr", Filters = [new("Einheit", "Einheit")] } }) with { Sources = [new WebAppSource(WebAppSourceKind.Folder, await s.Server.FolderAsync("Lager"))] };
        var id = await s.PublishAsync(definition);
        var hint = Assert.Single((await s.Admin.GetAsync($"/webapps/{id}").Ok())["hints"]!.AsArray())!;
        Assert.Equal(("webapps.hint.filterFieldMissing", "Einheit", 1, "Ohne"), ((string)hint["text"]!["key"]!, (string)hint["text"]!["args"]!["name"]!, (int)hint["text"]!["args"]!["count"]!, (string)hint["text"]!["args"]!["templates"]!));
        await s.ChangeAsync(id, definition with { Fields = [.. definition.Fields, new WebAppField { Name = "Einheit", Mode = WebAppFieldMode.ReadOnly, Value = "Stück" }] });
        Assert.Empty((await s.Admin.GetAsync($"/webapps/{id}").Ok())["hints"]!.AsArray());
    }

    [DbTheory]
    public async Task Records_are_limited_by_filters_and_by_fixed_values(DatabaseKind kind)
    {
        await using var s = await WebAppServer.StartAsync(kind);
        var records = new WebAppRecords { ConnectionId = s.ConnectionId, KeyColumn = "Nr", Columns = ["Nr", "Name"], Fields = [new("Nr", "Artikel"), new("Name", "Name"), new("Gruppe", "Einheit")] };
        var id = await s.PublishAsync(s.Definition() with { Records = records }, WebAppServer.Person(s.Operator.Id, new WebAppMemberValue("Einheit", "Eisen", true)));
        var olga = await s.OperatorAsync();
        var none = new Dictionary<string, string>();
        Task<Answer> RecordsAsync(object? values = null, string? search = null, bool exact = false) => olga.PostAsync($"/webapps/run/{id}/records", new { template = s.Template.Id, values, search, exact }).Ok();

        Assert.Equal(["100", "200"], Values(await RecordsAsync(), "key"));
        await s.PrintAsync(olga, id, none, records: new[] { new { key = "300" } }).Fails(WebAppsErrors.RecordsGone);
        await s.PrintAsync(olga, id, none, records: new[] { new { key = "100" } }).Ok();
        Assert.Contains("<100|Schraube|Eisen>", s.Printed());

        // Filter nach einem Feld der Maske und nach einem festen Wert.
        await s.MembersAsync(id, WebAppServer.Person(s.Operator.Id));
        await s.ChangeAsync(id, s.Definition() with { Records = records with { Fields = [new("Nr", "Artikel"), new("Name", "Name")], Filters = [new("Einheit", "Einheit")] } });
        Assert.Equal(["100", "200"], Values(await RecordsAsync(), "key")); // Vorgabe der Vorlage: Stück
        Assert.Equal(["300"], Values(await RecordsAsync(new { Einheit = "Meter" }), "key"));
        Assert.Equal(3, Values(await RecordsAsync(new { Einheit = "" }), "key").Length);
        await s.PrintAsync(olga, id, new { Einheit = "Meter" }, records: new[] { new { key = "100" } }).Fails(WebAppsErrors.RecordsGone);
        await s.ChangeAsync(id, s.Definition() with { Records = records with { Filters = [new("Gruppe", Value: "Elektro")] } });
        Assert.Equal(["300"], Values(await RecordsAsync(), "key"));
        await s.ChangeAsync(id, s.Definition() with { Records = records with { Filters = [new("Gruppe", "Kunde")] } });
        Assert.True((bool)(await RecordsAsync())["filterMissing"]!);
        Assert.Equal(["webapps.recordsFilterMissing"], (await s.PrintAsync(olga, id, none, records: new[] { new { key = "100" } }).Fails(CommonErrors.Invalid)).FieldErrors("records"));

        // Gescannt zählt nur der ganze Inhalt einer Spalte.
        await s.ChangeAsync(id, s.Definition() with { Records = records });
        Assert.Equal(["100"], Values(await RecordsAsync(search: "100", exact: true), "key"));
        Assert.Equal(["200"], Values(await RecordsAsync(search: "mutter", exact: true), "key"));
        Assert.Empty(Values(await RecordsAsync(search: "Mutt", exact: true), "key"));
        var refused = await s.Admin.PatchAsync($"/webapps/{id}", new { draft = s.Definition() with { Records = records with { Filters = [new("Gruppe", "einheit")] } } }, await s.MatchAsync(id)).Fails(CommonErrors.Invalid);
        Assert.Equal(["webapps.filterFromRecord"], refused.FieldErrors("draft.records.filters[0].field"));
    }

    [Fact]
    public async Task Fixed_quantities_come_from_the_data_and_ambiguous_records_are_refused()
    {
        await using var s = await WebAppServer.StartAsync();
        var stock = await ConnectAsync(s, "Bestand", "Nr;Name;Menge\n1;Eins;3\n2;Zwei;0\n3;Drei;2,5\n4;Vier;\n5;Fünf;900\n6;Sechs a;1\n6;Sechs b;1\n");
        var definition = s.Definition() with
        {
            Records = new WebAppRecords { ConnectionId = stock, KeyColumn = "Nr", Fields = [new("Nr", "Artikel"), new("Name", "Name")], QuantityColumn = "Menge" }, Options = new WebAppOptions { AskQuantity = false, Quantity = 4, MaxLabels = 50 },
        };
        var id = await s.PublishAsync(definition);
        var olga = await s.OperatorAsync();
        async Task<Answer> PrintAsync(string key) => await s.PrintAsync(olga, id, new Dictionary<string, string>(), records: new[] { new { key, quantity = 9 } });
        Assert.Equal(3, (int)(await PrintAsync("1").Ok())["labels"]!);
        Assert.Equal(2, (int)(await PrintAsync("3").Ok())["labels"]!);
        Assert.Equal(4, (int)(await PrintAsync("4").Ok())["labels"]!); // ohne Angabe die Vorgabe der Anwendung
        Assert.Equal(["webapps.recordWithoutQuantity"], (await PrintAsync("2").Fails(CommonErrors.Invalid)).FieldErrors("records"));
        Assert.Equal(["webapps.tooManyLabels"], (await PrintAsync("5").Fails(CommonErrors.Invalid)).FieldErrors("records"));
        Assert.Equal(["webapps.recordAmbiguous"], (await PrintAsync("6").Fails(CommonErrors.Invalid)).FieldErrors("records"));
        await s.ChangeAsync(id, definition with { Records = definition.Records with { QuantityColumn = null } });
        Assert.Equal(4, (int)(await PrintAsync("1").Ok())["labels"]!);
    }

    [Fact]
    public async Task Draft_rights_cannot_be_gained_by_a_detour()
    {
        await using var s = await WebAppServer.StartAsync();
        var first = await s.Server.FolderAsync("Fertig");
        var second = await s.Server.FolderAsync("Entwürfe");
        var (name, _) = await s.Server.AccountAsync(Samples.Reader, [Permissions.WebAppsView, Permissions.WebAppsManage], (first, [FolderRight.See, FolderRight.Read, FolderRight.Print]), (second, [FolderRight.See, FolderRight.Read, FolderRight.Print, FolderRight.ReadDrafts]));
        var editor = await s.Server.SignInAsync(name);
        object Draft(string folder, bool drafts) => new { sources = new[] { new { kind = "folder", id = folder } }, drafts, printers = new { mode = "own" } };
        await editor.PostAsync("/webapps", new { name = "Direkt", draft = Draft(first, true) }).Fails(WebAppsErrors.CannotShare);

        var id = (string)(await editor.PostAsync("/webapps", new { name = "Umweg", draft = Draft(second, true) }).Ok(HttpStatusCode.Created))["id"]!;
        async Task<(string, string)> MatchAsync() => ("If-Match", $"\"{(int)(await editor.GetAsync($"/webapps/{id}").Ok())["version"]!}\"");
        await editor.PostAsync($"/webapps/{id}/publish", null, await MatchAsync()).Ok();
        await editor.PatchAsync($"/webapps/{id}", new { draft = Draft(first, false) }, await MatchAsync()).Ok();
        await editor.PatchAsync($"/webapps/{id}", new { draft = Draft(first, true) }, await MatchAsync()).Fails(WebAppsErrors.CannotShare);
        await editor.PatchAsync($"/webapps/{id}", new { draft = Draft(second, true) }, await MatchAsync()).Ok(); // der veröffentlichte Stand bleibt wiederherstellbar
    }

    [Fact]
    public async Task Nobody_widens_the_view_of_data_without_the_right_to_connections()
    {
        await using var s = await WebAppServer.StartAsync();
        var gerda = await s.Server.SignInWithAsync(Permissions.WebAppsView, Permissions.WebAppsManage);
        var lookup = new WebAppLookup { ConnectionId = s.ConnectionId, Column = "Nr", LabelColumn = "Name", Filters = [new("Gruppe", "Einheit")], Fill = [new("Menge", "Name")] };
        var article = new WebAppField { Name = "Artikel", Lookup = lookup };
        var quantity = new WebAppField { Name = "Name", Mode = WebAppFieldMode.Hidden };
        var group = new WebAppField { Name = "Einheit", Mode = WebAppFieldMode.Hidden, Value = "Eisen" };
        var id = await s.PublishAsync(s.Definition(article, quantity, group), WebAppServer.Person(s.Operator.Id, new WebAppMemberValue("Einheit", "Elektro", true)));
        async Task<Answer> SaveAsync(params WebAppField[] fields) => await gerda.PatchAsync($"/webapps/{id}", new { draft = s.Definition(fields) }, await s.MatchAsync(id));

        await SaveAsync(group with { Label = "Gruppe" }, article with { Label = "Nummer", Help = "Scannen" }, quantity).Ok(); // Beschriftung, Hilfe, Reihenfolge
        await SaveAsync(article with { Lookup = lookup with { Filters = [] } }, quantity, group).Fails(WebAppsErrors.CannotWidenData);
        await SaveAsync(article with { Lookup = lookup with { Filters = [new("Gruppe", Value: "Eisen")] } }, quantity, group).Fails(WebAppsErrors.CannotWidenData);
        await SaveAsync(article, quantity with { Mode = WebAppFieldMode.ReadOnly }, group).Fails(WebAppsErrors.CannotWidenData);
        await SaveAsync(article, quantity, group with { Value = "Elektro" }).Fails(WebAppsErrors.CannotWidenData);
        await SaveAsync(article, quantity, group with { Mode = WebAppFieldMode.Ask }).Fails(WebAppsErrors.CannotWidenData);
        await SaveAsync(article with { Lookup = lookup with { Fill = [new("Einheit", "Name")] } }, quantity, group).Fails(WebAppsErrors.CannotWidenData);
        await SaveAsync(quantity, group).Ok(); // weniger geht immer
        await SaveAsync(article, quantity, group).Ok(); // und zurück zum veröffentlichten Stand

        // Dasselbe über die Werte der Berechtigten, die ohne Veröffentlichen gelten.
        async Task<Answer> MembersAsync(params WebAppMember[] members) => await gerda.PutAsync($"/webapps/{id}/members", new { members }, await s.MatchAsync(id));
        await MembersAsync(WebAppServer.Person(s.Operator.Id, new WebAppMemberValue("Einheit", "Eisen", true))).Fails(WebAppsErrors.CannotWidenData);
        await MembersAsync(WebAppServer.Person(s.Operator.Id)).Fails(WebAppsErrors.CannotWidenData);
        await MembersAsync(WebAppServer.Person(s.Operator.Id, new WebAppMemberValue("Einheit", "Elektro", true), new WebAppMemberValue("Name", "frei", false)), WebAppServer.Person(s.Server.AdminId, new WebAppMemberValue("Einheit", "Elektro", true))).Ok();

        // Datensätze: gleiche Regeln, und eine Zuordnung, die jemanden einschränkt, bleibt.
        var records = new WebAppRecords { ConnectionId = s.ConnectionId, KeyColumn = "Nr", Columns = ["Nr"], Fields = [new("Nr", "Artikel"), new("Gruppe", "Einheit"), new("Name", "Name")] };
        id = await s.PublishAsync(s.Definition() with { Records = records }, WebAppServer.Person(s.Operator.Id, new WebAppMemberValue("Einheit", "Eisen", true)));
        async Task<Answer> SaveRecordsAsync(WebAppRecords changed) => await gerda.PatchAsync($"/webapps/{id}", new { draft = s.Definition() with { Records = changed } }, await s.MatchAsync(id));
        await SaveRecordsAsync(records with { Fields = [new("Nr", "Artikel"), new("Gruppe", "Einheit")] }).Ok();
        await SaveRecordsAsync(records with { Fields = [new("Nr", "Artikel"), new("Name", "Name")] }).Fails(WebAppsErrors.CannotWidenData);
        await SaveRecordsAsync(records with { Columns = ["Nr", "Menge"] }).Fails(WebAppsErrors.CannotWidenData);
        await SaveRecordsAsync(records with { Columns = ["Nr", "Name"] }).Fails(WebAppsErrors.CannotWidenData);
        await SaveRecordsAsync(records with { Filters = [new("Name", Value: "Kabel")] }).Ok();
        await SaveRecordsAsync(records with { Filters = [new("Menge", Value: "1")] }).Fails(WebAppsErrors.CannotWidenData);
    }
}
