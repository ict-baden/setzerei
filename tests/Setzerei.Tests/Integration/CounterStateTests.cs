// SPDX-License-Identifier: MIT
using System.Net;
using System.Text.Json.Nodes;
using Plakette.Core.Data;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Demo;
using Setzerei.Core.Library;
using Setzerei.Core.Variables;
using Setzerei.Tests.Library;
using Setzerei.Tests.Printing;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.Integration;

/// <summary>
/// Zählerstände, die vor dem Wechsel auf Plakette 1.8 in der Datenbank oder in Dateien standen: Es geht mit der nächsten Nummer weiter,
/// ohne eine zu wiederholen oder auszulassen.
/// </summary>
public sealed class CounterStateTests
{
    /// <summary>Gemerkte Zähler einer Vorlage, gespeichert in der bisherigen Form (ohne <c>resetSource</c>, verbrauchte mit <c>exhausted</c>).</summary>
    [DbTheory]
    public async Task Remembered_counters_of_older_versions_go_on(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        await using var device = PrinterSimulator.Start("A");
        await admin.PostAsync("/printers", new { name = "A", connection = "network", address = device.Address, language = "zpl", dpi = 203 }).Ok(HttpStatusCode.Created);
        var counter = new CounterVariable { Name = "Nummer", Start = 1, RepeatEach = 2, Maximum = "9", RememberLastValue = true, ResetOnChangeOf = "Auftrag" };
        var document = StubTemplates.Document(60, 30, [new PromptVariable { Name = "Auftrag", Prompt = "Auftrag" }, counter], new TextItem { X = 2, Y = 2, Content = "Nr {Nummer}" });
        var file = await server.PutAsync("Alt.plakette", Samples.Bytes(document));

        // Eine Nummer ist zur Hälfte gedruckt. Woher der letzte Neubeginn kam, stand früher nicht dabei: Das allein ist kein Wechsel.
        await StoreAsync("""{"Nummer":{"value":"8","repeat":1}}""");
        Assert.Equal(["8", "9"], await NumbersAsync(2));
        Assert.Equal(["9"], await NumbersAsync(1));
        await PrintAsync(1).Fails(VariablesErrors.CounterExhausted);

        // Verbraucht in der alten Form: nicht noch einmal die 9, und mit neuer Grenze die Nummer danach.
        await StoreAsync("""{"Nummer":{"value":"9","repeat":0,"exhausted":true}}""");
        await PrintAsync(1).Fails(VariablesErrors.CounterExhausted);
        counter.Maximum = "20";
        await server.PutAsync("Alt.plakette", Samples.Bytes(document), conflict: UploadConflict.Revision);
        Assert.Equal(["10", "10", "11"], await NumbersAsync(3));

        async Task StoreAsync(string items) => await server.Db.WriteAsync(tx => tx.ExecuteAsync(
            "INSERT INTO print_remembered (file_id, items, updated_at) VALUES (@id, @items, 0) ON CONFLICT (file_id) DO UPDATE SET items = excluded.items", new { id = file.Id, items }));

        async Task<List<string>> NumbersAsync(int quantity)
        {
            var job = await PrintAsync(quantity).Ok(HttpStatusCode.Created);
            var labels = (await admin.GetAsync($"/history/jobs/{(string)job["id"]!}/labels").Ok())["items"]!.AsArray();
            return [.. labels.SelectMany(l => Enumerable.Repeat((string)l!["values"]!["Nummer"]!, (int)l["quantity"]!))];
        }

        Task<Answer> PrintAsync(int quantity) => admin.PostAsync("/print/jobs", new { template = "Alt", printer = "A", quantity, values = new { Auftrag = "X" } });
    }

    /// <summary>
    /// Ein Zähler je Auftrag, der zu Ende ist: Für denselben Auftrag gibt es keine Nummer zum zweiten Mal, auch nicht im nächsten Datensatz; ein
    /// neuer Auftrag beginnt von vorn.
    /// </summary>
    [DbTheory]
    public async Task A_counter_per_order_ends_for_this_order_only(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        await using var device = PrinterSimulator.Start("A");
        await admin.PostAsync("/printers", new { name = "A", connection = "network", address = device.Address, language = "zpl", dpi = 203 }).Ok(HttpStatusCode.Created);
        var counter = new CounterVariable { Name = "Karton", Start = 1, Maximum = "3", RememberLastValue = true, ResetOnChangeOf = "Auftrag" };
        await server.PutAsync("Karton.plakette", Samples.Bytes(StubTemplates.Document(60, 30, [new PromptVariable { Name = "Auftrag", Prompt = "Auftrag" }, counter], new TextItem { X = 2, Y = 2, Content = "{Auftrag} {Karton}" })));

        Assert.Equal(["1", "2", "3"], await NumbersAsync(PrintAsync("X", 3)));
        await PrintAsync("X", 1).Fails(VariablesErrors.CounterExhausted);
        Assert.Equal(["1"], await NumbersAsync(PrintAsync("Y", 1)));
        await RecordsAsync("Y", "Y", "Y").Fails(VariablesErrors.CounterExhausted);
        Assert.Equal(["2", "3", "1", "2"], await NumbersAsync(RecordsAsync("Y", "Y", "Z", "Z")));

        Task<Answer> PrintAsync(string order, int quantity) => admin.PostAsync("/print/jobs", new { template = "Karton", printer = "A", quantity, values = new { Auftrag = order } });

        Task<Answer> RecordsAsync(params string[] orders) => admin.PostAsync("/print/jobs", new { template = "Karton", printer = "A", records = orders.Select(o => new { Auftrag = o }) });

        async Task<List<string>> NumbersAsync(Task<Answer> job) =>
            [.. (await admin.GetAsync($"/history/jobs/{(string)(await job.Ok(HttpStatusCode.Created))["id"]!}/labels").Ok())["items"]!.AsArray().Select(l => (string)l!["values"]!["Karton"]!)];
    }

    /// <summary>
    /// Jemand druckt am Bildschirm eine frühere Nummer nach, während andere weiterzählen: Keine Nummer nach dem alten Stand kommt zweimal, und
    /// keine fehlt. An seinem Ende lehnt der Zähler ab, auch wenn alle gleichzeitig fragen.
    /// </summary>
    [DbTheory]
    public async Task Reprinting_an_earlier_number_between_other_jobs_repeats_nothing_else(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        await using var device = PrinterSimulator.Start("A");
        await admin.PostAsync("/printers", new { name = "A", connection = "network", address = device.Address, language = "zpl", dpi = 203 }).Ok(HttpStatusCode.Created);
        var counter = new CounterVariable { Name = "Nummer", Start = 1, Maximum = "60", PromptForStart = true, RememberLastValue = true };
        await server.PutAsync("Serie.plakette", Samples.Bytes(StubTemplates.Document(60, 30, [counter], new TextItem { X = 2, Y = 2, Content = "{Nummer}" })));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], await NumbersAsync(await PrintAsync(10, null)));

        var jobs = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => i % 4 == 3 ? PrintAsync(2, "3") : PrintAsync(2, null)));
        var (counted, repeated) = (new List<int>(), 0);
        foreach (var (job, i) in jobs.Select((j, i) => (j, i)))
        {
            if (job.Status != HttpStatusCode.Created)
            {
                Assert.NotEqual(3, i % 4); // der Nachdruck geht immer
                job.Is(VariablesErrors.CounterExhausted);
                continue;
            }
            var numbers = await NumbersAsync(job);
            if (i % 4 != 3) counted.AddRange(numbers);
            else
            {
                Assert.Equal([3, 4], numbers);
                repeated++;
            }
        }
        Assert.Equal(10, repeated);
        Assert.Equal(Enumerable.Range(11, 50), counted.Order());

        Task<Answer> PrintAsync(int quantity, string? start) => admin.PostAsync("/print/jobs", new { template = "Serie", printer = "A", quantity, values = start is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Nummer"] = start } });

        async Task<List<int>> NumbersAsync(Answer job) =>
            [.. (await admin.GetAsync($"/history/jobs/{(string)job.IsOk(HttpStatusCode.Created)["id"]!}/labels").Ok())["items"]!.AsArray().Select(l => int.Parse((string)l!["values"]!["Nummer"]!, System.Globalization.CultureInfo.InvariantCulture))];
    }

    /// <summary>Merkt sich ein Zähler seinen Stand nicht mehr, gilt der alte nirgends, auch nicht in einem Auftrag mit mehreren Datensätzen.</summary>
    [DbTheory]
    public async Task A_state_no_longer_remembered_is_not_used(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        await using var device = PrinterSimulator.Start("A");
        await admin.PostAsync("/printers", new { name = "A", connection = "network", address = device.Address, language = "zpl", dpi = 203 }).Ok(HttpStatusCode.Created);
        var counter = new CounterVariable { Name = "Karton", Start = 1, RememberLastValue = true };
        var other = new CounterVariable { Name = "Serie", Start = 1, RememberLastValue = true };
        await PutAsync();
        Assert.Equal(["1/1", "2/2", "3/3"], await NumbersAsync(new { template = "Alt", printer = "A", quantity = 3 }));
        counter.RememberLastValue = false;
        await PutAsync();
        Assert.Equal(["1/4"], await NumbersAsync(new { template = "Alt", printer = "A" }));
        Assert.Equal(["1/5", "2/6"], await NumbersAsync(new { template = "Alt", printer = "A", records = new[] { new { Text = "a" }, new { Text = "b" } } }));

        Task PutAsync() => server.PutAsync("Alt.plakette", Samples.Bytes(StubTemplates.Document(60, 30, [new PromptVariable { Name = "Text" }, counter, other], new TextItem { X = 2, Y = 2, Content = "{Text} {Karton} {Serie}" })), conflict: UploadConflict.Revision);

        async Task<List<string>> NumbersAsync(object body) =>
            [.. (await admin.GetAsync($"/history/jobs/{(string)(await admin.PostAsync("/print/jobs", body).Ok(HttpStatusCode.Created))["id"]!}/labels").Ok())["items"]!.AsArray().Select(l => $"{l!["values"]!["Karton"]}/{l["values"]!["Serie"]}")];
    }

    /// <summary>
    /// Ein Zähler über Buchstaben mit Tausenden Stellen rechnet Minuten, und zwar während alle anderen auf die Datenbank warten: Weder eine Eingabe
    /// noch eine Vorlage kommt damit so weit.
    /// </summary>
    [Fact]
    public async Task Counters_with_thousands_of_characters_are_refused()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var admin = await server.SignInAsync();
        await using var device = PrinterSimulator.Start("A");
        await admin.PostAsync("/printers", new { name = "A", connection = "network", address = device.Address, language = "zpl", dpi = 203 }).Ok(HttpStatusCode.Created);
        await PutAsync("Gut", new CounterVariable { StartText = "A1", FixedLength = true, MaxLength = 100 });
        await PrintAsync("Gut", new string('B', 100)).Ok(HttpStatusCode.Created);
        var refused = await PrintAsync("Gut", new string('B', 101)).Fails(CommonErrors.Invalid);
        Assert.Contains("values.N", refused.Text, StringComparison.Ordinal);
        await PutAsync("Start", new CounterVariable { StartText = new string('Z', 101) });
        await PutAsync("Breite", new CounterVariable { StartText = "A1", FixedLength = true, MaxLength = 4000 });
        await PutAsync("Grenze", new CounterVariable { StartText = "A1", Maximum = new string('Z', 101) });
        foreach (var name in new[] { "Start", "Breite", "Grenze" }) Assert.Contains("library.issue.counterTooLong", (await PrintAsync(name, null).Fails(LibraryErrors.TemplateInvalid)).Text, StringComparison.Ordinal);

        Task PutAsync(string name, CounterVariable counter)
        {
            (counter.Name, counter.Mode, counter.PromptForStart, counter.RememberLastValue) = ("N", CounterMode.Smart, true, true);
            return server.PutAsync(name + ".plakette", Samples.Bytes(StubTemplates.Document(60, 30, [counter], new TextItem { X = 2, Y = 2, Content = "{N}" })));
        }

        Task<Answer> PrintAsync(string name, string? start) => admin.PostAsync("/print/jobs", new { template = name, printer = "A", quantity = 20, values = start is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["N"] = start } });
    }

    /// <summary>Für ein Programm beginnt der Zähler mit einem anderen Auftrag neu; das zeigt auch die Vorschau.</summary>
    [Fact]
    public async Task The_preview_for_a_program_shows_the_number_it_would_print()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var admin = await server.SignInAsync();
        await using var device = PrinterSimulator.Start("A");
        await admin.PostAsync("/printers", new { name = "A", connection = "network", address = device.Address, language = "zpl", dpi = 203 }).Ok(HttpStatusCode.Created);
        var counter = new CounterVariable { Name = "Karton", Start = 1, RememberLastValue = true, ResetOnChangeOf = "Auftrag" };
        await server.PutAsync("Karton.plakette", Samples.Bytes(StubTemplates.Document(60, 30, [new PromptVariable { Name = "Auftrag" }, counter], new TextItem { X = 2, Y = 2, Content = "{Karton}" })));
        var program = server.Anonymous();
        var role = await server.BuiltInRoleAsync(Setzerei.Core.Security.BuiltInRoles.Operator);
        program.Bearer = (string)(await admin.PostAsync("/api-clients", new { name = "ERP", roleIds = new[] { role } }).Ok(HttpStatusCode.Created))["key"]!;
        await program.PostAsync("/print/jobs", new { template = "Karton", printer = "A", quantity = 3, values = new { Auftrag = "X" } }).Ok(HttpStatusCode.Created);
        Assert.NotEqual(await ImageAsync("X"), await ImageAsync("Y"));

        async Task<string> ImageAsync(string order) => Convert.ToHexString((await program.PostAsync("/print/preview", new { template = "Karton", values = new { Auftrag = order } }).Ok()).Bytes);
    }

    /// <summary>Gemeinsame Zähler in der bisherigen Form: <c>exhausted</c> mit <c>repeat_state</c> 0.</summary>
    [DbTheory]
    public async Task Shared_counters_of_older_versions_go_on(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        await admin.PostAsync("/variables", new { name = "Serie", kind = "counter", value = "4", maximum = "9", repeatEach = 2 }).Ok(HttpStatusCode.Created);
        await StoreAsync("5", 1, false);
        Assert.Equal(["5", "6", "6"], await DrawnAsync(3));
        await StoreAsync("9", 0, true);
        var spent = await admin.GetAsync("/variables/Serie").Ok();
        Assert.Equal((true, 0, "9"), ((bool)spent["exhausted"]!, (int)spent["repeatState"]!, (string)spent["value"]!));
        await DrawAsync(1).Fails(VariablesErrors.CounterExhausted);
        await admin.PatchAsync($"/variables/{(string)spent["id"]!}", new { maximum = "20", version = (int)spent["version"]! }).Ok();
        Assert.Equal(["10", "10", "11"], await DrawnAsync(3));
        Assert.Equal(["11", "12"], await DrawnAsync(2));

        async Task StoreAsync(string value, int repeat, bool exhausted) => await server.Db.WriteAsync(tx => tx.ExecuteAsync(
            "UPDATE variables_globals SET value = @value, repeat_state = @repeat, exhausted = @exhausted WHERE name = 'Serie'", new { value, repeat, exhausted }));

        Task<Answer> DrawAsync(int count) => admin.PostAsync("/variables/draw", new { variables = new[] { "Serie" }, count });

        async Task<List<string>> DrawnAsync(int count) => [.. (await DrawAsync(count).Ok())["items"]![0]!["values"]!.AsArray().Select(v => (string)v!)];
    }

    /// <summary>Eine Datei von Plakette ab 1.7 (<c>repeatState</c> −1) und eine ältere Ausfuhr des Servers sagen dasselbe; ausgegeben wird die Form von Plakette.</summary>
    [Theory]
    [InlineData("\"repeatState\":-1")]
    [InlineData("\"exhausted\":true")]
    public async Task A_used_counter_from_a_file_gives_no_number_again(string state)
    {
        await using var server = await SetzereiFixture.StartAsync();
        var admin = await server.SignInAsync();
        await admin.PostAsync("/variables/import?preview=false", $$"""{"formatVersion":1,"variables":[{"name":"Ende","kind":"counter","value":"9","maximum":"9",{{state}}}]}""").Ok();
        await admin.PostAsync("/variables/draw", new { variables = new[] { "Ende" } }).Fails(VariablesErrors.CounterExhausted);
        var variable = JsonNode.Parse((await admin.GetAsync("/variables/export").Ok()).Text)!["variables"]![0]!;
        Assert.Equal((-1, null), ((int)variable["repeatState"]!, variable["exhausted"]));

        // Gibt die Datei gleich eine höhere Grenze mit, folgt die nächste Nummer.
        await admin.PostAsync("/variables/import?preview=false", $$"""{"formatVersion":1,"variables":[{"name":"Weiter","kind":"counter","value":"9","maximum":"12",{{state}}}]}""").Ok();
        var drawn = await admin.PostAsync("/variables/draw", new { variables = new[] { "Weiter" } }).Ok();
        Assert.Equal("10", (string)drawn["items"]![0]!["values"]![0]!);
    }
}
