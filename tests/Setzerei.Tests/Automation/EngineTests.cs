// SPDX-License-Identifier: MIT
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Automation;

/// <summary>Höchstens einmal, in der Reihenfolge, über Neustarts hinweg.</summary>
public sealed class EngineTests
{
    [DbTheory]
    public async Task The_same_input_prints_once(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var http = await server.ActivateAsync(server.Http(AnswerTime.Printed));
        var first = await server.SendAsync(http, Article(1)).Ok();
        var second = await server.SendAsync(http, Article(1)).Ok();
        Assert.Equal((string)first["run"]!, (string)second["run"]!); // die Antwort nennt das Ergebnis der ersten Eingabe
        Assert.Equal(["1"], AutomationServer.Articles(server.Device));

        // Mit eigenem Schlüssel des Absenders zählt der, nicht der Inhalt.
        await server.SendAsync(http, Article(1), idempotencyKey: "A").Ok();
        await server.SendAsync(http, Article(2), idempotencyKey: "A").Ok();
        Assert.Equal(["1", "1"], AutomationServer.Articles(server.Device));
        var runs = await server.RunsAsync(http.Id, 4);
        Assert.Equal(["done", "duplicate", "done", "duplicate"], runs.Select(r => (string)r["state"]!));
        Assert.Equal((string)runs[0]["id"]!, (string)runs[1]["originalId"]!);

        // Nach Ablauf der Frist gilt der gleiche Inhalt wieder als neu.
        server.Server.Time.Advance(TimeSpan.FromHours(25));
        await server.SignInAgainAsync();
        await server.SendAsync(http, Article(1)).Ok();
        Assert.Equal(3, AutomationServer.Articles(server.Device).Count);
    }

    [DbTheory]
    public async Task Values_beside_the_content_make_a_new_input(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var http = await server.ActivateAsync(server.Http(AnswerTime.Printed) with { Format = new FormatDefinition { Kind = InputFormat.None } });
        await server.SendAsync(http, "", "?Artikel=77").Ok();
        await server.SendAsync(http, "", "?Artikel=78").Ok();
        await server.SendAsync(http, "", "?artikel=78").Ok();
        await server.SendAsync(http, "", "?Artikel=7&x=8").Ok();
        await server.SendAsync(http, "", "?x=8&Artikel=7").Ok();
        Assert.Equal(["77", "78", "7"], AutomationServer.Articles(server.Device));

        // Der Dateiname zählt nur, wenn er auf das Etikett kommt oder darüber entscheidet.
        var step = AutomationServer.Step("Menge");
        async Task<IEnumerable<string>> StatesAsync(string name, PrintStep with)
        {
            Directory.CreateDirectory(Path.Combine(server.Root, name));
            var (id, _) = await server.ActivateAsync(server.Folder(f => f with { Path = name, Order = FileOrder.Name }) with { Steps = [with] }, name);
            foreach (var file in new[] { "101", "102" }) server.Drop(name, $"{file}.csv", "Artikel;Menge\n5;1\n");
            return (await server.RunsAsync(id, 2)).Select(r => (string)r["state"]!);
        }

        Assert.Equal(["done", "duplicate"], await StatesAsync("ohne", step with { JobName = new ValueRule { Source = "{$file}" } }));
        Assert.Equal(["done", "done"], await StatesAsync("mit", step with { MatchNames = false, Values = new Dictionary<string, ValueRule> { ["Artikel"] = new() { Kind = ValueKind.Formula, Source = "LEFT([$file], 3)" } } }));
        Assert.Equal(["5", "101", "102"], AutomationServer.Articles(server.Device).Skip(3));
    }

    [Fact]
    public void The_key_of_an_input_keeps_its_parts_apart()
    {
        var rule = new RepeatRule(RepeatHandling.Skip, 24) { Facts = [SystemFields.File, SystemFields.Subject] };
        string Key(string content, string? name, string? subject, params (string, string)[] extra) =>
            rule.KeyOf(new Delivery { Key = "x", Bytes = System.Text.Encoding.UTF8.GetBytes(content), Name = name, Subject = subject, Extra = extra.ToDictionary(e => e.Item1, e => e.Item2) });
        var keys = new[] { Key("a", "b", "c"), Key("ab", "", "c"), Key("a", "bc", ""), Key("a", "", "bc"), Key("a", "b", "c", ("d", "e")), Key("a", "b", "c", ("de", "")), Key("a", "b", "c", ("d", ""), ("e", "")) };
        Assert.Equal(keys.Length, keys.Distinct().Count());
        Assert.Equal(Key("a", "b", "c", ("D", "1"), ("e", "2")), Key("a", "b", "c", ("E", "2"), ("d", "1")));
    }

    [DbTheory]
    public async Task What_was_canceled_before_printing_may_come_again(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var (id, _) = await server.ActivateAsync(server.Folder());
        server.Device.Mode = SimulatorMode.Refuse;
        server.Drop("a.csv", "Artikel;Menge\n1;1\n");
        string? job = null;
        await AutomationServer.UntilAsync(async () => (job = await server.Server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT MAX(job_id) FROM automation_run_jobs"))) is not null, "Auftrag wartet");
        await server.Admin.PostAsync($"/print/jobs/{job}/control", new { action = "cancel" }).Ok();
        var failed = (await server.RunsAsync(id))[0];
        Assert.Equal(("failed", AutomationErrors.NotPrinted.Code), ((string)failed["state"]!, (string)failed["error"]!["error"]!["code"]!));
        Assert.Equal((1, 1, job), ((int)failed["error"]!["error"]!["args"]!["missing"]!, (int)failed["error"]!["error"]!["args"]!["jobs"]!, (string)failed["error"]!["error"]!["args"]!["job"]!));

        server.Device.Mode = SimulatorMode.Normal;
        server.Drop("a.csv", "Artikel;Menge\n1;1\n");
        Assert.Equal("done", (string)(await server.RunsAsync(id, 2))[1]["state"]!);
        server.Drop("a.csv", "Artikel;Menge\n1;1\n");
        Assert.Equal("duplicate", (string)(await server.RunsAsync(id, 3))[2]["state"]!);
        Assert.Equal(["1"], AutomationServer.Articles(server.Device));
    }

    [DbTheory]
    public async Task Simultaneous_repeats_print_once(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var http = await server.ActivateAsync(server.Http(AnswerTime.Printed));
        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => server.SendAsync(http, Article(i % 2))));
        Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.Status));
        Assert.Equal(["0", "1"], AutomationServer.Articles(server.Device).Order());
        Assert.Equal(2, answers.Select(a => (string)a.Json["run"]!).Distinct().Count());
    }

    [DbTheory]
    public async Task Many_files_print_in_order_and_once(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var expected = Enumerable.Range(1, 120).Select(i => i.ToString()).ToList();
        for (var i = 1; i <= 120; i++) server.Drop($"{i:000}.csv", $"Artikel;Menge\n{i};1\n");
        var (id, _) = await server.ActivateAsync(server.Folder(f => f with { Order = FileOrder.Name }));
        var runs = await server.RunsAsync(id, 120, 60);
        Assert.All(runs, r => Assert.Equal("done", (string)r["state"]!));
        Assert.Equal(expected, AutomationServer.Articles(server.Device));
        await AutomationServer.UntilAsync(() => Directory.GetFiles(Path.Combine(server.In, "done")).Length == 120, "alle Dateien erledigt");
        Assert.Empty(Directory.GetFiles(server.In));
    }

    [DbTheory]
    public async Task A_restart_loses_and_doubles_nothing(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var (id, _) = await server.ActivateAsync(server.Folder(f => f with { Order = FileOrder.Name }));
        server.Device.ReadDelay = TimeSpan.FromMilliseconds(20);
        for (var i = 1; i <= 60; i++) server.Drop($"{i:000}.csv", $"Artikel;Menge\n{i};1\n");
        for (var restart = 1; restart <= 3; restart++)
        {
            await AutomationServer.UntilAsync(() => server.Device.Jobs.Count >= restart * 8, "ein Teil ist gedruckt");
            await server.RestartAsync();
        }
        var runs = await server.RunsAsync(id, 60, 60);
        Assert.Equal(60, runs.Count);
        Assert.Equal(Enumerable.Range(1, 60).Select(i => i.ToString()), AutomationServer.Articles(server.Device).Distinct());
        // Der Drucker selbst kann beim Neustart mitten in einem Auftrag „unklar“ melden; doppelt darf trotzdem nichts sein.
        Assert.Equal(AutomationServer.Articles(server.Device).Count, AutomationServer.Articles(server.Device).Distinct().Count());
        Assert.Empty(Directory.GetFiles(Path.Combine(server.In, InputFiles.WorkFolder, id)));
    }

    [DbTheory]
    public async Task A_file_taken_before_a_crash_is_found_again(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var (id, _) = await server.ActivateAsync(server.Folder());
        server.Drop("a.csv", "Artikel;Menge\n1;1\n");
        await server.RunsAsync(id);
        await server.Server.StopAsync();
        // So sieht es aus, wenn der Server zwischen Umbenennen und Annehmen ausfiel.
        File.WriteAllText(Path.Combine(server.In, InputFiles.WorkFolder, id, $"{Ids.New()}_b.csv"), "Artikel;Menge\n2;1\n");
        await server.RestartAsync();
        var runs = await server.RunsAsync(id, 2);
        Assert.Equal(["a.csv", "b.csv"], runs.Select(r => (string)r["inputName"]!));
        Assert.Equal(["1", "2"], AutomationServer.Articles(server.Device));
    }

    [DbTheory]
    public async Task A_half_submitted_run_is_completed_without_doubles(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var definition = server.Folder() with { Steps = [AutomationServer.Step("Menge") with { Combine = false }] };
        var (id, _) = await server.ActivateAsync(definition);
        server.Drop("a.csv", "Artikel;Menge\n1;1\n2;1\n3;1\n");
        var run = (string)(await server.RunsAsync(id))[0]["id"]!;
        // Der Druck kennt die Aufträge, die Ausführung aber hat ihre Annahme nicht mehr vermerkt.
        await server.Server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE automation_runs SET state = 'running', is_open = 1, finished_at = NULL, accepted = 0 WHERE id = @run", new { run });
            await tx.ExecuteAsync("UPDATE automation_run_jobs SET state = 'planned', job_id = NULL WHERE run_id = @run AND number > 1", new { run });
        });
        await server.RestartAsync();
        var again = (await server.RunsAsync(id))[0];
        Assert.Equal(("done", 3), ((string)again["state"]!, (int)again["printed"]!));
        Assert.Equal(["1", "2", "3"], AutomationServer.Articles(server.Device));
    }

    [DbTheory]
    public async Task Jobs_that_take_the_server_down_fail_but_accepted_ones_count(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var (id, _) = await server.ActivateAsync(server.Folder() with { Steps = [AutomationServer.Step("Menge") with { Combine = false }] });
        server.Drop("a.csv", "Artikel;Menge\n1;1\n2;1\n3;1\n");
        var run = (string)(await server.RunsAsync(id))[0]["id"]!;
        // Zweimal fiel der Server beim Einreichen aus: Auftrag 2 war schon angenommen, Auftrag 3 noch nicht.
        await server.Server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE automation_runs SET state = 'running', is_open = 1, finished_at = NULL, accepted = 1, begun = 2 WHERE id = @run", new { run });
            await tx.ExecuteAsync("UPDATE automation_run_jobs SET state = 'planned', job_id = NULL WHERE run_id = @run AND number > 1", new { run });
            await tx.ExecuteAsync("DELETE FROM print_job_keys WHERE idem_key = @key", new { key = Runner.KeyOf(run, 3) });
        });
        await server.RestartAsync();
        var again = (await server.RunsAsync(id))[0];
        Assert.Equal(("failed", 2), ((string)again["state"]!, (int)again["printed"]!));
        Assert.Contains("automation.inputCrashed", again["error"]!.ToJsonString());
        Assert.Equal(["1", "2", "3"], AutomationServer.Articles(server.Device)); // jedes Etikett genau einmal, wie vor dem Ausfall
        Assert.Equal(0, await server.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT SUM(begun) FROM automation_runs")));
    }

    [DbTheory]
    public async Task A_new_name_neither_loses_nor_doubles_a_half_submitted_run(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var (id, _) = await server.ActivateAsync(server.Folder() with { Steps = [AutomationServer.Step("Menge") with { Combine = false }] });
        server.Drop("a.csv", "Artikel;Menge\n1;1\n2;1\n3;1\n");
        var run = (string)(await server.RunsAsync(id))[0]["id"]!;
        await server.Server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE automation_automations SET name = 'Neuer Name', name_key = 'neuer name' WHERE id = @id", new { id });
            await tx.ExecuteAsync("UPDATE automation_runs SET state = 'running', is_open = 1, finished_at = NULL, accepted = 0 WHERE id = @run", new { run });
            await tx.ExecuteAsync("UPDATE automation_run_jobs SET state = 'planned', job_id = NULL WHERE run_id = @run AND number > 1", new { run });
            // Der dritte Auftrag sieht heute anders aus als damals; sein Schlüssel gehört trotzdem ihm.
            await tx.ExecuteAsync("UPDATE print_job_keys SET request_hash = 'anders' WHERE idem_key = @key", new { key = Runner.KeyOf(run, 3) });
        });
        await server.RestartAsync();
        var again = (await server.RunsAsync(id))[0];
        Assert.Equal(("done", 3), ((string)again["state"]!, (int)again["printed"]!));
        Assert.Equal(["1", "2", "3"], AutomationServer.Articles(server.Device));
    }

    [DbTheory]
    public async Task An_input_that_takes_the_server_down_is_put_aside(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var user = await server.UserAsync("drucker", BuiltInRoles.Operator);
        var (id, _) = await server.ActivateAsync(server.Folder(f => f with { Order = FileOrder.Name }) with { RunAs = new RunAsAccount(PrincipalKind.User, user.Id) });
        var users = server.Server.Get<UserService>();
        await users.BulkAsync(server.Server.System, "lock", [user.Id]);
        for (var i = 1; i <= 3; i++) server.Drop($"{i}.csv", $"Artikel;Menge\n{i};1\n");
        await AutomationServer.UntilAsync(async () => (int)(await server.DetailAsync(id))["waiting"]! == 3, "drei warten");
        // So steht es in der Datenbank, wenn der Server zweimal bzw. einmal beim Lesen ausfiel.
        await server.Server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE automation_runs SET begun = 2 WHERE input_name = '1.csv'");
            await tx.ExecuteAsync("UPDATE automation_runs SET begun = 1 WHERE input_name = '2.csv'");
        });
        await users.BulkAsync(server.Server.System, "unlock", [user.Id]);
        var runs = await server.RunsAsync(id, 3);
        Assert.Equal(["failed", "done", "done"], runs.Select(r => (string)r["state"]!));
        Assert.Equal(AutomationErrors.InputCrashed.Code, (string)runs[0]["error"]!["error"]!["code"]!);
        Assert.Equal(["2", "3"], AutomationServer.Articles(server.Device));
        await AutomationServer.UntilAsync(() => File.Exists(Path.Combine(server.In, "failed", "1.csv")), "Datei im Fehlerordner");
        Assert.Equal(0, await server.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT SUM(begun) FROM automation_runs WHERE state = 'done'")));
    }

    [DbTheory]
    public async Task Nothing_prints_when_one_record_is_wrong(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var (id, _) = await server.ActivateAsync(server.Folder() with { Steps = [AutomationServer.Step("Menge") with { Combine = false }] });
        server.Drop("a.csv", "Artikel;Menge\n1;1\n2;1\nabc;1\n");
        var run = (await server.RunsAsync(id))[0];
        Assert.Equal("failed", (string)run["state"]!);
        Assert.Equal(3, (int)run["error"]!["error"]!["args"]!["record"]!);
        Assert.Empty(server.Device.Jobs);
        await AutomationServer.UntilAsync(() => File.Exists(Path.Combine(server.In, "failed", "a.csv")), "Datei im Fehlerordner");
        Assert.Contains("SET-", File.ReadAllText(Path.Combine(server.In, "failed", "a.csv.error.txt")));
        Assert.Equal(1, (int)(await server.DetailAsync(id))["errors"]!);

        // Berichtigt und mit demselben Namen noch einmal abgelegt: Die gescheiterte zählt nicht als Wiederholung.
        server.Drop("a.csv", "Artikel;Menge\n1;1\n2;1\n3;1\n");
        Assert.Equal("done", (string)(await server.RunsAsync(id, 2))[1]["state"]!);
        Assert.Equal(["1", "2", "3"], AutomationServer.Articles(server.Device));
    }

    [Fact]
    public async Task A_refused_label_is_explained_in_the_language_of_the_server()
    {
        await using var server = await AutomationServer.StartAsync();
        var general = (await server.Admin.GetAsync("/settings/operations.general").Ok())["value"]!;
        general["defaultLanguage"] = "de";
        await server.SettingsAsync("operations.general", general.DeepClone());
        var (id, _) = await server.ActivateAsync(server.Folder());
        server.Drop("a.csv", "Artikel;Menge\nabc;1\n");
        var run = await server.Admin.GetAsync($"/automation-runs/{(await server.RunsAsync(id))[0]["id"]}").Ok();
        Assert.Equal("failed", (string)run["state"]!);
        Assert.Contains("Ziffern", run["error"]!["fields"]!.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), StringComparison.Ordinal);
        // Gespeichert ist der Satz in jeder Sprache; wer ihn liest, sieht ihn in seiner, der Bericht an andere Programme bleibt bei einer.
        var entry = run["error"]!["fields"]!.AsObject().First().Value![0]!;
        var sentences = entry["args"]!["byLanguage"]!.AsObject().ToDictionary(l => l.Key, l => (string)l.Value!["message"]!);
        Assert.Equal(ProductInfo.Languages.Order(), sentences.Keys.Order());
        Assert.Equal((string)entry["args"]!["message"]!, sentences["de"]);
        Assert.NotEqual(sentences["de"], sentences["en"]);
        var stored = SetzereiJson.Read<FieldError>(entry.ToJsonString())!;
        Assert.Contains(sentences["en"], server.Server.Get<ITexts>().Get("en", stored.Key, stored.Args), StringComparison.Ordinal);
        Assert.Contains(sentences["de"], server.Server.Get<ITexts>().Get("de", stored.Key, stored.Args), StringComparison.Ordinal);
        Assert.DoesNotContain("byLanguage", SetzereiJson.Write(new RunError { Error = CommonErrors.Invalid.Error().ToInfo(), Fields = new Dictionary<string, IReadOnlyList<FieldError>> { ["x"] = [stored] } }.WithoutLanguages()), StringComparison.Ordinal);
        var job = run["jobList"]!.AsArray().Single()!;
        Assert.Equal("skipped", (string)job["state"]!);
        Assert.Contains("Versand 1", job["printer"]!.ToJsonString(), StringComparison.Ordinal);
    }

    [DbTheory]
    public async Task Repeating_prints_again_and_trial_prints_nothing(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var http = await server.ActivateAsync(server.Http(AnswerTime.Printed), trial: true);
        var trial = await server.SendAsync(http, Article(1)).Ok();
        Assert.Equal(("done", true, 0), ((string)trial["state"]!, (bool)trial["trial"]!, (int)trial["printed"]!));
        Assert.Empty(server.Device.Jobs);

        // Der Wechsel in den Betrieb druckt, was im Probebetrieb nur geprüft wurde.
        await server.Admin.PostAsync($"/automations/{http.Id}/start", new { trial = false }).Ok();
        var run = (string)(await server.SendAsync(http, Article(1)).Ok())["run"]!;
        Assert.Equal(["1"], AutomationServer.Articles(server.Device));

        var repeat = await server.Admin.PostAsync($"/automation-runs/{run}/repeat").Ok(HttpStatusCode.Created);
        var runs = await server.RunsAsync(http.Id, 3);
        Assert.Equal(["1", "1"], AutomationServer.Articles(server.Device));
        Assert.Equal((run, server.Server.AdminId), ((string)runs[2]["repeatOf"]!, (string)runs[2]["requestedBy"]!["id"]!));
        Assert.Equal((string)repeat["id"]!, (string)runs[2]["id"]!);
    }

    [DbTheory]
    public async Task Stopping_keeps_what_waits(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var (id, _) = await server.ActivateAsync(server.Folder());
        await server.Admin.PostAsync($"/automations/{id}/stop").Ok();
        server.Drop("a.csv", "Artikel;Menge\n1;1\n");
        await Task.Delay(1500);
        Assert.True(File.Exists(Path.Combine(server.In, "a.csv")));
        Assert.Equal("stopped", (string)(await server.DetailAsync(id))["state"]!);
        await server.Admin.PostAsync($"/automations/{id}/start", new { trial = false }).Ok();
        await server.RunsAsync(id);
        Assert.Equal(["1"], AutomationServer.Articles(server.Device));
    }

    [DbTheory]
    public async Task Nothing_new_begins_after_a_stop_the_engine_has_not_noticed_yet(DatabaseKind kind)
    {
        // Der Ablauf fragt nur stündlich nach und bekommt kein Ereignis: Allein die Datenbank weiß, dass angehalten ist.
        await using var server = await AutomationServer.StartAsync(kind, s => s.AddSingleton(new EngineTimes { Poll = TimeSpan.FromHours(1), FirstPause = TimeSpan.FromMilliseconds(100), MaxPause = TimeSpan.FromMilliseconds(400) }));
        var (id, _) = await server.ActivateAsync(server.Folder());
        server.Drop("a.csv", "Artikel;Menge\n1;1\n");
        await server.RunsAsync(id);
        Assert.Equal(["1"], AutomationServer.Articles(server.Device));

        var waiting = new Delivery { Key = "test", Bytes = System.Text.Encoding.UTF8.GetBytes("Artikel;Menge\n2;1\n"), Name = "b.csv" };
        await server.Server.Get<RunStore>().AddAsync(id, new RepeatRule(RepeatHandling.Print, 0), [waiting], tx => tx.ExecuteAsync("UPDATE automation_automations SET enabled = 0 WHERE id = @id", new { id }));
        server.Drop("c.csv", "Artikel;Menge\n3;1\n");
        await Task.Delay(2500);
        Assert.True(File.Exists(Path.Combine(server.In, "c.csv")));
        Assert.Equal(["1"], AutomationServer.Articles(server.Device));

        await server.Admin.PostAsync($"/automations/{id}/start", new { trial = false }).Ok();
        await server.RunsAsync(id, 3);
        Assert.Equal(["1", "2", "3"], AutomationServer.Articles(server.Device));
    }

    [DbTheory]
    public async Task A_missing_account_holds_everything_until_it_is_back(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var user = await server.UserAsync("drucker", BuiltInRoles.Operator);
        var (id, _) = await server.ActivateAsync(server.Folder() with { RunAs = new RunAsAccount(PrincipalKind.User, user.Id) });
        var users = server.Server.Get<UserService>();
        await users.BulkAsync(server.Server.System, "lock", [user.Id]);
        server.Drop("a.csv", "Artikel;Menge\n1;1\n");
        await AutomationServer.UntilAsync(async () => (string)(await server.DetailAsync(id))["state"]! == "problem", "Störung gemeldet");
        var detail = await server.DetailAsync(id);
        Assert.Equal((AutomationErrors.AccountUnavailable.Code, 1), ((string)detail["problem"]!["code"]!, (int)detail["waiting"]!));
        Assert.Empty(server.Device.Jobs);

        await users.BulkAsync(server.Server.System, "unlock", [user.Id]);
        await server.RunsAsync(id);
        await AutomationServer.UntilAsync(async () => (string)(await server.DetailAsync(id))["state"]! == "running", "Störung vorbei");
        Assert.Equal(["1"], AutomationServer.Articles(server.Device));
    }

    [DbTheory]
    public async Task Waiting_runs_can_be_canceled_and_keep_their_order(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var user = await server.UserAsync("drucker", BuiltInRoles.Operator);
        var (id, _) = await server.ActivateAsync(server.Folder(f => f with { Order = FileOrder.Name }) with { RunAs = new RunAsAccount(PrincipalKind.User, user.Id) });
        var users = server.Server.Get<UserService>();
        await users.BulkAsync(server.Server.System, "lock", [user.Id]);
        for (var i = 1; i <= 3; i++) server.Drop($"{i}.csv", $"Artikel;Menge\n{i};1\n");
        await AutomationServer.UntilAsync(async () => (int)(await server.DetailAsync(id))["waiting"]! == 3, "drei warten");
        var waiting = (await server.Admin.GetAsync($"/automation-runs?filter.automation={id}&sort=receivedAt").Ok())["items"]!.AsArray();
        await server.Admin.PostAsync($"/automation-runs/{(string)waiting[1]!["id"]!}/cancel").Ok(HttpStatusCode.NoContent);
        await users.BulkAsync(server.Server.System, "unlock", [user.Id]);
        var runs = await server.RunsAsync(id, 3);
        Assert.Equal(["done", "canceled", "done"], runs.Select(r => (string)r["state"]!));
        Assert.Equal(["1", "3"], AutomationServer.Articles(server.Device));
        await AutomationServer.UntilAsync(() => File.Exists(Path.Combine(server.In, "failed", "2.csv")), "abgebrochene Datei im Fehlerordner");
        await server.Admin.PostAsync($"/automation-runs/{(string)runs[0]["id"]!}/cancel").Fails(AutomationErrors.WrongState);
    }

    [DbTheory]
    public async Task A_vanished_folder_is_a_problem_and_recovers(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var (id, _) = await server.ActivateAsync(server.Folder());
        await AutomationServer.UntilAsync(() => Directory.Exists(Path.Combine(server.In, InputFiles.WorkFolder, id)), "Ordner überwacht");
        await AutomationServer.UntilAsync(() =>
        {
            try
            {
                Directory.Delete(server.In, true);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }, "Ordner gelöscht");
        await AutomationServer.UntilAsync(async () => (string)(await server.DetailAsync(id))["state"]! == "problem", "Störung gemeldet");
        Assert.Equal(AutomationErrors.FolderUnavailable.Code, (string)(await server.DetailAsync(id))["problem"]!["code"]!);
        Directory.CreateDirectory(server.In);
        server.Drop("a.csv", "Artikel;Menge\n1;1\n");
        await server.RunsAsync(id);
        await AutomationServer.UntilAsync(async () => (string)(await server.DetailAsync(id))["state"]! == "running", "Störung vorbei");
    }

    [Fact]
    public async Task Two_nodes_share_the_work_and_take_over()
    {
        if (TestDatabases.Postgres is null) return;
        await using var server = await AutomationServer.StartAsync(DatabaseKind.PostgreSql);
        await using var second = await server.Server.StartNodeAsync(AutomationServer.Register());
        var ids = new List<(string Id, string? Key)>();
        for (var i = 0; i < 6; i++) ids.Add(await server.ActivateAsync(server.Http(AnswerTime.Printed), $"Eingang {i}"));
        await AutomationServer.UntilAsync(() => server.Engine.Active + second.Get<AutomationEngine>().Active == 6, "jede Automatik hat genau einen Knoten");

        // Angenommen wird auf beiden Knoten, verarbeitet auf dem, der die Automatik hält.
        var sent = Enumerable.Range(1, 30).Select(i => server.SendAsync(ids[i % 6], Article(i), node: i % 2 == 0 ? second : null)).ToList();
        Assert.All(await Task.WhenAll(sent), a => Assert.Equal(HttpStatusCode.OK, a.Status));
        Assert.Equal(Enumerable.Range(1, 30), AutomationServer.Articles(server.Device).Select(int.Parse).Order());

        await second.StopAsync();
        await AutomationServer.UntilAsync(() => server.Engine.Active == 6, "der andere übernimmt", 60);
        Assert.All(await Task.WhenAll(ids.Select((a, i) => server.SendAsync(a, Article(100 + i)))), a => Assert.Equal(HttpStatusCode.OK, a.Status));
        Assert.Equal(36, AutomationServer.Articles(server.Device).Count);
    }

    [DbTheory]
    public async Task After_a_restored_backup_nothing_starts_by_itself(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var (id, _) = await server.ActivateAsync(server.Folder());
        server.Drop("a.csv", "Artikel;Menge\n1;1\n");
        var run = (string)(await server.RunsAsync(id))[0]["id"]!;
        await server.Server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE automation_runs SET state = 'printing', is_open = 1, finished_at = NULL WHERE id = @run", new { run });
            await server.Server.Get<IEnumerable<IRestoreCleanup>>().OfType<AutomationRestoreCleanup>().Single().RunAsync(tx, default);
        });
        await AutomationServer.UntilAsync(async () => (string)(await server.DetailAsync(id))["state"]! == "stopped", "angehalten");
        Assert.Equal("unclear", (string)(await server.Admin.GetAsync($"/automation-runs/{run}").Ok())["state"]!);
        var notices = await server.Admin.GetAsync("/notices").Ok();
        Assert.Contains("automation.notice.restored", notices.Text);
    }

    [DbTheory]
    public async Task Old_runs_and_inputs_are_cleaned_up(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var http = await server.ActivateAsync(server.Http(AnswerTime.Printed));
        var run = (string)(await server.SendAsync(http, Article(1)).Ok())["run"]!;
        server.Server.Time.Advance(TimeSpan.FromDays(15));
        await server.SignInAgainAsync();
        await server.Server.Get<IEnumerable<IScheduledTask>>().OfType<AutomationCleanupTask>().Single().RunAsync(default);
        var detail = await server.Admin.GetAsync($"/automation-runs/{run}").Ok();
        Assert.Equal((false, false), ((bool)detail["inputAvailable"]!, (bool)detail["canRepeat"]!));
        await server.Admin.PostAsync($"/automation-runs/{run}/repeat").Fails(AutomationErrors.InputGone);
        server.Server.Time.Advance(TimeSpan.FromDays(80));
        await server.SignInAgainAsync();
        await server.Server.Get<IEnumerable<IScheduledTask>>().OfType<AutomationCleanupTask>().Single().RunAsync(default);
        await server.Admin.GetAsync($"/automation-runs/{run}").Fails(CommonErrors.NotFound);
    }

    private static string Article(int number) => $$"""{"Artikel":"{{number}}"}""";
}
