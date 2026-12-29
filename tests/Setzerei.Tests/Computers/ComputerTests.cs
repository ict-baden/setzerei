// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Agent;
using Setzerei.Core;
using Setzerei.Core.Audit;
using Setzerei.Core.Computers;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Tests.Printers;

namespace Setzerei.Tests.Computers;

/// <summary>Computer und Standorte: Anmeldung, Schlüssel, Rechte, Zustand, Drucker am Computer.</summary>
public sealed class ComputerTests
{
    private static object Poll(string boot = "a1b2c3d4", long epoch = 1, int protocol = 1, int? oldest = null, object[]? orders = null) =>
        new { boot, epoch, protocolMin = oldest ?? protocol, protocol, version = "0.1", machine = "PC", system = "Test", orders = orders ?? [], unknownField = "neuer Agent" };

    [DbTheory]
    public async Task A_code_works_once_and_gives_a_key_that_can_be_revoked(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var (id, code) = await bench.CreateAsync("Lager");
        Assert.Equal("pending", (string)(await bench.ComputerAsync(id))["state"]!);
        var agent = bench.Server.Anonymous();
        var enroll = new { code = code.ToLowerInvariant().Replace("-", " "), machine = "PC-7", system = "Windows", version = "0.1", protocolMin = 1, protocolMax = 3 };
        var answer = await agent.PostAsync("/agent/enroll", enroll).Ok();
        Assert.Equal(("Lager", 1), ((string)answer["name"]!, (int)answer["protocol"]!));
        await agent.PostAsync("/agent/enroll", enroll).Fails(ComputerErrors.CodeUnknown);

        agent.Bearer = (string)answer["key"]!;
        await agent.PostAsync("/agent/poll", Poll()).Ok();
        Assert.Equal("connected", (string)(await bench.ComputerAsync(id))["state"]!);
        Assert.DoesNotContain(agent.Bearer, (await bench.Admin.GetAsync($"/computers/{id}").Ok()).Text);

        // Sperren gilt sofort, Entsperren macht den Schlüssel wieder brauchbar.
        var version = (int)(await bench.ComputerAsync(id))["version"]!;
        await bench.Admin.PatchAsync($"/computers/{id}", new { blocked = true, version }).Ok();
        await agent.PostAsync("/agent/poll", Poll()).Fails(ComputerErrors.Blocked);
        await bench.Admin.PostAsync($"/computers/{id}/code", new { }).Fails(ComputerErrors.Locked);
        await bench.Admin.PatchAsync($"/computers/{id}", new { blocked = false, version = version + 1 }).Ok();
        await agent.PostAsync("/agent/poll", Poll()).Ok();

        // Neu verbinden löst den alten Schlüssel ab.
        await bench.Server.Anonymous().PostAsync("/agent/enroll", new { code = await bench.CodeAsync(id), protocolMin = 1, protocolMax = 1 }).Ok();
        await agent.PostAsync("/agent/poll", Poll()).Fails(ComputerErrors.KeyInvalid);

        // Ein abgelaufener Code gilt nicht mehr, ein neuer ersetzt den alten.
        var (old, late) = (await bench.CodeAsync(id), await bench.CodeAsync(id));
        await agent.PostAsync("/agent/enroll", new { code = old, protocolMin = 1, protocolMax = 1 }).Fails(ComputerErrors.CodeUnknown);
        bench.Server.Time.Advance(TimeSpan.FromHours(2));
        await agent.PostAsync("/agent/enroll", new { code = late, protocolMin = 1, protocolMax = 1 }).Fails(ComputerErrors.CodeUnknown);
        await bench.SignInAsync();
        await bench.Admin.DeleteAsync($"/computers/{id}", ("If-Match", $"\"{(int)(await bench.ComputerAsync(id))["version"]!}\"")).Ok();
        var actions = (await bench.Admin.GetAsync("/audit?limit=100").Ok())["items"]!.AsArray().Select(a => (string)a!["action"]!).ToHashSet();
        Assert.Superset(new HashSet<string> { "computer.created", "computer.codeCreated", "computer.enrolled", "computer.blocked", "computer.unblocked", "computer.deleted" }, actions);
    }

    [DbTheory]
    public async Task Guessing_codes_is_slowed_down_even_when_the_guess_is_right(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var (_, code) = await bench.CreateAsync("Lager");
        Assert.Matches("^[A-Z]{4}-[A-Z]{4}-[A-Z]{4}$", code);
        object Enroll(string text) => new { code = text, protocolMin = 1, protocolMax = 1 };
        var guesser = bench.Server.Anonymous("203.0.113.9");
        for (var i = 0; i < LoginThrottle.ComputerCodesPerAddress; i++) await guesser.PostAsync("/agent/enroll", Enroll($"BCDF-GHJK-LMN{(char)('A' + i)}")).Fails(ComputerErrors.CodeUnknown);
        await guesser.PostAsync("/agent/enroll", Enroll(code)).Fails(CommonErrors.TooManyRequests); // sonst verriete die Antwort den Treffer

        // Falsche Schlüssel und Codes bremsen einander nicht.
        guesser.Bearer = "stc_" + new string('x', 43);
        await guesser.PostAsync("/agent/poll", Poll()).Fails(ComputerErrors.KeyInvalid);
        guesser.Bearer = null;

        // Viele Adressen zusammen raten nicht schneller.
        for (var i = 0; i < LoginThrottle.ComputerCodesTogether - LoginThrottle.ComputerCodesPerAddress; i++)
            await bench.Server.Anonymous($"198.51.100.{i / 5 + 1}").PostAsync("/agent/enroll", Enroll("BCDF-GHJK-LMNP")).Fails(ComputerErrors.CodeUnknown);
        await bench.Server.Anonymous("192.0.2.1").PostAsync("/agent/enroll", Enroll(code)).Fails(CommonErrors.TooManyRequests);

        bench.Server.Time.Advance(TimeSpan.FromSeconds(61));
        await guesser.PostAsync("/agent/enroll", Enroll(code)).Ok();
    }

    /// <summary>Ein Außenlager mit vielen Computern hinter einer Adresse: Richtige Codes zählen nicht.</summary>
    [Fact]
    public async Task Many_computers_connect_from_one_address()
    {
        await using var bench = await AgentBench.StartAsync();
        var site = bench.Server.Anonymous("203.0.113.9");
        for (var i = 0; i < LoginThrottle.ComputerCodesPerAddress + 5; i++) await site.PostAsync("/agent/enroll", new { code = (await bench.CreateAsync($"PC {i}")).Code, protocolMin = 1, protocolMax = 1 }).Ok();
    }

    [DbTheory]
    public async Task An_agent_with_a_foreign_protocol_is_told_to_update(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var run = await bench.AddComputerAsync(start: false);
        var agent = bench.Server.Anonymous();
        agent.Bearer = run.Key;
        var refused = await agent.PostAsync("/agent/poll", Poll(protocol: 0, oldest: 0)).Fails(ComputerErrors.AgentOutdated);
        Assert.Equal(1, (int)refused["error"]!["args"]!["oldest"]!);
        Assert.Equal("updateRequired", (string)(await bench.ComputerAsync(run.Id))["state"]!);
        Assert.Contains((await bench.Admin.GetAsync("/notices").Ok())["items"]!.AsArray(), n => (string)n!["key"]! == "computers.notice.outdated");
        await agent.PostAsync("/agent/poll", Poll(protocol: 9, oldest: 9)).Fails(ComputerErrors.AgentOutdated);
        await agent.PostAsync("/agent/poll", Poll(protocol: 9, oldest: 1)).Ok(); // ein neuerer, der die alte Fassung noch spricht
        Assert.Equal("connected", (string)(await bench.ComputerAsync(run.Id))["state"]!);
    }

    [DbTheory]
    public async Task Two_computers_with_the_same_key_never_share_the_work(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var run = await bench.AddComputerAsync();
        var clone = bench.Server.Anonymous("198.51.100.7");
        clone.Bearer = run.Key;
        await clone.PostAsync("/agent/poll", Poll("klon0001", epoch: 1)).Fails(ComputerErrors.InUseElsewhere);
        Assert.Contains((await bench.Admin.GetAsync("/history/events?limit=50").Ok())["items"]!.AsArray(), e => (string)e!["type"]! == "computer.duplicate");
        var printer = await bench.AddPrinterAsync(run, "Etiketten");
        await bench.UntilAsync((await bench.PrintAsync(printer)).Id, PrintJobState.Sent);
        Assert.Single(run.Queues.Sent);
    }

    private static object Run(string boot, long epoch, string[]? before = null, long number = 1, object[]? orders = null) =>
        new { boot, epoch, before, number, protocolMin = 1, protocol = 1, version = "0.1", machine = "PC", system = "Test", orders = orders ?? [] };

    private static async Task<(AgentRun Computer, TestClient Agent)> ManualAsync(AgentBench bench)
    {
        var run = await bench.AddComputerAsync(start: false);
        var agent = bench.Server.Anonymous("192.0.2.10");
        agent.Bearer = run.Key;
        return (run, agent);
    }

    /// <summary>Die Zahl der Starts allein löst niemanden ab; wer die offene Anfrage des bisherigen überlebt, war kein Neustart.</summary>
    [DbTheory]
    public async Task Only_a_restart_takes_over_from_a_run_that_does_not_answer(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var (_, agent) = await ManualAsync(bench);
        await agent.PostAsync("/agent/poll", Run("original1", 5)).Ok();
        async Task Alive(string boot, long epoch, long from, Func<Task> meanwhile)
        {
            using var stop = new CancellationTokenSource();
            var polls = Task.Run(async () =>
            {
                for (var number = from; !stop.IsCancellationRequested; number++) await agent.PostAsync("/agent/poll", Run(boot, epoch, number: number)).Ok();
            });
            await meanwhile();
            await stop.CancelAsync();
            await polls;
        }
        var copy = bench.Server.Anonymous("198.51.100.7");
        copy.Bearer = agent.Bearer;
        await Alive("original1", 5, 2, async () =>
        {
            await copy.PostAsync("/agent/poll", Run("fremder01", 9, [])).Fails(ComputerErrors.InUseElsewhere); // weiß nichts vom bisherigen
            await copy.PostAsync("/agent/poll", Run("kopie0001", 9, ["original1"])).Fails(ComputerErrors.InUseElsewhere);
            await copy.PostAsync("/agent/poll", new { boot = "altagent1", epoch = 9, protocolMin = 1, protocol = 1 }).Fails(ComputerErrors.InUseElsewhere); // ohne die neuen Angaben
            await copy.PostAsync("/agent/report", new { boot = "kopie0001", epoch = 9, results = Array.Empty<object>(), stopping = true }).Fails(ComputerErrors.InUseElsewhere);
        });

        // Die Kopie ist entlarvt: Auch wenn das Original gleich danach verschwindet, muss sie die lange Frist abwarten. Sein Neustart nicht.
        await copy.PostAsync("/agent/poll", Run("altagent1", 9, ["original1"], number: 2)).Fails(ComputerErrors.InUseElsewhere);
        // Auch dabei stören sich die beiden nicht: Solange die Rückfrage für den Neustart läuft, kommt kein anderer dazwischen, nur sein nächster Start.
        var crashed = bench.Server.Anonymous("192.0.2.10");
        crashed.Bearer = agent.Bearer;
        var gone = crashed.PostAsync("/agent/poll", Run("neustart0", 6, ["original1"]));
        await AgentBench.UntilAsync(async () => await bench.Server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT rival_id FROM computers")) == "neustart0", "Rückfrage");
        await copy.PostAsync("/agent/poll", Run("kopie0002", 9, ["original1"])).Fails(ComputerErrors.InUseElsewhere);
        await agent.PostAsync("/agent/poll", Run("neustart1", 7, ["neustart0", "original1"])).Ok();
        await gone.Fails(ComputerErrors.InUseElsewhere);
        await copy.PostAsync("/agent/poll", Run("original1", 5, number: 9999)).Fails(ComputerErrors.InUseElsewhere);

        // Abgemeldet heißt sofort frei, aber nur für den Neustart.
        await agent.PostAsync("/agent/report", new { boot = "neustart1", epoch = 7, stopping = true }).Ok();
        await copy.PostAsync("/agent/poll", Run("fremder01", 9, [])).Fails(ComputerErrors.InUseElsewhere);
        await agent.PostAsync("/agent/poll", Run("neustart2", 8, ["neustart1", "original1"])).Ok();

        // Wer lange genug schweigt, verliert seinen Platz an jeden.
        bench.Server.Time.Advance(TimeSpan.FromMinutes(5));
        await copy.PostAsync("/agent/poll", Run("fremder01", 1, [])).Ok();
    }

    /// <summary>Ein Auftrag beim ersten Lauf, dann übernimmt ein anderer, der nichts davon weiß.</summary>
    [DbTheory]
    public async Task The_result_of_a_replaced_run_still_reaches_its_job(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var (run, agent) = await ManualAsync(bench);
        var (job, order) = await HandOverAsync(bench, run, agent, "original1");
        bench.Server.Time.Advance(TimeSpan.FromMinutes(2));
        await bench.SignInAsync();
        var other = bench.Server.Anonymous("198.51.100.7");
        other.Bearer = agent.Bearer;
        await bench.Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE computers SET seen_until = 1"));
        await other.PostAsync("/agent/poll", Run("anderer01", 1, [])).Ok();
        Assert.Equal(PrintingErrors.ComputerLost.Code, (await bench.UntilAsync(job, PrintJobState.Unclear)).Error!.Code);

        object Report(string id) => new { boot = "original1", epoch = 1, results = new[] { new { id, state = "done", started = true } } };
        await agent.PostAsync("/agent/report", Report(order)).Ok();
        var detail = await bench.Server.Get<PrintQueueService>().GetAsync(bench.Server.System, job);
        Assert.Equal("reportedSent", detail.Events[^1].Action);
        Assert.Equal(PrintJobState.Unclear, detail.Item.Job.State);
        await agent.PostAsync("/agent/poll", Run("original1", 1, number: 99)).Fails(ComputerErrors.InUseElsewhere);
        await agent.PostAsync("/agent/report", new { boot = "original1", epoch = 1, inventory = new { queues = Array.Empty<object>() } }).Fails(ComputerErrors.InUseElsewhere);
    }

    /// <summary>Eine Anfrage, die unterwegs von einer neueren überholt wurde, kennt den laufenden Auftrag noch nicht. Sie darf ihn nicht beenden.</summary>
    [DbTheory]
    public async Task A_late_request_changes_nothing(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var (run, agent) = await ManualAsync(bench);
        var (job, order) = await HandOverAsync(bench, run, agent, "original1");
        var late = await agent.PostAsync("/agent/poll", Run("original1", 1, number: 1)).Ok();
        Assert.Empty(late["orders"]!.AsArray());
        Assert.Equal(["handed"], await bench.OrdersAsync());
        await agent.PostAsync("/agent/report", new { boot = "original1", epoch = 1, results = new[] { new { id = order, state = "done", started = true } } }).Ok();
        await bench.UntilAsync(job, PrintJobState.Sent);
    }

    /// <summary>Spielt einen Agenten von Hand, bis ihm ein Auftrag zum Senden übergeben ist.</summary>
    private static async Task<(string Job, string Order)> HandOverAsync(AgentBench bench, AgentRun run, TestClient agent, string boot)
    {
        await agent.PostAsync("/agent/poll", Run(boot, 1)).Ok();
        var printer = await bench.AddPrinterAsync(run, "Etiketten");
        var job = (await bench.PrintAsync(printer)).Id;
        var number = 1L;
        async Task<string> NextAsync(string action, params object[] known)
        {
            while (true)
            {
                var work = await agent.PostAsync("/agent/poll", Run(boot, 1, number: ++number, orders: known)).Ok();
                if (work["orders"]!.AsArray().FirstOrDefault(o => (string)o!["action"]! == action) is { } order) return (string)order["id"]!;
                Assert.True(number < 50, $"kein {action}");
            }
        }
        var id = await NextAsync("open");
        await agent.PostAsync("/agent/report", new { boot, epoch = 1, results = new[] { new { id, state = "ready" } } }).Ok();
        Assert.Equal(id, await NextAsync("send", new { id, state = "ready" }));
        await agent.PostAsync("/agent/poll", Run(boot, 1, number: ++number, orders: [new { id, state = "sending" }])).Ok();
        return (job, id);
    }

    [Fact]
    public async Task The_status_tells_why_a_computer_is_not_connected()
    {
        await using var bench = await AgentBench.StartAsync();
        var (run, agent) = await ManualAsync(bench);
        async Task<(bool Connected, bool Elsewhere, bool Refused)> Status(string boot)
        {
            var status = await agent.GetAsync($"/agent/status?min=1&max=1&boot={boot}").Ok();
            return ((bool)status["connected"]!, (bool)status["elsewhere"]!, status["refusedAt"] is not null);
        }
        Assert.Equal((false, false, false), await Status("original1"));
        await agent.PostAsync("/agent/poll", Run("original1", 1)).Ok();
        Assert.Equal((true, false, false), await Status("original1"));
        Assert.Equal((true, true, false), await Status("kopie0001"));
        await agent.PostAsync("/agent/poll", Run("fremder01", 1, [])).Fails(ComputerErrors.InUseElsewhere);
        Assert.Equal((true, false, true), await Status("original1")); // gefragt hat nur jemand, übernommen niemand

        await agent.GetAsync("/agent/status?min=9&max=9").Fails(ComputerErrors.AgentOutdated);
        Assert.Equal("connected", (string)(await bench.ComputerAsync(run.Id))["state"]!);
        await bench.Admin.PostAsync("/computers/bulk", new { action = "block", ids = new[] { run.Id } }).Ok();
        await agent.GetAsync("/agent/status").Fails(ComputerErrors.Blocked);
        await bench.Admin.PostAsync("/computers/bulk", new { action = "delete", ids = new[] { run.Id } }).Ok();
        await agent.GetAsync("/agent/status").Fails(ComputerErrors.KeyInvalid);
    }

    /// <summary>Entsperrt oder aus einer Sicherung zurück wird ein Computer wieder erwartet: Kommt er nicht, gibt es nach der vollen Frist genau eine Meldung.</summary>
    [DbTheory]
    public async Task A_computer_that_does_not_come_back_after_unblocking_or_a_restore_is_reported(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var agent = await bench.AddComputerAsync();
        await agent.StopAsync();
        await bench.StateAsync(agent.Id, "disconnected");
        var watcher = bench.Server.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<ComputerWatcher>().Single();
        async Task<int> Alerts()
        {
            await watcher.CheckAsync(default);
            return (int)await bench.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM history_events WHERE type = 'computer.offline'"));
        }
        async Task Block(bool blocked) => await bench.Admin.PostAsync("/computers/bulk", new { action = blocked ? "block" : "unblock", ids = new[] { agent.Id } }).Ok();
        async Task Pass(TimeSpan time)
        {
            bench.Server.Time.Advance(time);
            await bench.SignInAsync();
        }

        await Block(true);
        await Pass(TimeSpan.FromMinutes(30));
        Assert.Equal(0, await Alerts()); // gesperrt fehlt er niemandem
        await Block(false);
        await Pass(TimeSpan.FromSeconds(50));
        Assert.Equal(0, await Alerts());
        await Pass(TimeSpan.FromSeconds(20));
        Assert.Equal(1, await Alerts());

        async Task RestoreAsync() => await bench.Server.Db.WriteAsync(async tx =>
        {
            foreach (var cleanup in bench.Server.Services.GetServices<IRestoreCleanup>()) await cleanup.RunAsync(tx, default);
        });
        await RestoreAsync(); // schon damals gemeldet, die Meldung ist noch offen
        await Pass(TimeSpan.FromMinutes(5));
        Assert.Equal(1, await Alerts());

        await agent.StartAsync();
        await bench.StateAsync(agent.Id, "connected");
        await agent.StopAsync();
        await RestoreAsync();
        await Pass(TimeSpan.FromSeconds(50));
        Assert.Equal(1, await Alerts());
        await Pass(TimeSpan.FromSeconds(20));
        Assert.Equal(2, await Alerts());
    }

    [DbTheory]
    public async Task Connected_computers_stay_and_unused_ones_go_after_the_chosen_time(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var agent = await bench.AddComputerAsync("Läuft");
        var refused = await bench.Admin.DeleteAsync($"/computers/{agent.Id}", ("If-Match", "\"1\"")).Fails(ComputerErrors.StillConnected);
        Assert.Equal("Läuft", (string)refused["error"]!["args"]!["computer"]!);
        var (never, _) = await bench.CreateAsync("Nie verbunden");
        var (printing, _) = await bench.CreateAsync("Mit Drucker");
        await bench.Admin.PostAsync("/printers", new { name = "Tor", address = "Etiketten", connection = "system", computerId = printing }).Ok(HttpStatusCode.Created);
        var gone = await bench.AddComputerAsync("Ausgemustert");
        await gone.StopAsync();
        await bench.StateAsync(gone.Id, "disconnected");

        async Task<string[]> Cleaned(TimeSpan time)
        {
            bench.Server.Time.Advance(time);
            await bench.SignInAsync();
            await bench.StateAsync(agent.Id, "connected");
            await bench.Server.Services.GetServices<IScheduledTask>().Single(t => t.Name == "computers.cleanup").RunAsync(default);
            return (await bench.Admin.GetAsync("/computers?sort=name").Ok()).Names();
        }
        Assert.Equal(4, (await Cleaned(TimeSpan.FromDays(400))).Length); // ohne Einstellung bleibt alles
        await bench.CodeAsync(gone.Id);
        await bench.Admin.PutAsync("/settings/computers.connection", new { version = 0, value = new { offlineSeconds = 60, unusedDays = 90 } }).Ok();
        Assert.Equal(["Ausgemustert", "Läuft", "Mit Drucker"], await Cleaned(TimeSpan.FromMinutes(1))); // ein offener Code: Den will noch jemand benutzen
        Assert.Equal(["Läuft", "Mit Drucker"], await Cleaned(TimeSpan.FromHours(2)));
        var entry = (await bench.Admin.GetAsync("/audit?limit=100").Ok())["items"]!.AsArray().Where(a => (string)a!["action"]! == "computer.unusedDeleted").ToList();
        Assert.Equal(2, entry.Count);
        Assert.NotEqual(never, gone.Id);
    }

    [DbTheory]
    public async Task Computers_follow_the_rights_of_their_printer_group(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var (nord, sued) = (await bench.Server.AddPrinterGroupAsync("Nord"), await bench.Server.AddPrinterGroupAsync("Süd"));
        var (mine, _) = await bench.CreateAsync("Nord-PC", nord);
        var (other, _) = await bench.CreateAsync("Süd-PC", sued);
        var viewer = await bench.Server.SignInForGroupsAsync([], (nord, [PrinterRight.See]));
        Assert.Equal(["Nord-PC"], (await viewer.GetAsync("/computers").Ok()).Names());
        Assert.Equal(1, (int)(await viewer.GetAsync("/computers/summary").Ok())["total"]!);
        await viewer.GetAsync($"/computers/{other}").Fails(CommonErrors.NotFound);
        await viewer.PostAsync($"/computers/{mine}/code", new { }).Fails(CommonErrors.Forbidden);
        await viewer.GetAsync("/computers/queues").Fails(CommonErrors.Forbidden);

        var manager = await bench.Server.SignInForGroupsAsync([Permissions.PrintersComputers, Permissions.PrintersManage], (nord, [PrinterRight.See, PrinterRight.Manage]));
        await manager.PostAsync("/computers", new { name = "Ohne Gruppe" }).Fails(CommonErrors.Invalid);
        await manager.PostAsync("/computers", new { name = "Noch einer", groupId = nord }).Ok(HttpStatusCode.Created);
        await manager.PostAsync($"/computers/{mine}/code", new { hours = 24 }).Ok();
        await manager.PostAsync("/printers", new { name = "Fremd", address = "X", connection = "system", computerId = other, groupId = nord }).Fails(CommonErrors.Invalid);

        // Eine Gruppe mit Computern lässt sich nicht einfach löschen; mit Umzug bleiben sie erhalten.
        await bench.Admin.DeleteAsync($"/printer-groups/{nord}", ("If-Match", "\"1\"")).Fails(PrinterErrors.GroupNotEmpty);
        await bench.Admin.DeleteAsync($"/printer-groups/{nord}?moveContents=true", ("If-Match", "\"1\"")).Ok();
        Assert.Null((await bench.ComputerAsync(mine))["group"]);
    }

    [DbTheory]
    public async Task Reported_queues_become_printers_and_show_their_drivers(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var site = (string)(await bench.Admin.PostAsync("/sites", new { name = "Werk Nord", address = "Hafenstraße 1", contact = "Technik" }).Ok(HttpStatusCode.Created))["id"]!;
        await bench.Admin.PostAsync("/sites", new { name = "werk nord" }).Fails(CommonErrors.NameTaken);
        var queues = new FakeQueues().Add("Etiketten Tor 1", "USB001", "Musterdruck 203").Add("Büro", "IP_10.0.0.9", "Laserdruck");
        var agent = await bench.AddComputerAsync("Tor-PC", queues: queues, siteId: site);
        var computer = await bench.ComputerAsync(agent.Id);
        Assert.Equal(("Werk Nord", 2), ((string)computer["site"]!["name"]!, (int)computer["newQueues"]!));
        Assert.Equal(["Büro", "Etiketten Tor 1"], computer["queues"]!.AsArray().Select(q => (string)q!["name"]!));

        var printer = await bench.AddPrinterAsync(agent, "Etiketten Tor 1", "Tor 1");
        await bench.Admin.PostAsync("/printers", new { name = "Doppelt", address = "etiketten tor 1", connection = "system", computerId = agent.Id }).Fails(PrinterErrors.AddressTaken);
        var (other, _) = await bench.CreateAsync("Anderer");
        await bench.Admin.PostAsync("/printers", new { name = "Anderswo", address = "Etiketten Tor 1", connection = "system", computerId = other }).Ok(HttpStatusCode.Created); // gleicher Name an einem anderen Computer
        var item = (await bench.Admin.GetAsync($"/printers/{printer}").Ok()).Json;
        Assert.Equal(("Tor-PC", "Werk Nord"), ((string)item["computer"]!["name"]!, (string)item["site"]!["name"]!));
        Assert.Equal(["Tor 1"], (await bench.Admin.GetAsync($"/printers?filter.computerId={agent.Id}").Ok()).Names());
        Assert.Equal(["Tor 1"], (await bench.Admin.GetAsync($"/printers?filter.siteId={site}").Ok()).Names());
        await bench.Admin.GetAsync("/print/queues").Ok();

        var environment = (await bench.Admin.GetAsync("/computers/queues?sort=name").Ok())["items"]!.AsArray();
        Assert.Equal([("Büro", "Laserdruck", false), ("Etiketten Tor 1", "Musterdruck 203", true)], environment.Select(e => ((string)e!["queue"]!["name"]!, (string)e["queue"]!["driver"]!, (bool)e["queue"]!["known"]!)));
        var csv = (await bench.Admin.GetAsync("/computers/queues/export?language=de").Ok()).Text;
        Assert.Contains("Musterdruck 203", csv);
        Assert.Contains("Werk Nord", csv);

        // Was am Computer dazukommt oder verschwindet, erscheint von selbst; auf Wunsch sofort.
        queues.Queues.Remove("Büro");
        queues.Add("Neu");
        await bench.Admin.PostAsync($"/computers/{agent.Id}/refresh").Ok();
        await AgentBench.UntilAsync(async () => (await bench.ComputerAsync(agent.Id))["queues"]!.AsArray().Select(q => (string)q!["name"]!).SequenceEqual(["Etiketten Tor 1", "Neu"]), "neue Liste");

        await bench.Admin.DeleteAsync($"/computers/{agent.Id}", ("If-Match", "\"1\"")).Fails(ComputerErrors.HasPrinters);
        await bench.Admin.DeleteAsync($"/sites/{site}", ("If-Match", "\"1\"")).Fails(ComputerErrors.SiteInUse);
        var sites = (await bench.Admin.GetAsync("/sites").Ok())["items"]!.AsArray();
        Assert.Equal((1, 1), ((int)sites[0]!["computers"]!["connected"]!, (int)sites[0]!["printers"]!["total"]!));
        await bench.Server.Get<IAuditLog>().WriteAsync(Actor.System(), new AuditEntry("operations", "backup.created"), default);
        var system = (await bench.Admin.GetAsync("/system").Ok()).Json;
        Assert.Equal(1, (int)system["computers"]!["connected"]!);
        Assert.NotNull(system["lastBackupAt"]);
        Assert.Null(system["lastArchiveAt"]);
    }

    [DbTheory]
    public async Task Several_computers_change_at_once_and_mixed_drivers_stand_out(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var group = await bench.Server.AddPrinterGroupAsync("Nord");
        var site = (string)(await bench.Admin.PostAsync("/sites", new { name = "Werk" }).Ok(HttpStatusCode.Created))["id"]!;
        var one = await bench.AddComputerAsync("PC 1", queues: new FakeQueues().Add("A", "USB001", "Musterdruck 203").Add("B", "USB002", "Laserdruck"));
        var two = await bench.AddComputerAsync("PC 2", queues: new FakeQueues().Add("A", "USB001", "Musterdruck 203"));
        string[] both = [one.Id, two.Id];

        await bench.Admin.PostAsync("/computers/bulk", new { action = "assignSite", ids = both, siteId = site }).Ok();
        await bench.Admin.PostAsync("/computers/bulk", new { action = "move", ids = both, groupId = group }).Ok();
        Assert.Equal(["PC 1", "PC 2"], (await bench.Admin.GetAsync($"/computers?filter.siteId={site}&filter.groupId={group}").Ok()).Names());
        Assert.Equal(2, (int)(await bench.Admin.GetAsync("/printer-groups").Ok())["items"]!.AsArray().Single(g => (string)g!["id"]! == group)!["computerCount"]!);
        await bench.Admin.PostAsync("/computers/bulk", new { action = "unsinn", ids = both }).Fails(CommonErrors.Invalid);

        // Dieselbe Fassung überall fällt nicht auf, zwei Fassungen stehen vorn.
        var drivers = (await bench.Admin.GetAsync("/computers/drivers").Ok())["items"]!.AsArray();
        Assert.Equal(["Laserdruck", "Musterdruck 203"], drivers.Select(d => (string)d!["driver"]!));
        Assert.All(drivers, d => Assert.Single(d!["versions"]!.AsArray()));
        await bench.Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE computer_queues SET driver_version = '0.9' WHERE computer_id = @Id", new { two.Id }));
        var mixed = (await bench.Admin.GetAsync("/computers/drivers").Ok())["items"]!.AsArray()[0]!;
        Assert.Equal(("Musterdruck 203", 2, 2), ((string)mixed["driver"]!, (int)mixed["queues"]!, mixed["versions"]!.AsArray().Count));

        await bench.Admin.PostAsync("/computers/bulk", new { action = "block", ids = both }).Ok();
        await bench.StateAsync(one.Id, "blocked");
        await bench.Admin.PostAsync($"/computers/{one.Id}/code", new { }).Fails(ComputerErrors.Locked);
        await bench.Admin.PostAsync("/computers/bulk", new { action = "delete", ids = both }).Ok();
        Assert.Equal(0, (int)(await bench.Admin.GetAsync("/computers/summary").Ok())["total"]!);
    }

    [DbTheory]
    public async Task State_certificate_and_search_come_from_the_computer(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var device = bench.Device();
        var agent = await bench.AddComputerAsync(policy: new AgentPolicy { Networks = ["127.0.0.1/32"], Ports = [int.Parse(device.Address.Split(':')[1], CultureInfo.InvariantCulture)] });
        var printer = await bench.AddPrinterAsync(agent, device.Address, connection: "network");
        async Task<(string Health, string? Reason)> Check()
        {
            var status = (await bench.Admin.PostAsync($"/printers/{printer}/check").Ok())["status"]!;
            return ((string)status["health"]!, (string?)status["reasons"]!.AsArray().FirstOrDefault());
        }
        Assert.Equal(("ready", null), await Check());
        device.PaperOut = true;
        Assert.Equal(("error", "printers.reason.paperOut"), await Check());
        device.PaperOut = false;

        var found = await bench.Admin.PostAsync("/printers/discover", new { computerId = agent.Id, network = "127.0.0.1/32" }).Ok();
        Assert.Equal(device.Address, (string)Assert.Single(found["items"]!.AsArray())!["address"]!);
        await bench.Admin.PostAsync("/printers/discover", new { computerId = agent.Id, network = "10.99.0.0/24" }).Fails(PrinterErrors.NetworkNotAllowed);

        agent.Files.Save(new AgentPolicy());
        await AgentBench.UntilAsync(async () => await Check() == ("error", PrinterReasons.TargetNotAllowed), "nicht mehr erlaubt");
        await agent.StopAsync();
        Assert.Equal(("offline", PrinterReasons.ComputerOffline), await Check());
        Assert.Empty(device.Jobs);
    }

    [DbTheory]
    public async Task A_failing_computer_alerts_once_for_all_its_printers(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var agent = await bench.AddComputerAsync("Tor-PC", queues: new FakeQueues().Add("A").Add("B"));
        await bench.AddPrinterAsync(agent, "A", "Tor A");
        await bench.AddPrinterAsync(agent, "B", "Tor B");
        await bench.Admin.PostAsync("/alert-rules", new { name = "Computer", enabled = true, definition = new { events = new { minSeverity = "error", types = new[] { "computer.offline" } }, recipients = new object[] { new { address = "technik@werk.example" } } } }).Ok(HttpStatusCode.Created);
        agent.Wire.Down = true;
        await bench.PassAsync(TimeSpan.FromMinutes(10));
        async Task<List<string>> Types() => [.. (await bench.Admin.GetAsync("/history/events?limit=100").Ok())["items"]!.AsArray().Select(e => (string)e!["type"]!)];
        await AgentBench.UntilAsync(async () => (await Types()).Contains("computer.offline"), "Meldung");
        var alerts = (await bench.Admin.GetAsync("/alerts").Ok())["items"]!.AsArray();
        Assert.Single(alerts);
        Assert.DoesNotContain("printer.offline", await Types());
        agent.Wire.Down = false;
        await AgentBench.UntilAsync(async () => (await Types()).Contains("computer.online"), "Entwarnung");
        Assert.Equal(1, (await Types()).Count(t => t == "computer.offline"));
    }

    [Fact]
    public async Task Redirecting_moves_jobs_away_from_a_missing_computer()
    {
        await using var bench = await AgentBench.StartAsync();
        var agent = await bench.AddComputerAsync();
        var device = bench.Device();
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        var spare = await bench.Server.AddPrinterAsync("Ersatz", device.Address);
        await agent.StopAsync();
        var job = await bench.PrintAsync(printer);
        await AgentBench.UntilAsync(async () => (await bench.Server.Get<IPrintService>().GetAsync(bench.Server.System, job.Id)).Error is not null, "wartet");
        await bench.Admin.PostAsync($"/printers/{printer}/control", new { action = "redirect", targetId = spare.Id }).Ok();
        await bench.UntilAsync(job.Id, PrintJobState.Printed, PrintJobState.Sent);
        await agent.StartAsync();
        await bench.StateAsync(agent.Id, "connected");
        Assert.Single(device.Jobs);
        Assert.Empty(agent.Queues.Sent);
    }

    [Fact]
    public async Task After_a_restore_computers_reconnect_without_old_work()
    {
        await using var bench = await AgentBench.StartAsync();
        var agent = await bench.AddComputerAsync();
        await bench.Server.Db.WriteAsync(async tx =>
        {
            foreach (var cleanup in bench.Server.Services.GetServices<IRestoreCleanup>()) await cleanup.RunAsync(tx, default);
        });
        await bench.SignInAsync();
        await bench.StateAsync(agent.Id, "connected");
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        await bench.UntilAsync((await bench.PrintAsync(printer)).Id, PrintJobState.Sent);
    }
}
