// SPDX-License-Identifier: MIT
using Plakette.Core.Printing;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using IPrintService = Setzerei.Core.Printing.IPrintService;

namespace Setzerei.Tests.Printing;

/// <summary>Warteschlangen: Störungen, Ausfälle, Verbund, Umleitung, Eingriffe.</summary>
public sealed class QueueTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(15);

    [DbTheory]
    public async Task An_unreachable_printer_is_tried_again_until_it_answers(DatabaseKind kind)
    {
        // Windows meldet eine Ablehnung erst nach zwei Sekunden: Die Frist liegt deutlich darüber, damit jeder Versuch denselben Fehler ergibt.
        await using var print = await PrintServer.StartAsync(kind, PrintServer.FastTimes with { Connect = TimeSpan.FromSeconds(15) });
        print.Device.Mode = SimulatorMode.Refuse;
        var first = await print.PrintAsync("1");
        var second = await print.PrintAsync("2");
        var waiting = await print.UntilAsync(first.Id, PrintJobState.Waiting);
        Assert.Equal(PrintingErrors.Refused.Code, waiting.Error!.Code);
        for (var i = 0; i < 400 && (await print.Queues.GetAsync(print.System, first.Id)).Attempts < 2; i++) await Task.Delay(25);
        Assert.Equal(PrintJobState.Queued, (await print.Service.GetAsync(print.System, second.Id)).State); // überholt nicht
        Assert.Equal(["accepted", "postponed"], await print.HistoryAsync(first.Id)); // derselbe Fehler steht nur einmal da
        Assert.True((await print.Queues.GetAsync(print.System, first.Id)).Attempts > 1);
        Assert.Contains(print.Stubs.Printers.Reports, r => r is { Health: PrinterHealth.Offline, Reason: PrinterReasons.Refused });

        print.Device.Mode = SimulatorMode.Normal;
        await print.UntilAsync(second.Id, PrintJobState.Printed);
        Assert.Equal(2, print.Device.Jobs.Count);
        Assert.Contains(print.Stubs.Printers.Reports, r => r.Health == PrinterHealth.Ready);
        Assert.Null((await print.Service.GetAsync(print.System, first.Id)).Error);
    }

    [DbTheory]
    public async Task A_break_in_the_middle_is_never_repeated(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        print.Device.AbortAfterBytes = 40;
        print.Device.Mode = SimulatorMode.Abort;
        var job = await print.PrintAsync(quantity: 300);
        var unclear = await print.UntilAsync(job.Id, PrintJobState.Unclear);
        Assert.Contains(unclear.Error!.Code, new[] { PrintingErrors.Interrupted.Code, PrintingErrors.ResetAfterSend.Code });
        print.Device.Mode = SimulatorMode.Normal;
        var next = await print.PrintAsync("2");
        await print.UntilAsync(next.Id, PrintJobState.Printed);
        Assert.Equal(PrintJobState.Unclear, (await print.Service.GetAsync(print.System, job.Id)).State);
        Assert.Single(print.Device.Jobs, j => j.Complete && j.Text.Contains("^XA", StringComparison.Ordinal));

        await print.Service.ControlAsync(print.System, job.Id, PrintJobAction.Release).Throws(PrintingErrors.WrongState);
        var settled = await print.Service.ControlAsync(print.System, job.Id, PrintJobAction.ConfirmNotPrinted, "Rolle leer");
        Assert.Equal(PrintJobState.Failed, settled.State);
        Assert.Equal(PrintingErrors.ConfirmedNotPrinted.Code, settled.Error!.Code);
        Assert.NotNull(settled.ConfirmedBy);
    }

    [DbTheory]
    public async Task A_restart_in_the_middle_leaves_an_unclear_job_and_prints_the_rest(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var broken = await print.PrintAsync("1");
        var rest = await print.PrintAsync("2");
        await print.Server.StopAsync();
        // Stand, wie ihn ein Absturz hinterlässt: Auftrag auf „sending“, Alleinrecht noch vergeben.
        // Der Drucker ist währenddessen angehalten; fehlte er, legte der Sender auch den zweiten Auftrag beiseite.
        await print.Server.RestartAsync(services: PrintServer.Register(print.Stubs, print.Times with { Poll = TimeSpan.FromMinutes(1) }));
        await print.Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE print_jobs SET state = 'sending', fence = 77, node = 'weg' WHERE id = @Id", new { broken.Id }));
        await print.Server.StopAsync();
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = false });
        await print.Server.RestartAsync(services: PrintServer.Register(print.Stubs, print.Times));
        var unclear = await print.UntilAsync(broken.Id, PrintJobState.Unclear);
        Assert.Equal(PrintingErrors.SenderLost.Code, unclear.Error!.Code);
        await print.UntilAsync(rest.Id, PrintJobState.Printed);
        Assert.Single(print.Device.Jobs);
    }

    [Fact]
    public async Task Stopping_the_server_lets_a_running_transfer_finish()
    {
        await using var print = await PrintServer.StartAsync();
        print.Device.ReadDelay = TimeSpan.FromMilliseconds(30);
        var job = await print.PrintAsync(quantity: 2);
        await print.UntilAsync(job.Id, PrintJobState.Sending, PrintJobState.Sent, PrintJobState.Printed);
        await print.Server.RestartAsync(services: PrintServer.Register(print.Stubs, print.Times));
        await print.UntilAsync(job.Id, PrintJobState.Sent, PrintJobState.Printed);
        Assert.Single(print.Device.Jobs);
    }

    [DbTheory]
    public async Task Two_nodes_print_every_job_exactly_once_and_in_order(DatabaseKind kind)
    {
        if (kind != DatabaseKind.PostgreSql) return; // SQLite hat nur einen Knoten
        await using var print = await PrintServer.StartAsync(kind);
        await using var second = await print.Server.StartNodeAsync(PrintServer.Register(print.Stubs, print.Times));
        var ids = new List<string>();
        for (var i = 1; i <= 40; i++)
        {
            var service = i % 2 == 0 ? print.Service : second.Get<IPrintService>();
            ids.Add((await service.SubmitAsync(second.System, print.Request(i.ToString()))).Id);
        }
        foreach (var id in ids) await print.UntilAsync(id, PrintJobState.Printed, PrintJobState.Sent);
        Assert.Equal(40, print.Device.Jobs.Count);
        Assert.Equal(1, print.Device.MostConnections);
    }

    [DbTheory]
    public async Task Another_node_takes_over_when_one_goes_away(DatabaseKind kind)
    {
        if (kind != DatabaseKind.PostgreSql) return;
        await using var print = await PrintServer.StartAsync(kind);
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var second = await print.Server.StartNodeAsync(PrintServer.Register(print.Stubs, print.Times));
        var job = await second.Get<IPrintService>().SubmitAsync(second.System, print.Request());
        await second.DisposeAsync();
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = false });
        await print.UntilAsync(job.Id, PrintJobState.Printed);
    }

    [DbTheory]
    public async Task A_sender_that_lost_its_lease_writes_nothing_more(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        print.Device.Mode = SimulatorMode.Hang;
        var job = await print.PrintAsync(quantity: 5);
        await print.UntilAsync(job.Id, PrintJobState.Sending);
        // Ein anderer Knoten hat übernommen: neue Nummer des Alleinrechts.
        await print.Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE leases SET fence = fence + 1, owner = 'anderer' WHERE name = @name", new { name = PrinterLease.NameOf(print.Printer.Id) }));
        print.Device.Mode = SimulatorMode.Normal;
        await Task.Delay(2500);
        var state = (await print.Service.GetAsync(print.System, job.Id)).State;
        Assert.Contains(state, new[] { PrintJobState.Sending, PrintJobState.Unclear });
        Assert.True(print.Device.Jobs.Count <= 1);
    }

    [Fact]
    public async Task A_group_moves_on_to_the_next_printer()
    {
        await using var print = await PrintServer.StartAsync();
        var (backup, device) = print.AddPrinter("Versand 2");
        var group = print.Stubs.Printers.AddGroup("Versand", PrinterGroupMode.Failover, print.Printer, backup);
        print.Device.Mode = SimulatorMode.Refuse;
        var job = await print.PrintAsync(printer: group.Id);
        var done = await print.UntilAsync(job.Id, PrintJobState.Printed);
        Assert.Equal(backup.Id, done.Printer.Id);
        Assert.Single(device.Jobs);
        Assert.Equal(["accepted", "switched", "sending", "sent", "printed"], await print.HistoryAsync(job.Id));
        Assert.Equal(group.Id, (await print.Queues.GetAsync(print.System, job.Id)).RequestedPrinter.Id);
    }

    [Fact]
    public async Task A_group_shares_its_jobs()
    {
        await using var print = await PrintServer.StartAsync();
        var (other, device) = print.AddPrinter("Versand 2");
        var group = print.Stubs.Printers.AddGroup("Versand", PrinterGroupMode.RoundRobin, print.Printer, other);
        foreach (var job in await Task.WhenAll(Enumerable.Range(1, 10).Select(i => print.PrintAsync(i.ToString(), printer: group.Id)))) await print.UntilAsync(job.Id, PrintJobState.Printed);
        Assert.Equal(5, print.Device.Jobs.Count);
        Assert.Equal(5, device.Jobs.Count);
    }

    [Fact]
    public async Task A_redirect_applies_to_new_and_to_waiting_jobs()
    {
        await using var print = await PrintServer.StartAsync();
        var (other, device) = print.AddPrinter("Ersatz");
        var (fine, _) = print.AddPrinter("Fein", dpi: 300);
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var waiting = await print.PrintAsync("1");
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = false, RedirectToId = other.Id });
        var fresh = await print.PrintAsync("2");
        Assert.Equal(other.Id, fresh.Printer.Id);
        Assert.Equal(other.Id, (await print.UntilAsync(waiting.Id, PrintJobState.Printed)).Printer.Id);
        await print.UntilAsync(fresh.Id, PrintJobState.Printed);
        Assert.Equal(2, device.Jobs.Count);
        Assert.Empty(print.Device.Jobs);

        // Andere Auflösung: Die fertigen Druckdaten passen nicht, also anhalten statt falsch drucken.
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true, RedirectToId = null });
        var stuck = await print.PrintAsync("3");
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = false, RedirectToId = fine.Id });
        var held = await print.UntilAsync(stuck.Id, PrintJobState.Held);
        Assert.Equal(PrintingErrors.RedirectIncompatible.Code, held.Error!.Code);
    }

    [Fact]
    public async Task A_faulty_printer_gets_nothing_until_it_is_ready()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Printers.SetStatus(print.Printer.Id, PrinterHealth.Error, "printers.reason.paperOut");
        var job = await print.PrintAsync();
        var waiting = await print.UntilAsync(job.Id, PrintJobState.Waiting);
        Assert.Equal(PrintingErrors.NotReady.Code, waiting.Error!.Code);
        Assert.Empty(print.Device.Jobs);
        print.Stubs.Printers.SetStatus(print.Printer.Id, PrinterHealth.Ready);
        await print.UntilAsync(job.Id, PrintJobState.Printed);
    }

    /// <summary>
    /// Ein Abbruch mitten in den Daten verlangt, den Puffer des Druckers zu leeren. Was darin noch wartete, ist verloren: Es darf danach nicht
    /// als gedruckt gelten, nur weil der Puffer leer ist.
    /// </summary>
    [DbTheory]
    public async Task Clearing_the_buffer_makes_waiting_jobs_unclear(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind, PrintServer.FastTimes with { Progress = TimeSpan.FromMilliseconds(400) });
        var printed = await print.PrintAsync("0");
        await print.UntilAsync(printed.Id, PrintJobState.Printed);
        print.Device.PaperOut = true;
        var (first, second) = (await print.PrintAsync("1"), await print.PrintAsync("2"));
        await print.UntilAsync(first.Id, PrintJobState.Sent);
        await print.UntilAsync(second.Id, PrintJobState.Sent);
        Assert.Equal(2, print.Device.Buffered);

        print.Device.AbortAfterBytes = 1000;
        print.Device.Mode = SimulatorMode.Stall;
        var broken = await print.Service.SubmitRawAsync(print.System, Large(print));
        Assert.Equal(PrintingErrors.Interrupted.Code, (await print.UntilAsync(broken.Id, PrintJobState.Unclear)).Error!.Code);
        foreach (var lost in new[] { first, second }) Assert.Equal(PrintingErrors.BufferCleared.Code, (await print.UntilAsync(lost.Id, PrintJobState.Unclear)).Error!.Code);
        for (var i = 0; i < 100 && print.Device.Buffered > 0; i++) await Task.Delay(25);
        Assert.Equal(0, print.Device.Buffered);

        // Wieder in Ordnung: Der nächste Auftrag kommt allein und vollständig heraus, die verlorenen bleiben offen.
        print.Device.Mode = SimulatorMode.Normal;
        print.Device.PaperOut = false;
        var next = await print.PrintAsync("3");
        await print.UntilAsync(next.Id, PrintJobState.Printed);
        Assert.Equal(2, print.Device.Printed.Count);
        Assert.All(print.Device.Printed, f => Assert.Equal(1, f.Split("^XA").Length - 1));
        foreach (var lost in new[] { first, second, broken }) Assert.Equal(PrintJobState.Unclear, (await print.Service.GetAsync(print.System, lost.Id)).State);
        Assert.Equal(PrintJobState.Printed, (await print.Service.GetAsync(print.System, printed.Id)).State);
        Assert.Equal(PrintJobState.Printed, (await print.Service.ControlAsync(print.System, first.Id, PrintJobAction.ConfirmPrinted)).State);
    }

    /// <summary>
    /// Der Drucker bleibt stehen und liest später weiter. Was der Server noch im Sendepuffer hatte, darf ihn dann nicht mehr erreichen – sonst
    /// käme es hinter dem Leeren an und verschmölze mit dem nächsten Auftrag.
    /// </summary>
    [Fact]
    public async Task Leftovers_of_a_broken_transfer_never_reach_the_printer()
    {
        await using var print = await PrintServer.StartAsync(times: PrintServer.FastTimes with { Progress = TimeSpan.FromMilliseconds(400) });
        print.Device.AbortAfterBytes = 1000;
        print.Device.Mode = SimulatorMode.Stall;
        var broken = await print.Service.SubmitRawAsync(print.System, Large(print));
        await print.UntilAsync(broken.Id, PrintJobState.Unclear);
        print.Device.Mode = SimulatorMode.Normal; // liest jetzt, was noch da ist: unter Windows nichts, unter Linux den Empfangspuffer
        for (var i = 0; i < 200 && print.Device.OpenConnections > 0; i++) await Task.Delay(25);
        Assert.Equal(0, print.Device.OpenConnections);
        var next = await print.PrintAsync("9");
        await print.UntilAsync(next.Id, PrintJobState.Printed);
        var format = Assert.Single(print.Device.Printed);
        Assert.DoesNotContain("XXXX", format);
        Assert.Contains(print.Device.Jobs, j => j is { Complete: false, Data.Length: >= 1000 and < 20_000_000 });
    }

    /// <summary>Nach einem Ausfall des Servers entscheidet der Drucker, ob er mitten in einem Format steht; ein vollständiger Auftrag druckt weiter.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task After_a_crash_only_a_half_format_is_discarded(bool half)
    {
        await using var print = await PrintServer.StartAsync();
        print.Device.PaperOut = true;
        var earlier = await print.PrintAsync("1");
        await print.UntilAsync(earlier.Id, PrintJobState.Sent);
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var broken = await print.PrintAsync("2");
        await print.Server.StopAsync();
        using (var client = new System.Net.Sockets.TcpClient())
        {
            await client.ConnectAsync("127.0.0.1", print.Device.Port);
            await client.GetStream().WriteAsync(half ? "^XA^FO10,10^FDhalb"u8.ToArray() : "^XA^FDganz^FS^XZ"u8.ToArray());
        }
        await print.Server.RestartAsync(services: PrintServer.Register(new PrintingStubs(), print.Times with { Poll = TimeSpan.FromMinutes(1) }));
        await Task.Delay(1000); // bis der Sender, der ohne Drucker nichts bestätigen kann, sein Alleinrecht abgegeben hat
        await print.Server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE print_jobs SET state = 'sending', fence = 77, node = 'weg' WHERE id = @Id", new { broken.Id });
            await tx.ExecuteAsync("UPDATE print_jobs SET confirm_at = 1 WHERE id = @Id", new { earlier.Id }); // der Ersatz ohne Drucker hat aufgehört zu fragen
        });
        await print.Server.RestartAsync(services: PrintServer.Register(print.Stubs, print.Times));
        await print.UntilAsync(broken.Id, PrintJobState.Unclear);
        // Erst steht „unklar“ fest, dann geht der Löschbefehl hinaus; bis er ankommt, liegt der frühere Auftrag noch im Gerät.
        for (var i = 0; half && print.Device.Buffered > 0 && i < 100; i++) await Task.Delay(50);
        print.Device.PaperOut = false;
        if (half)
        {
            Assert.Equal(PrintingErrors.BufferCleared.Code, (await print.UntilAsync(earlier.Id, PrintJobState.Unclear)).Error!.Code);
            Assert.Empty(print.Device.Printed);
        }
        else
        {
            await print.UntilAsync(earlier.Id, PrintJobState.Printed);
            Assert.Equal(2, print.Device.Printed.Count);
        }
    }

    /// <summary>Aus- und Eingeschaltet oder ausgetauscht: Der Puffer ist leer, gedruckt ist trotzdem nichts.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_the_device_that_got_a_job_can_confirm_it(bool replaced)
    {
        await using var print = await PrintServer.StartAsync();
        print.Device.PaperOut = true;
        var job = await print.PrintAsync();
        await print.UntilAsync(job.Id, PrintJobState.Sent);
        if (replaced)
        {
            var (_, spare) = print.AddPrinter("Ersatzgerät");
            print.Stubs.Printers.Change(print.Printer.Id, p => p with { Address = spare.Address });
        }
        else
        {
            print.Stubs.Printers.SetStatus(print.Printer.Id, PrinterHealth.Offline, PrinterReasons.NoAnswer);
            print.Device.PowerCycle();
            print.Device.PaperOut = false;
            print.Stubs.Printers.SetStatus(print.Printer.Id, PrinterHealth.Ready);
        }
        for (var i = 0; i < 400 && (await print.HistoryAsync(job.Id))[^1] != "unconfirmed"; i++) await Task.Delay(25);
        Assert.Equal(["accepted", "sending", "sent", "unconfirmed"], await print.HistoryAsync(job.Id));
        Assert.Equal(PrintJobState.Sent, (await print.Service.GetAsync(print.System, job.Id)).State);
        // Was danach kommt, wird wieder bestätigt.
        await print.UntilAsync((await print.PrintAsync("2")).Id, PrintJobState.Printed);
    }

    [DbTheory]
    public async Task A_pool_takes_jobs_from_a_member_that_may_not_print(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        var (other, device) = print.AddPrinter("Versand 2");
        var group = print.Stubs.Printers.AddGroup("Versand", PrinterGroupMode.Failover, print.Printer, other);
        // Beide angehalten: Die Aufträge warten beim ersten.
        foreach (var id in new[] { print.Printer.Id, other.Id }) print.Stubs.Printers.Change(id, p => p with { Held = true });
        var alone = await print.PrintAsync("1");
        var pooled = new List<PrintJobInfo> { await print.PrintAsync("2", printer: group.Id), await print.PrintAsync("3", printer: group.Id) };
        Assert.All(pooled, j => Assert.Equal(print.Printer.Id, j.Printer.Id));
        await Task.Delay(600);
        Assert.Empty(device.Jobs);

        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = false, Enabled = false });
        print.Stubs.Printers.Change(other.Id, p => p with { Held = false });
        foreach (var job in pooled) Assert.Equal(other.Id, (await print.UntilAsync(job.Id, PrintJobState.Printed)).Printer.Id);
        Assert.Equal(["accepted", "switched", "sending", "sent", "printed"], await print.HistoryAsync(pooled[0].Id));
        Assert.Equal(PrintJobState.Queued, (await print.Service.GetAsync(print.System, alone.Id)).State); // nur für dieses Gerät bestimmt
        Assert.Empty(print.Device.Jobs);

        // Angehalten statt stillgelegt: ebenso.
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Enabled = true });
        await print.UntilAsync(alone.Id, PrintJobState.Printed);
        print.Stubs.Printers.Change(other.Id, p => p with { Held = true });
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var third = await print.PrintAsync("4", printer: group.Id);
        print.Stubs.Printers.Change(other.Id, p => p with { Held = false });
        Assert.Equal(other.Id, (await print.UntilAsync(third.Id, PrintJobState.Printed)).Printer.Id);
    }

    /// <summary>Wer wartet, erfährt warum: angehalten (von wem, wieso), stillgelegt, hinter einem Auftrag, der nicht hinauskommt, oder einfach in der Reihe.</summary>
    [DbTheory]
    public async Task Waiting_jobs_say_what_holds_them_up(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        var anna = new PrincipalRef("anna", "Anna Admin", ActorKind.User);
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true, ControlReason = "Bandwechsel", ControlledBy = anna, ControlledAt = DateTimeOffset.UtcNow });
        var (first, second) = (await print.PrintAsync("1"), await print.PrintAsync("2"));
        var wait = await WaitAsync(first);
        Assert.Equal((WaitReason.Held, "Bandwechsel", "Anna Admin"), (wait!.Reason, wait.Comment, wait.By?.Name));
        Assert.All((await print.Queues.ListAsync(print.System, new ListQuery())).Items, i => Assert.Equal(WaitReason.Held, i.Wait!.Reason));

        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Enabled = false });
        Assert.Equal(new PrintJobWait(WaitReason.Disabled), await WaitAsync(first));

        // Der vorderste scheitert immer wieder; dahinter steht, woran es liegt.
        print.Device.Mode = SimulatorMode.Refuse;
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Enabled = true, Held = false, ControlReason = null, ControlledBy = null, ControlledAt = null });
        await print.UntilAsync(first.Id, PrintJobState.Waiting);
        Assert.Null(await WaitAsync(first));
        wait = await WaitAsync(second);
        Assert.Equal((WaitReason.Blocked, 1), (wait!.Reason, wait.Before));
        Assert.NotNull(wait.Error);
        print.Device.Mode = SimulatorMode.Normal;
        await print.UntilAsync(second.Id, PrintJobState.Printed);
        Assert.Null(await WaitAsync(second));

        async Task<PrintJobWait?> WaitAsync(PrintJobInfo job) => (await print.Queues.GetAsync(print.System, job.Id)).Item.Wait;
    }

    /// <summary>Der Sender steht schon an der Verbindung an, wenn jemand die Warteschlange anhält oder das Gerät austauscht: Dann geht nichts mehr hinaus.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Holding_a_queue_also_stops_a_job_that_waits_for_the_connection(bool held)
    {
        await using var print = await PrintServer.StartAsync();
        var (_, spare) = print.AddPrinter("Ersatzgerät");
        PrintJobInfo job;
        using (await print.Stubs.Printers.OccupyAsync(print.Printer.Id))
        {
            job = await print.PrintAsync();
            await Task.Delay(500);
            print.Stubs.Printers.Change(print.Printer.Id, p => held ? p with { Held = true } : p with { Address = spare.Address });
        }
        await Task.Delay(700);
        Assert.DoesNotContain(print.Device.Jobs, j => j.Data.Length > 0);
        if (held)
        {
            Assert.Equal((PrintJobState.Queued, 0), ((await print.Service.GetAsync(print.System, job.Id)).State, (await print.Queues.GetAsync(print.System, job.Id)).Attempts));
            print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = false });
        }
        await print.UntilAsync(job.Id, PrintJobState.Printed);
        Assert.Single((held ? print.Device : spare).Jobs);
    }

    /// <summary>Ein großer Auftrag, der in keinen Puffer des Betriebssystems passt.</summary>
    private static RawPrintRequest Large(PrintServer print) =>
        new() { Printer = print.Printer.Id, Data = System.Text.Encoding.ASCII.GetBytes("^XA^FD" + new string('X', 20_000_000) + "^FS^XZ"), Source = PrintSource.Api };

    [Fact]
    public async Task Withdrawn_or_deleted_templates_stop_waiting_jobs()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var withdrawn = await print.PrintAsync();
        var draft = print.Stubs.Library.Add("Test/Entwurf", StubTemplates.Simple(), published: false);
        var gone = print.Stubs.Library.Add("Test/Weg", StubTemplates.Simple());
        var fromDraft = await print.Service.SubmitAsync(print.System, print.Request() with { Template = draft.File.Id });
        var fromGone = await print.Service.SubmitAsync(print.System, print.Request() with { Template = gone.File.Id });
        print.Stubs.Gate.WithdrawnRevisions[print.Template.RevisionId] = true;
        print.Stubs.Gate.WithdrawnRevisions[draft.RevisionId] = true;
        print.Stubs.Library.Remove(gone.File.Id);
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = false });

        Assert.Equal(StubGate.Withdrawn.Code, (await print.UntilAsync(withdrawn.Id, PrintJobState.Held)).Error!.Code);
        Assert.Equal(PrintingErrors.TemplateGone.Code, (await print.UntilAsync(fromGone.Id, PrintJobState.Held)).Error!.Code);
        await print.UntilAsync(fromDraft.Id, PrintJobState.Printed); // schon als Entwurf angenommen
        Assert.Single(print.Device.Jobs);
    }

    [Fact]
    public async Task Jobs_of_a_deleted_printer_wait_for_another_one()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var job = await print.PrintAsync();
        var (other, device) = print.AddPrinter("Neu");
        print.Stubs.Printers.Remove(print.Printer.Id);
        Assert.Equal(PrintingErrors.PrinterGone.Code, (await print.UntilAsync(job.Id, PrintJobState.Held)).Error!.Code);
        await print.Queues.MoveAsync(print.System, job.Id, other.Name);
        await print.Service.ControlAsync(print.System, job.Id, PrintJobAction.Release);
        await print.UntilAsync(job.Id, PrintJobState.Printed);
        Assert.Single(device.Jobs);
    }

    [DbTheory]
    public async Task Jobs_can_be_held_released_moved_and_canceled(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        var (other, device) = print.AddPrinter("Ersatz");
        var (fine, _) = print.AddPrinter("Fein", dpi: 300);
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var one = await print.PrintAsync("1");
        var two = await print.PrintAsync("2");
        Assert.Equal(PrintJobState.Held, (await print.Service.ControlAsync(print.System, one.Id, PrintJobAction.Hold, "bitte warten")).State);
        await print.Service.ControlAsync(print.System, one.Id, PrintJobAction.Hold).Throws(PrintingErrors.WrongState);
        Assert.Equal(PrintJobState.Canceled, (await print.Service.ControlAsync(print.System, two.Id, PrintJobAction.Cancel)).State);
        await print.Queues.MoveAsync(print.System, one.Id, fine.Id).Throws(PrintingErrors.Incompatible);
        Assert.Equal(other.Id, (await print.Queues.MoveAsync(print.System, one.Id, other.Id)).Printer.Id);
        Assert.Empty(device.Jobs);
        await print.Service.ControlAsync(print.System, one.Id, PrintJobAction.Release);
        await print.UntilAsync(one.Id, PrintJobState.Printed);
        Assert.Single(device.Jobs);
        Assert.Equal(["accepted", "hold", "moved", "release", "sending", "sent", "printed"], await print.HistoryAsync(one.Id));
        await print.Service.ControlAsync(print.System, one.Id, PrintJobAction.Cancel).Throws(PrintingErrors.WrongState);
    }

    [Fact]
    public async Task The_order_of_a_queue_can_be_changed()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var jobs = new List<PrintJobInfo>();
        for (var i = 1; i <= 4; i++) jobs.Add(await print.PrintAsync(i.ToString()));
        await print.Queues.OrderAsync(print.System, jobs[3].Id, QueueMove.First);
        await print.Queues.OrderAsync(print.System, jobs[0].Id, QueueMove.Down);
        await print.Queues.OrderAsync(print.System, jobs[1].Id, QueueMove.Last);
        await print.Queues.OrderAsync(print.System, jobs[3].Id, QueueMove.Up); // schon vorn
        var list = await print.Queues.ListAsync(print.System, new ListQuery { Sort = "order", Filters = [new ListFilter("open", "true")] });
        Assert.Equal([jobs[3].Id, jobs[0].Id, jobs[2].Id, jobs[1].Id], list.Items.Select(j => j.Job.Id));
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = false });
        var received = await print.Device.WaitForJobsAsync(4, Soon);
        Assert.Equal(["4", "1", "3", "2"], received.Select(j => System.Text.RegularExpressions.Regex.Match(j.Text, @"Artikel (\d)").Groups[1].Value));
    }

    [DbTheory]
    public async Task A_queue_can_be_held_and_cleared(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        await print.Queues.SetHeldAsync(print.System, print.Printer.Id, true);
        for (var i = 1; i <= 5; i++) await print.PrintAsync(i.ToString());
        var queue = Assert.Single(await print.Queues.QueuesAsync(print.System));
        Assert.True(queue is { Held: true, Waiting: 5, Sending: false, CanJobs: true, CanControl: true });
        Assert.NotNull(queue.OldestAt);
        Assert.Equal(5, await print.Queues.ClearAsync(print.System, print.Printer.Id));
        Assert.Equal(0, Assert.Single(await print.Queues.QueuesAsync(print.System)).Waiting);
        await print.Queues.SetHeldAsync(print.System, print.Printer.Id, false);
        await print.UntilAsync((await print.PrintAsync("9")).Id, PrintJobState.Printed);
        Assert.Single(print.Device.Jobs);
    }

    [Fact]
    public async Task Own_jobs_can_be_controlled_others_only_with_the_right()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var lena = await PrintServiceTests.RoleAccessAsync(print, "lena", BuiltInRoles.Operator);
        var viktor = await PrintServiceTests.RoleAccessAsync(print, "viktor", BuiltInRoles.Viewer);
        var own = await print.Service.SubmitAsync(lena, print.Request());
        var foreign = await print.PrintAsync();
        await print.Service.ControlAsync(lena, own.Id, PrintJobAction.Hold);
        if (lena.HasPrinterGroup(null, PrinterRight.Jobs)) await print.Service.ControlAsync(lena, foreign.Id, PrintJobAction.Hold);
        else await Assert.ThrowsAsync<ApiException>(() => print.Service.ControlAsync(lena, foreign.Id, PrintJobAction.Hold));
        var seen = viktor.Has(Permissions.HistoryViewAll);
        await print.Service.ControlAsync(viktor, own.Id, PrintJobAction.Cancel).Throws(seen ? CommonErrors.Forbidden : CommonErrors.NotFound);
    }

    [Fact]
    public async Task A_printer_without_answer_leaves_jobs_at_sent()
    {
        await using var print = await PrintServer.StartAsync(times: PrintServer.FastTimes with { StatusAnswer = TimeSpan.FromMilliseconds(500) });
        print.Device.AnswersStatus = false;
        var job = await print.PrintAsync();
        await print.UntilAsync(job.Id, PrintJobState.Sent);
        // Er fragt einmal, bekommt keine Antwort und fragt nicht wieder.
        await Automation.AutomationServer.UntilAsync(async () => await print.Server.Db.ReadAsync(r => r.ScalarAsync<long?>("SELECT confirm_at FROM print_jobs WHERE id = @Id", new { job.Id })) is null, "keine Nachfrage mehr");
        await Task.Delay(500);
        Assert.Equal(PrintJobState.Sent, (await print.Service.GetAsync(print.System, job.Id)).State);
        Assert.Null(await print.Server.Db.ReadAsync(r => r.ScalarAsync<long?>("SELECT confirm_at FROM print_jobs WHERE id = @Id", new { job.Id })));
        var connections = print.Device.MostConnections;
        Assert.Equal(1, connections);
    }

    [Fact]
    public async Task A_printer_that_runs_out_of_paper_confirms_later()
    {
        await using var print = await PrintServer.StartAsync();
        print.Device.PaperOut = true;
        var job = await print.PrintAsync();
        await print.UntilAsync(job.Id, PrintJobState.Sent);
        await Task.Delay(500);
        Assert.Equal(PrintJobState.Sent, (await print.Service.GetAsync(print.System, job.Id)).State);
        print.Device.PaperOut = false;
        await print.UntilAsync(job.Id, PrintJobState.Printed);
    }

    [Fact]
    public async Task The_status_query_and_the_sender_never_connect_at_the_same_time()
    {
        await using var print = await PrintServer.StartAsync();
        PrintJobInfo job;
        using (await print.Stubs.Printers.OccupyAsync(print.Printer.Id))
        {
            job = await print.PrintAsync();
            await Task.Delay(600);
            Assert.Empty(print.Device.Jobs);
        }
        await print.UntilAsync(job.Id, PrintJobState.Printed);
    }

    [Theory]
    [InlineData(PrintJobState.Queued, PrintJobState.Sending, true)]
    [InlineData(PrintJobState.Held, PrintJobState.Sending, false)]
    [InlineData(PrintJobState.Sending, PrintJobState.Queued, false)]
    [InlineData(PrintJobState.Sending, PrintJobState.Canceled, false)]
    [InlineData(PrintJobState.Unclear, PrintJobState.Queued, false)]
    [InlineData(PrintJobState.Sent, PrintJobState.Printed, true)]
    [InlineData(PrintJobState.Sent, PrintJobState.Unclear, true)]
    [InlineData(PrintJobState.Printed, PrintJobState.Unclear, false)]
    [InlineData(PrintJobState.Failed, PrintJobState.Queued, false)]
    public void Only_known_changes_of_state_are_possible(PrintJobState from, PrintJobState to, bool allowed) => Assert.Equal(allowed, PrintJobStates.Allows(from, to));
}
