// SPDX-License-Identifier: MIT
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Data;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;
using Setzerei.Tests.Library;
using Setzerei.Tests.Printing;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.Variables;

/// <summary>Globale Variablen und Zähler: Pflege, Vergabe ohne Doppelte, Verlauf, Austausch mit Plakette.</summary>
public sealed class GlobalVariableTests
{
    [DbTheory]
    public async Task Two_hundred_parallel_jobs_get_numbers_without_duplicates(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var service = server.Get<GlobalVariableService>();
        await CreateCounterAsync(server, "Lauf");
        await CreateCounterAsync(server, "Karton", v => v with { Value = Set("1000"), Step = 10 });
        var jobs = Enumerable.Range(0, 200).Select(i => (Count: i % 4 + 1, Names: i % 2 == 0 ? new[] { "Lauf", "Karton" } : ["karton", "LAUF"])).ToList();

        // Beide Reihenfolgen gleichzeitig: Ohne feste Sperrfolge blieben Aufträge aneinander hängen.
        var taken = await Task.WhenAll(jobs.Select(job => Task.Run(() => server.Db.WriteAsync(async tx =>
        {
            var reservation = await service.ReserveAsync(tx, server.System.Actor, job.Names, before => GlobalCounters.Advance(before, job.Count, DateTimeOffset.UtcNow));
            return (job.Count, First: long.Parse(reservation.Before["Lauf"].Value), Box: long.Parse(reservation.Before["Karton"].Value));
        }))));

        var total = jobs.Sum(j => j.Count);
        Assert.Equal(Enumerable.Range(1, total).Select(n => (long)n), taken.SelectMany(t => Enumerable.Range(0, t.Count).Select(i => t.First + i)).Order());
        Assert.Equal(Enumerable.Range(0, total).Select(n => 1000L + 10 * n), taken.SelectMany(t => Enumerable.Range(0, t.Count).Select(i => t.Box + 10 * i)).Order());
        var now = await service.ReadAsync(["Lauf", "Karton", "Fehlt"]);
        Assert.Equal(2, now.Count);
        Assert.Equal((total + 1).ToString(), now["lauf"].Value);
        Assert.Equal((1000 + 10 * total).ToString(), now["KARTON"].Value);
        Assert.Equal(201, (await service.HistoryAsync(server.System, "Lauf", new ListQuery { Limit = 1 })).Total);
    }

    [DbTheory]
    public async Task Parallel_draws_over_the_api_never_repeat_a_number(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await CreateCounterAsync(server, "Serie", v => v with { Prefix = Set("S-"), Padding = PaddingMode.Left, PadCharacter = Set("0"), Length = 6, RepeatEach = 2 });
        var client = await server.SignInWithAsync(Permissions.PrintSubmit);

        var answers = await Task.WhenAll(Enumerable.Range(0, 60).Select(_ => client.PostAsync("/variables/draw", new { variables = new[] { "serie" }, count = 5 }).Ok()));

        var values = answers.SelectMany(a => a["items"]![0]!["values"]!.AsArray()).Select(v => (string)v!).ToList();
        Assert.Equal(300, values.Count);
        Assert.Equal(150, values.Distinct().Count());
        Assert.All(values.GroupBy(v => v), g => Assert.Equal(2, g.Count()));
        Assert.Contains("S-000001", values);
        Assert.Contains("S-000150", values);
    }

    [DbTheory]
    public async Task A_failing_job_keeps_no_number(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await CreateCounterAsync(server, "Lauf");
        var service = server.Get<GlobalVariableService>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.Db.WriteAsync(async tx =>
        {
            await service.ReserveAsync(tx, server.System.Actor, ["Lauf"], before => GlobalCounters.Advance(before, 7, DateTimeOffset.UtcNow));
            throw new InvalidOperationException("Auftrag gescheitert");
        }));
        Assert.Equal("1", (await service.ReadAsync(["Lauf"]))["Lauf"].Value);
        Assert.Single((await service.HistoryAsync(server.System, "Lauf", new ListQuery())).Items);
    }

    [DbTheory]
    public async Task A_missing_counter_in_the_result_reserves_nothing(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await CreateCounterAsync(server, "Lauf");
        await server.Db.WriteAsync(tx => server.Get<IGlobalVariables>().ReserveAsync(tx, server.System.Actor, ["Lauf"], _ => new Dictionary<string, GlobalVariable>())).Throws(VariablesErrors.CounterTooShort);
        Assert.Equal("1", (await server.Get<IGlobalVariables>().ReadAsync(["Lauf"]))["Lauf"].Value);
    }

    [DbTheory]
    public async Task The_last_number_is_given_out_once(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var id = (string)(await admin.PostAsync("/variables", new { name = "Knapp", kind = "counter", value = "7", maximum = "9" }).Ok(HttpStatusCode.Created))["id"]!;
        Assert.Equal(3, (long)(await admin.GetAsync($"/variables/{id}").Ok())["remaining"]!);

        await Draw(4).Fails(VariablesErrors.CounterTooShort);
        Assert.Equal(["7", "8", "9"], Values(await Draw(3).Ok()));
        await Draw(1).Fails(VariablesErrors.CounterExhausted);

        var spent = await admin.GetAsync($"/variables/{id}").Ok();
        Assert.True((bool)spent["exhausted"]!);
        Assert.Null(spent["output"]);
        Assert.Equal(0, (long)spent["remaining"]!);
        Assert.Contains("variables.notice.exhausted", (await admin.GetAsync("/notices").Ok()).Text);

        // Eine höhere Grenze gibt den Zähler frei, ohne eine Nummer zu wiederholen.
        await admin.PatchAsync($"/variables/{id}", new { maximum = "11", version = (int)spent["version"]! }).Ok();
        Assert.Equal(["10", "11"], Values(await Draw(2).Ok()));
        await Draw(1).Fails(VariablesErrors.CounterExhausted);
        // Ein neuer Wert ebenso.
        await admin.PutAsync($"/variables/{id}/value", new { value = "3" }).Ok();
        Assert.Equal(["3"], Values(await Draw(1).Ok()));
        Assert.DoesNotContain("variables.notice.exhausted", (await admin.GetAsync("/notices").Ok()).Text);

        Task<Answer> Draw(int count) => admin.PostAsync("/variables/draw", new { variables = new[] { "Knapp" }, count });
    }

    [Fact]
    public async Task Counting_follows_the_rules_of_plakette()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var admin = await server.SignInAsync();
        await admin.PostAsync("/variables", new { name = "Runde", kind = "counter", value = "8", minimum = "1", maximum = "9", rolloverAtLimits = true }).Ok();
        await admin.PostAsync("/variables", new { name = "Abwärts", kind = "counter", value = "3", step = -1, minimum = "0" }).Ok();
        await admin.PostAsync("/variables", new { name = "Buchstaben", kind = "counter", mode = "characterSet", allowed = "custom", customCharacters = "ABC", value = "AB" }).Ok();
        await admin.PostAsync("/variables", new { name = "Werk", kind = "value", value = "Süd", prefix = "Werk " }).Ok();

        Assert.Equal(["8", "9", "1", "2"], Values(await Draw("Runde", 4).Ok()));
        Assert.Equal(["3", "2", "1", "0"], Values(await Draw("Abwärts", 4).Ok()));
        Assert.Equal(["AB", "AC", "BA"], Values(await Draw("Buchstaben", 3).Ok()));
        Assert.Equal(["Werk Süd", "Werk Süd"], Values(await Draw("Werk", 2).Ok()));
        Assert.Equal("BB", (string)(await admin.GetAsync("/variables/buchstaben").Ok())["value"]!);
        Assert.Equal("Süd", (string)(await admin.GetAsync("/variables/Werk").Ok())["value"]!);
        await Draw("Fehlt", 1).Fails(VariablesErrors.VariableUnknown);
        // Mehrere zusammen: Scheitert eine, zählt keine.
        await admin.PostAsync("/variables/draw", new { variables = new[] { "Runde", "Abwärts" }, count = 1 }).Fails(VariablesErrors.CounterExhausted);
        Assert.Equal("3", (string)(await admin.GetAsync("/variables/Runde").Ok())["value"]!);

        Task<Answer> Draw(string name, int count) => admin.PostAsync("/variables/draw", new { variables = new[] { name }, count });
    }

    [Fact]
    public async Task A_daily_counter_restarts_in_the_time_zone_of_the_server()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var admin = await server.SignInAsync();
        await admin.PostAsync("/variables", new { name = "Tag", kind = "counter", value = "1", maximum = "3", dateReset = new { kind = "date" } }).Ok();
        Assert.Equal(["1", "2", "3"], Values(await Draw(3).Ok()));
        await Draw(1).Fails(VariablesErrors.CounterExhausted);
        server.Time.Advance(TimeSpan.FromHours(25));
        admin = await server.SignInAsync();
        Assert.False((bool)(await admin.GetAsync("/variables/Tag").Ok())["exhausted"]!);
        Assert.Equal(["1", "2"], Values(await Draw(2).Ok()));

        Task<Answer> Draw(int count) => admin.PostAsync("/variables/draw", new { variables = new[] { "Tag" }, count });
    }

    [DbTheory]
    public async Task Variables_are_managed_over_the_api(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var created = await admin.PostAsync("/variables", new { name = " Charge ", kind = "value", value = "A17", description = "Laufende Charge" }).Ok(HttpStatusCode.Created);
        var id = (string)created["id"]!;
        Assert.Equal("Charge", (string)created["name"]!);
        await admin.PostAsync("/variables", new { name = "CHARGE", kind = "value" }).Fails(CommonErrors.NameTaken);
        Assert.Equal(["variables.valueSeparate"], (await admin.PatchAsync($"/variables/{id}", new { value = "B", version = 1 }).Fails(CommonErrors.Invalid)).FieldErrors("value"));

        // Weiterzählen und neue Werte ändern die Fassung der Regeln nicht; wer sie gerade bearbeitet, wird nicht gestört.
        await admin.PutAsync($"/variables/{id}/value", new { value = "A18", expected = "A16" }).Fails(VariablesErrors.ValueChanged);
        await admin.PutAsync($"/variables/{id}/value", new { value = "A18", expected = "A17" }).Ok();
        var changed = await admin.PatchAsync($"/variables/{id}", new { prefix = "Ch. ", length = 3, fixedLength = true, version = 1 }).Ok();
        Assert.Equal("Ch. A18", (string)changed["output"]!);
        await admin.PatchAsync($"/variables/{id}", new { prefix = "x", version = 1 }).Fails(CommonErrors.Changed);
        await admin.PutAsync($"/variables/{id}/value", new { value = "A1888" }).Fails(VariablesErrors.ValueInvalid);

        var history = await admin.GetAsync($"/variables/{id}/values").Ok();
        Assert.Equal(["set", "created"], history["items"]!.AsArray().Select(c => (string)c!["change"]!));
        Assert.Equal("A17", (string)history["items"]![0]!["oldValue"]!);
        Assert.Contains("Anna Admin", history.Text);
        Assert.Single((await admin.GetAsync("/variables?q=laufende").Ok())["items"]!.AsArray());
        Assert.Empty((await admin.GetAsync("/variables?filter.kind=counter").Ok())["items"]!.AsArray());
        var usage = await admin.PostAsync("/variables/usage", new { ids = new[] { id } }).Ok();
        Assert.Equal(0, (int)usage["total"]!);

        var actions = await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT action FROM audit_log WHERE area = 'variables' ORDER BY number"));
        Assert.Equal(["variable.created", "variable.valueSet", "variable.updated"], actions);
        await admin.PostAsync("/variables/bulk", new { action = "delete", ids = new[] { id } }).Ok();
        await admin.GetAsync($"/variables/{id}").Fails(VariablesErrors.VariableUnknown);
        Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM variables_values")));
    }

    [Fact]
    public async Task Impossible_rules_are_refused_at_the_field()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var admin = await server.SignInAsync();
        await Refused(new { name = "a\u0007b" }, "name", "variables.nameInvalid");
        await Refused(new { name = "" }, "name", "common.required");
        await Refused(new { name = "z", kind = "counter", value = "abc" }, "value", "variables.notANumber");
        await Refused(new { name = "z", kind = "counter", value = "1", step = 0 }, "step", "variables.stepInvalid");
        await Refused(new { name = "z", kind = "counter", value = "1", minimum = "9", maximum = "3" }, "maximum", "variables.maximumBelowMinimum");
        await Refused(new { name = "z", kind = "counter", value = "12", maximum = "3" }, "value", "variables.aboveMaximum");
        await Refused(new { name = "z", kind = "counter", value = "1", dateReset = new { kind = "timeOfDay", time = "25:00" } }, "dateReset.time", "variables.timeInvalid");
        await Refused(new { name = "z", kind = "value", value = "a1", allowed = "digits" }, "value", "variables.charactersInvalid");
        await Refused(new { name = "z", kind = "value", value = "a1", length = 3, fixedLength = true }, "value", "variables.lengthNotExact");
        await Refused(new { name = "z", kind = "counter", mode = "smart", value = new string('Z', 101) }, "value", "common.tooLong");
        await Refused(new { name = "z", kind = "counter", mode = "smart", value = "A1", maximum = new string('Z', 101) }, "maximum", "common.tooLong");
        await Refused(new { name = "z", kind = "counter", mode = "smart", value = "A1", length = 101, fixedLength = true }, "length", "common.outOfRange");

        async Task Refused(object input, string field, string key)
        {
            var answer = await admin.PostAsync("/variables", input).Fails(CommonErrors.Invalid);
            Assert.True(answer.FieldErrors(field).Contains(key), $"{field} {key}: {answer.Text}");
        }
    }

    [Fact]
    public async Task Rights_decide_who_reads_draws_and_changes()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var id = await CreateCounterAsync(server, "Lauf");
        var reader = await server.SignInWithAsync(Permissions.VariablesView);
        await reader.GetAsync("/variables").Ok();
        await reader.GetAsync($"/variables/{id}/values").Ok();
        await reader.GetAsync("/variables/export").Ok();
        await reader.PostAsync("/variables/draw", new { variables = new[] { "Lauf" } }).Fails(CommonErrors.Forbidden);
        await reader.PutAsync($"/variables/{id}/value", new { value = "5" }).Fails(CommonErrors.Forbidden);
        await reader.PostAsync("/variables/import", """{"formatVersion":1,"variables":[]}""").Fails(CommonErrors.Forbidden);
        var client = await server.SignInWithAsync(Permissions.ClientConnect, Permissions.ClientPrint);
        await client.GetAsync("/variables/Lauf").Ok();
        await client.PostAsync("/variables/draw", new { variables = new[] { "Lauf" } }).Ok();
        await client.GetAsync($"/variables/{id}/values").Fails(CommonErrors.Forbidden);
    }

    [DbTheory]
    public async Task Files_travel_between_plakette_and_server(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        using var folder = new TempFolder();
        var path = Path.Combine(folder.Path, "global-variables.json");
        var store = new GlobalVariableStore(path);
        store.Update(list =>
        {
            list.Add(new GlobalVariable { Name = "Charge", Value = "A17", Description = "Für alle" });
            list.Add(new GlobalVariable { Name = "Lauf", Kind = GlobalVariableKind.Counter, Value = "41", RepeatEach = 3, RepeatState = 2, Padding = PaddingMode.Left, PadCharacter = "0", Length = 5 });
            return (true, 0);
        });
        var file = await File.ReadAllTextAsync(path);

        var preview = await admin.PostAsync("/variables/import", file).Ok();
        Assert.Equal(["create", "create"], preview["items"]!.AsArray().Select(i => (string)i!["action"]!));
        Assert.Empty((await admin.GetAsync("/variables").Ok())["items"]!.AsArray());
        await admin.PostAsync("/variables/import?preview=false", file).Ok();
        Assert.Equal(["00041", "00042"], Values(await admin.PostAsync("/variables/draw", new { variables = new[] { "Lauf" }, count = 2 }).Ok()));

        // Zweites Mal: Der Server ist weiter als die Datei; ohne ausdrücklichen Wunsch springt nichts zurück.
        Assert.All((await admin.PostAsync("/variables/import?preview=false", file).Ok())["items"]!.AsArray(), i => Assert.Equal("skip", (string)i!["action"]!));
        Assert.All((await admin.PostAsync("/variables/import?preview=false&overwrite=true", file).Ok())["items"]!.AsArray(), i => Assert.Equal("unchanged", (string)i!["action"]!));
        Assert.Equal("42", (string)(await admin.GetAsync("/variables/Lauf").Ok())["value"]!);
        await admin.PostAsync("/variables/import?preview=false&overwrite=true&keepValues=false", file).Ok();
        Assert.Equal("41", (string)(await admin.GetAsync("/variables/Lauf").Ok())["value"]!);

        var export = await admin.GetAsync("/variables/export").Ok();
        Assert.Contains("global-variables.json", export.Headers["Content-Disposition"]);
        await File.WriteAllTextAsync(path, export.Text);
        var back = new GlobalVariableStore(path).Load();
        Assert.Equal(["Charge", "Lauf"], back.Select(v => v.Name).Order());
        Assert.Equal((3, 2, "41"), back.Where(v => v.Name == "Lauf").Select(v => (v.RepeatEach, v.RepeatState, v.Value)).Single());

        await admin.PostAsync("/variables/import", "{ kaputt").Fails(VariablesErrors.FileInvalid);
        await admin.PostAsync("/variables/import", """{"formatVersion":99,"variables":[]}""").Fails(VariablesErrors.FileInvalid);
        var mixed = await admin.PostAsync("/variables/import?preview=false", """{"formatVersion":1,"variables":[{"name":"Gut","value":"1"},{"name":"gut","value":"2"},{"name":"Zahl","kind":"counter","value":"x"}]}""").Ok();
        Assert.Equal(["create", "invalid", "invalid"], mixed["items"]!.AsArray().Select(i => (string)i!["action"]!));
    }

    [Fact]
    public async Task An_exhausted_counter_stays_exhausted_after_export_and_import()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var admin = await server.SignInAsync();
        await admin.PostAsync("/variables", new { name = "Ende", kind = "counter", value = "9", maximum = "9" }).Ok();
        await admin.PostAsync("/variables/draw", new { variables = new[] { "Ende" } }).Ok();
        var file = (await admin.GetAsync("/variables/export").Ok()).Text;
        await using var other = await SetzereiFixture.StartAsync();
        var target = await other.SignInAsync();
        await target.PostAsync("/variables/import?preview=false", file).Ok();
        await target.PostAsync("/variables/draw", new { variables = new[] { "Ende" } }).Fails(VariablesErrors.CounterExhausted);
    }

    [DbTheory]
    public async Task Old_history_disappears(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await CreateCounterAsync(server, "Lauf");
        var service = server.Get<GlobalVariableService>();
        var cleanup = server.Services.GetServices<IScheduledTask>().OfType<ValueHistoryCleanupTask>().Single();
        await service.DrawAsync(server.System, new DrawRequest { Variables = ["Lauf"], Count = 1 });
        await cleanup.RunAsync(default);
        Assert.Equal(2, (await service.HistoryAsync(server.System, "Lauf", new ListQuery())).Items.Count);
        server.Time.Advance(TimeSpan.FromDays(200));
        await cleanup.RunAsync(default);
        Assert.Empty((await service.HistoryAsync(server.System, "Lauf", new ListQuery())).Items);
        Assert.Equal("2", (await service.GetAsync(server.System, "Lauf")).Value);
    }

    [Fact]
    public async Task Restoring_a_backup_warns_about_counters()
    {
        await using var server = await SetzereiFixture.StartAsync();
        await server.Db.WriteAsync(tx => new CounterRestoreCleanup(server.Get<Clock>()).RunAsync(tx, default));
        var admin = await server.SignInAsync();
        Assert.DoesNotContain("variables.notice.restored", (await admin.GetAsync("/notices").Ok()).Text);
        await CreateCounterAsync(server, "Lauf");
        await server.Db.WriteAsync(tx => new CounterRestoreCleanup(server.Get<Clock>()).RunAsync(tx, default));
        Assert.Contains("variables.notice.restored", (await admin.GetAsync("/notices").Ok()).Text);
    }

    [DbTheory]
    public async Task Restoring_a_backup_names_templates_that_count_on_their_own(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.PutAsync("Fortlaufend.plakette", Samples.Bytes(StubTemplates.Remembering()));
        await server.PutAsync("Ohne.plakette", Samples.Template());
        var ids = await server.Db.ReadAsync(r => r.QueryAsync<(string Id, string Name)>("SELECT id, name FROM library_files"));
        foreach (var (id, name) in ids)
        {
            var items = name.StartsWith("Fort", StringComparison.Ordinal) ? """{"Nummer":{"value":"17"}}""" : "{}";
            await server.Db.WriteAsync(tx => tx.ExecuteAsync("INSERT INTO print_remembered (file_id, items, updated_at) VALUES (@id, @items, 1)", new { id, items }));
        }
        await server.Db.WriteAsync(tx => new CounterRestoreCleanup(server.Get<Clock>()).RunAsync(tx, default));

        var admin = await server.SignInAsync();
        var notices = (await admin.GetAsync("/notices").Ok())["items"]!.AsArray();
        var notice = notices.Single(n => (string)n!["key"]! == "variables.notice.restoredTemplates")!;
        Assert.Equal((1, "Fortlaufend.plakette"), ((int)notice["args"]!["count"]!, (string)notice["args"]!["names"]!));
        Assert.DoesNotContain(notices, n => (string)n!["key"]! == "variables.notice.restored"); // gemeinsame Zähler gibt es keine

        // Wer den Ordner nicht lesen darf, erfährt nur, dass es sie gibt.
        var other = await server.SignInWithAsync(Permissions.VariablesManage);
        notice = (await other.GetAsync("/notices").Ok())["items"]!.AsArray().Single(n => (string)n!["key"]! == "variables.notice.restoredTemplates")!;
        Assert.Equal("…", (string)notice["args"]!["names"]!);

        // Nach dem ersten Druck ist der Stand geprüft.
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE print_remembered SET updated_at = @at", new { at = server.Get<Clock>().UnixMs + 1 }));
        Assert.DoesNotContain("restoredTemplates", (await admin.GetAsync("/notices").Ok()).Text);
    }

    private static IEnumerable<string> Values(Answer answer) => answer["items"]![0]!["values"]!.AsArray().Select(v => (string)v!);

    private static Optional<string?> Set(string? value) => new(value, true);

    private static async Task<string> CreateCounterAsync(SetzereiFixture server, string name, Func<VariableInput, VariableInput>? change = null)
    {
        var input = new VariableInput { Name = Set(name), Kind = GlobalVariableKind.Counter, Value = Set("1") };
        return (await server.Get<GlobalVariableService>().CreateAsync(server.System, change?.Invoke(input) ?? input)).Id;
    }
}
