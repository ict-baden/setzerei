// SPDX-License-Identifier: MIT
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Agent;
using Setzerei.Core;
using Setzerei.Core.Computers;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Printing;

namespace Setzerei.Tests.Computers;

/// <summary>Druck über den Agenten: höchstens einmal, auch wenn Leitung, Agent oder Server an einer beliebigen Stelle ausfallen.</summary>
public sealed class AgentPrintTests
{
    private static readonly AgentPolicy Local = new() { Networks = ["127.0.0.1"], Ports = [.. Enumerable.Range(1, 65535)] };

    [DbTheory]
    public async Task Jobs_reach_system_queues_and_network_printers_of_the_computer(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var agent = await bench.AddComputerAsync(policy: Local);
        var device = bench.Device();
        var queue = await bench.AddPrinterAsync(agent, "Etiketten");
        var network = await bench.AddPrinterAsync(agent, device.Address, "Tor 2", "network");

        var data = "^XA^FDEins^FS^XZ"u8.ToArray();
        var first = await bench.PrintAsync(queue, data, "Lieferung 7");
        await bench.UntilAsync(first.Id, PrintJobState.Sent);
        var sent = Assert.Single(agent.Queues.Sent);
        Assert.Equal(("Etiketten", "Lieferung 7"), (sent.Queue, sent.Name));
        Assert.Equal(data, sent.Data);

        // Ein Netzwerkdrucker am Computer bestätigt den Druck wie einer am Server.
        var second = await bench.PrintAsync(network, data);
        await bench.UntilAsync(second.Id, PrintJobState.Printed);
        Assert.Equal(data, Assert.Single(device.Jobs).Data);

        // Die Reihenfolge je Drucker bleibt.
        var jobs = new List<PrintJobInfo>();
        for (var i = 0; i < 12; i++) jobs.Add(await bench.PrintAsync(queue, name: $"Nr {i}"));
        foreach (var job in jobs) await bench.UntilAsync(job.Id, PrintJobState.Sent);
        Assert.Equal(Enumerable.Range(0, 12).Select(i => $"Nr {i}"), agent.Queues.Sent.Skip(1).Select(s => s.Name));
    }

    [DbTheory]
    public async Task Jobs_wait_while_the_computer_is_away_and_start_when_it_returns(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var agent = await bench.AddComputerAsync();
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        await agent.StopAsync();
        await bench.StateAsync(agent.Id, "disconnected");

        var job = await bench.PrintAsync(printer);
        await AgentBench.UntilAsync(async () => (await bench.Server.Get<IPrintService>().GetAsync(bench.Server.System, job.Id)).Error?.Code == PrintingErrors.ComputerOffline.Code, "wartet auf den Computer");
        Assert.Empty(agent.Queues.Sent);
        await agent.StartAsync();
        await bench.UntilAsync(job.Id, PrintJobState.Sent);
        Assert.Single(agent.Queues.Sent);
    }

    /// <summary>Eine Antwort des Servers geht einmal verloren. Der Auftrag kommt trotzdem genau einmal an.</summary>
    [Theory]
    [InlineData("/poll", "\"action\":\"open\"")]
    [InlineData("/poll", "\"action\":\"send\"")]
    [InlineData("/report", "accepted")]
    [InlineData("/data", "")]
    public async Task A_lost_answer_never_loses_or_doubles_a_job(string path, string text)
    {
        await using var bench = await AgentBench.StartAsync();
        var agent = await bench.AddComputerAsync();
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        var lost = 0;
        agent.Wire.LoseAnswer = (p, t) => p.EndsWith(path, StringComparison.Ordinal) && t.Contains(text, StringComparison.Ordinal) && Interlocked.Increment(ref lost) == 1;
        var job = await bench.PrintAsync(printer);
        await bench.UntilAsync(job.Id, PrintJobState.Sent);
        await Task.Delay(300);
        Assert.True(lost >= 1);
        Assert.Single(agent.Queues.Sent);
    }

    [Fact]
    public async Task A_result_that_cannot_be_reported_is_reported_later()
    {
        await using var bench = await AgentBench.StartAsync(times: AgentBench.FastTimes with { Grace = TimeSpan.FromMinutes(5) });
        var agent = await bench.AddComputerAsync();
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        agent.Queues.OnSend = _ =>
        {
            agent.Wire.Down = true; // die Leitung reißt, während gedruckt wird
            return Task.CompletedTask;
        };
        var job = await bench.PrintAsync(printer);
        await AgentBench.UntilAsync(() => Task.FromResult(agent.Queues.Sent.Count == 1), "gesendet");
        await Task.Delay(300);
        Assert.Equal(PrintJobState.Sending, (await bench.Server.Get<IPrintService>().GetAsync(bench.Server.System, job.Id)).State);
        agent.Queues.OnSend = null;
        agent.Wire.Down = false;
        await bench.UntilAsync(job.Id, PrintJobState.Sent);
        Assert.Single(agent.Queues.Sent);
    }

    [DbTheory]
    public async Task A_computer_that_fails_while_sending_leaves_the_job_unclear(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var agent = await bench.AddComputerAsync();
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        agent.Queues.OnSend = ct => Task.Delay(TimeSpan.FromSeconds(30), ct);
        var job = await bench.PrintAsync(printer);
        await AgentBench.UntilAsync(() => Task.FromResult(agent.Queues.Sent.Count == 1), "Senden begonnen");

        var again = bench.Track(agent.Crash());
        agent.Queues.OnSend = null;
        await again.StartAsync();
        var unclear = await bench.UntilAsync(job.Id, PrintJobState.Unclear);
        Assert.Equal(PrintingErrors.ComputerLost.Code, unclear.Error!.Code);
        await Task.Delay(300);
        Assert.Single(agent.Queues.Sent); // nie ein zweites Mal

        // Danach druckt der Computer weiter.
        var next = await bench.PrintAsync(printer);
        await bench.UntilAsync(next.Id, PrintJobState.Sent);
    }

    [Fact]
    public async Task A_result_survives_the_failure_of_the_computer()
    {
        await using var bench = await AgentBench.StartAsync(times: AgentBench.FastTimes with { Grace = TimeSpan.FromMinutes(5) });
        var agent = await bench.AddComputerAsync();
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        agent.Wire.LoseRequest = p => p.EndsWith("/report", StringComparison.Ordinal) && agent.Queues.Sent.Count > 0;
        var job = await bench.PrintAsync(printer);
        await AgentBench.UntilAsync(() => Task.FromResult(File.ReadAllTextShared(agent.Files.Folder.Path(AgentFiles.JournalFile)).Contains("\"done\"", StringComparison.Ordinal)), "Ergebnis gespeichert");
        var again = bench.Track(agent.Crash());
        await again.StartAsync();
        await bench.UntilAsync(job.Id, PrintJobState.Sent);
        Assert.Single(agent.Queues.Sent);
    }

    [Fact]
    public async Task A_computer_that_fails_before_the_first_byte_prints_after_the_restart()
    {
        await using var bench = await AgentBench.StartAsync();
        var agent = await bench.AddComputerAsync();
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        agent.Wire.LoseAnswer = (p, _) => p.EndsWith("/data", StringComparison.Ordinal); // er bekommt die Daten nie
        var job = await bench.PrintAsync(printer);
        await AgentBench.UntilAsync(async () => (await bench.OrdersAsync()).Count > 0, "angeboten");
        await Task.Delay(200);
        var again = bench.Track(agent.Crash());
        await again.StartAsync();
        await bench.UntilAsync(job.Id, PrintJobState.Sent);
        Assert.Single(agent.Queues.Sent);
    }

    [DbTheory]
    public async Task A_computer_that_never_comes_back_leaves_the_job_unclear_and_its_late_answer_only_informs(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var agent = await bench.AddComputerAsync();
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        agent.Queues.OnSend = _ =>
        {
            agent.Wire.Down = true;
            return Task.CompletedTask;
        };
        var job = await bench.PrintAsync(printer);
        await AgentBench.UntilAsync(() => Task.FromResult(agent.Queues.Sent.Count == 1 && agent.Wire.Down), "gesendet");
        await bench.PassAsync(TimeSpan.FromMinutes(5));
        await bench.UntilAsync(job.Id, PrintJobState.Unclear);
        agent.Queues.OnSend = null;
        agent.Wire.Down = false;
        async Task<string[]> History() => [.. (await bench.Server.Get<PrintQueueService>().GetAsync(bench.Server.System, job.Id)).Events.Select(e => e.Action)];
        await AgentBench.UntilAsync(async () => (await History()).Contains("reportedSent"), "nachträgliche Meldung");
        Assert.Equal(PrintJobState.Unclear, (await bench.Server.Get<IPrintService>().GetAsync(bench.Server.System, job.Id)).State);
        Assert.Single(agent.Queues.Sent);
    }

    [Fact]
    public async Task A_restart_of_the_server_while_sending_keeps_the_result()
    {
        await using var bench = await AgentBench.StartAsync();
        // Der Neustart fällt mitten ins Senden: Auf einem ausgelasteten Rechner dauert er länger als die kurze Frist dafür
        var agent = await bench.AddComputerAsync(times: AgentRun.FastTimes with { Send = TimeSpan.FromMinutes(3) });
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        var release = new TaskCompletionSource();
        agent.Queues.OnSend = _ => release.Task;
        var job = await bench.PrintAsync(printer);
        await AgentBench.UntilAsync(() => Task.FromResult(agent.Queues.Sent.Count == 1), "Senden begonnen");
        await bench.Server.RestartAsync(services: AgentBench.Services());
        release.SetResult();
        await bench.UntilAsync(job.Id, PrintJobState.Sent);
        Assert.Single(agent.Queues.Sent);
    }

    /// <summary>Eine Kopie kennt Schlüssel, Tagebuch und Lauf des Originals und hat die höhere Zahl der Starts. Trotzdem arbeitet nur das Original weiter.</summary>
    [DbTheory]
    public async Task A_copy_never_takes_the_place_of_a_working_computer(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var original = await bench.AddComputerAsync();
        var printer = await bench.AddPrinterAsync(original, "Etiketten");
        var release = new TaskCompletionSource();
        original.Queues.OnSend = _ => release.Task;
        var running = await bench.PrintAsync(printer);
        await AgentBench.UntilAsync(() => Task.FromResult(original.Queues.Sent.Count == 1), "Senden begonnen");

        var copy = bench.Track(original.Copy(new FakeQueues().Add("Etiketten"))); // auch der begonnene Auftrag steht in ihrem Tagebuch
        await copy.StartAsync();
        await AgentBench.UntilAsync(async () => (await bench.Admin.GetAsync("/history/events?limit=50").Ok())["items"]!.AsArray().Any(e => (string)e!["type"]! == "computer.duplicate"), "Kopie bemerkt");
        Assert.Equal(PrintJobState.Sending, (await bench.Server.Get<IPrintService>().GetAsync(bench.Server.System, running.Id)).State);
        original.Queues.OnSend = null;
        release.SetResult();
        await bench.UntilAsync(running.Id, PrintJobState.Sent);
        for (var i = 0; i < 3; i++) await bench.UntilAsync((await bench.PrintAsync(printer)).Id, PrintJobState.Sent);
        Assert.Equal(4, original.Queues.Sent.Count);
        Assert.Empty(copy.Queues.Sent);

        // Nach einem Neustart ist das Original sofort wieder dran, auch wenn die Kopie weiter anklopft.
        await original.StopAsync();
        await original.StartAsync();
        await bench.UntilAsync((await bench.PrintAsync(printer)).Id, PrintJobState.Sent);
        Assert.Equal(5, original.Queues.Sent.Count);
        Assert.Empty(copy.Queues.Sent);
    }

    /// <summary>Eine langsame Leitung braucht länger als die Frist ohne Fortschritt. Gewartet wird, geholt wird jedes Byte nur einmal.</summary>
    [Fact]
    public async Task A_slow_line_delivers_a_large_job_in_one_go()
    {
        await using var bench = await AgentBench.StartAsync(times: AgentBench.FastTimes with { Stalled = TimeSpan.FromSeconds(1.5) });
        var agent = await bench.AddComputerAsync();
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        var data = Large(400_000);
        agent.Wire.BytesPerSecond = 100_000;
        var large = await bench.PrintAsync(printer, data, "Groß");
        var small = await bench.PrintAsync(printer, name: "Klein");
        await bench.UntilAsync(large.Id, PrintJobState.Sent);
        await bench.UntilAsync(small.Id, PrintJobState.Sent);
        Assert.Equal(["Groß", "Klein"], agent.Queues.Sent.Select(s => s.Name));
        Assert.Equal(data, agent.Queues.Sent[0].Data);
        Assert.InRange(agent.Wire.DataBytes, data.Length, data.Length + 1000);
        Assert.Equal(["done", "done"], await bench.OrdersAsync()); // kein vergeblicher Versuch dazwischen
    }

    [DbTheory]
    public async Task A_broken_transfer_continues_where_it_stopped(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var agent = await bench.AddComputerAsync();
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        var data = Large(500_000);
        agent.Wire.BreakAfter = 60_000; // reißt neunmal ab, öfter als ohne Fortschritt erlaubt wäre
        var job = await bench.PrintAsync(printer, data);
        await bench.UntilAsync(job.Id, PrintJobState.Sent);
        Assert.Equal(data, Assert.Single(agent.Queues.Sent).Data);
        Assert.Equal(data.Length, agent.Wire.DataBytes);
    }

    [DbTheory]
    public async Task Data_that_never_arrives_holds_the_job_and_lets_the_others_pass(DatabaseKind kind)
    {
        await using var bench = await AgentBench.StartAsync(kind);
        var agent = await bench.AddComputerAsync(times: AgentRun.FastTimes with { Retry = TimeSpan.FromMilliseconds(10) });
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        var lost = true;
        agent.Wire.LoseRequest = path => lost && path.EndsWith("/data", StringComparison.Ordinal);
        var stuck = await bench.PrintAsync(printer, name: "Hängt");
        var held = await bench.UntilAsync(stuck.Id, PrintJobState.Held);
        Assert.Equal(PrintingErrors.DataStalled.Code, held.Error!.Code);
        Assert.Equal(("Lager Nord", "0"), (held.Error.Args!["computer"]?.ToString(), held.Error.Args["percent"]?.ToString()));
        lost = false;
        var next = await bench.PrintAsync(printer, name: "Danach");
        await bench.UntilAsync(next.Id, PrintJobState.Sent);

        // Freigegeben bekommt der Auftrag dieselbe Zahl von Versuchen wie zu Beginn.
        lost = true;
        await bench.Admin.PostAsync($"/print/jobs/{stuck.Id}/control", new { action = "release" }).Ok();
        await AgentBench.UntilAsync(async () => (await bench.OrdersAsync()).Count > 4, "neuer Versuch");
        lost = false;
        await bench.UntilAsync(stuck.Id, PrintJobState.Sent);
        Assert.Equal(["Danach", "Hängt"], agent.Queues.Sent.Select(s => s.Name));
    }

    [Fact]
    public async Task Cancelling_a_job_on_a_slow_line_frees_the_queue()
    {
        await using var bench = await AgentBench.StartAsync();
        var agent = await bench.AddComputerAsync();
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        agent.Wire.BytesPerSecond = 20_000;
        var large = await bench.PrintAsync(printer, Large(2_000_000), "Groß"); // hundert Sekunden
        var small = await bench.PrintAsync(printer, name: "Klein");
        await AgentBench.UntilAsync(() => Task.FromResult(agent.Wire.DataBytes > 0), "wird geholt");
        await bench.Admin.PostAsync($"/print/jobs/{large.Id}/control", new { action = "cancel" }).Ok();
        await bench.UntilAsync(small.Id, PrintJobState.Sent);
        Assert.Equal("Klein", Assert.Single(agent.Queues.Sent).Name);
        Assert.InRange(agent.Wire.DataBytes, 1, 400_000);
    }

    private static byte[] Large(int size)
    {
        var data = new byte[size];
        new Random(7).NextBytes(data);
        return data;
    }

    [Fact]
    public async Task Stopping_the_agent_lets_a_running_transfer_finish()
    {
        await using var bench = await AgentBench.StartAsync();
        var agent = await bench.AddComputerAsync();
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        agent.Queues.OnSend = _ => Task.Delay(700, CancellationToken.None);
        var job = await bench.PrintAsync(printer);
        await AgentBench.UntilAsync(() => Task.FromResult(agent.Queues.Sent.Count == 1), "Senden begonnen");
        await agent.StopAsync();
        await bench.UntilAsync(job.Id, PrintJobState.Sent);
        await bench.StateAsync(agent.Id, "disconnected"); // sofort, nicht erst nach der Wartezeit
    }

    [Fact]
    public async Task Broken_data_is_never_printed()
    {
        await using var bench = await AgentBench.StartAsync();
        var agent = await bench.AddComputerAsync();
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        var broken = 2;
        agent.Wire.Change = (path, bytes) => path.EndsWith("/data", StringComparison.Ordinal) && Interlocked.Decrement(ref broken) >= 0 ? bytes[..^1] : bytes;
        var data = "^XA^FDGanz^FS^XZ"u8.ToArray();
        var job = await bench.PrintAsync(printer, data);
        await bench.UntilAsync(job.Id, PrintJobState.Sent);
        Assert.Equal(data, Assert.Single(agent.Queues.Sent).Data);
    }

    [Fact]
    public async Task Only_what_the_local_administrator_allows_is_reachable()
    {
        await using var bench = await AgentBench.StartAsync();
        var queues = new FakeQueues().Add("Etiketten").Add("Chefbüro").Add("Als Datei", "PORTPROMPT:");
        var agent = await bench.AddComputerAsync(policy: new AgentPolicy { Blocked = ["Chef*"] }, queues: queues);
        var computer = await bench.ComputerAsync(agent.Id);
        Assert.Equal(["Etiketten"], computer["queues"]!.AsArray().Select(q => (string)q!["name"]!)); // andere Namen verlassen den Computer nicht
        Assert.Equal(2, (int)computer["hiddenQueues"]!);

        var device = bench.Device();
        var forbidden = new[] { await bench.AddPrinterAsync(agent, "Chefbüro", "A"), await bench.AddPrinterAsync(agent, "Als Datei", "B"), await bench.AddPrinterAsync(agent, device.Address, "C", "network") };
        foreach (var printer in forbidden)
        {
            var job = await bench.PrintAsync(printer);
            await AgentBench.UntilAsync(async () => (await bench.Server.Get<IPrintService>().GetAsync(bench.Server.System, job.Id)).Error?.Code == PrintingErrors.TargetNotAllowed.Code, "abgelehnt");
        }
        Assert.Empty(queues.Sent);
        Assert.Equal(0, device.MostConnections);

        // Eine Freigabe wirkt ohne Neustart.
        agent.Files.Save(Local);
        await bench.UntilAsync((await bench.PrintAsync(forbidden[2])).Id, PrintJobState.Printed);
        await AgentBench.UntilAsync(async () => (await bench.ComputerAsync(agent.Id))["networks"]!.AsArray().Count == 1, "neue Freigaben gemeldet");
    }

    [Fact]
    public async Task Print_data_goes_only_to_the_computer_of_the_printer()
    {
        await using var bench = await AgentBench.StartAsync();
        var agent = await bench.AddComputerAsync();
        var other = await bench.AddComputerAsync("Fremd", start: false);
        var printer = await bench.AddPrinterAsync(agent, "Etiketten");
        agent.Queues.OnSend = ct => Task.Delay(TimeSpan.FromSeconds(1), ct);
        await bench.PrintAsync(printer);
        string? order = null;
        await AgentBench.UntilAsync(async () => (order = await bench.Server.Db.ReadAsync(r => r.FirstAsync<string>("SELECT id FROM computer_orders"))) is not null, "Auftrag");
        var stranger = bench.Server.Anonymous();
        await stranger.GetAsync($"/agent/orders/{order}/data").Fails(ComputerErrors.KeyInvalid);
        stranger.Bearer = other.Key;
        await stranger.GetAsync($"/agent/orders/{order}/data").Fails(CommonErrors.NotFound);
        stranger.Bearer = agent.Key;
        await AgentBench.UntilAsync(async () => (await bench.OrdersAsync()).Single() == "handed", "übergeben");
        await stranger.GetAsync($"/agent/orders/{order}/data").Fails(CommonErrors.NotFound); // übergeben ist übergeben
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync("/computers")).Status); // der Schlüssel eines Computers ist kein API-Schlüssel
    }
}

internal static class SharedFiles
{
    extension(File)
    {
        /// <summary>Liest eine Datei, die ein anderer gerade schreibt.</summary>
        public static string ReadAllTextShared(string path)
        {
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return reader.ReadToEnd();
        }
    }
}
