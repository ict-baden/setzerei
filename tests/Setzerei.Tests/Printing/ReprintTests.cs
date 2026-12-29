// SPDX-License-Identifier: MIT
using System.Text;
using Plakette.Core.Data;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.Printing;

/// <summary>Nachdruck, Aufbewahrung, Wiederherstellung.</summary>
public sealed class ReprintTests
{
    [DbTheory]
    public async Task A_reprint_is_byte_identical(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        var job = await print.PrintAsync(quantity: 2);
        await print.UntilAsync(job.Id, PrintJobState.Printed);
        // Eine neue Fassung der Vorlage ändert daran nichts.
        var again = await print.Service.ReprintAsync(print.System, job.Id, new ReprintRequest { Reason = "Etikett beschädigt", IdempotencyKey = "n1" });
        Assert.True((await print.Service.ReprintAsync(print.System, job.Id, new ReprintRequest { Reason = "Etikett beschädigt", IdempotencyKey = "n1" })).Repeated);
        await print.UntilAsync(again.Id, PrintJobState.Printed);
        Assert.Equal(2, print.Device.Jobs.Count);
        Assert.Equal(print.Device.Jobs[0].Data, print.Device.Jobs[1].Data);
        Assert.Equal((job.Id, PrintSource.Reprint), (again.ReprintOf, again.Source));
        var original = await print.Queues.GetAsync(print.System, job.Id);
        Assert.Equal(again.Id, Assert.Single(original.Reprints).Id);
        Assert.Equal("Etikett beschädigt", Assert.Single(original.Events, e => e.Action == "reprinted").Comment);
        Assert.Equal("Etikett beschädigt", (await print.Queues.GetAsync(print.System, again.Id)).Reason);
    }

    [Fact]
    public async Task Single_labels_and_other_copies_come_from_the_stored_data()
    {
        await using var print = await PrintServer.StartAsync();
        var template = print.Stubs.Library.Add("Test/Zähler", StubTemplates.Counter());
        var job = await print.Service.SubmitAsync(print.System, new PrintRequest { Template = template.File.Id, Printer = print.Printer.Id, Quantity = 5, Source = PrintSource.Web });
        await print.UntilAsync(job.Id, PrintJobState.Printed);
        print.Device.Clear();
        var part = await print.Service.ReprintAsync(print.System, job.Id, new ReprintRequest { Labels = [4, 2], Copies = 3 });
        Assert.Equal(6, part.Labels);
        await print.UntilAsync(part.Id, PrintJobState.Printed);
        var received = Assert.Single(print.Device.Jobs);
        Assert.Contains("Nr 0002", received.Text);
        Assert.Contains("Nr 0004", received.Text);
        Assert.DoesNotContain("Nr 0003", received.Text);
        Assert.Equal(6, received.Labels);
        await print.Service.ReprintAsync(print.System, job.Id, new ReprintRequest { Labels = [6] }).Throws(CommonErrors.Invalid);
    }

    [Fact]
    public async Task A_regenerated_reprint_uses_the_values_and_new_numbers()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Variables.AddCounter("Seriennummer", 100);
        var template = print.Stubs.Library.Add("Produktion/Schild", StubTemplates.Serial());
        var job = await print.Service.SubmitAsync(print.System, new PrintRequest
        {
            Template = template.File.Id, Printer = print.Printer.Id, Quantity = 2, Source = PrintSource.Web, Values = new Dictionary<string, string> { ["Typ"] = "PX-800" },
        });
        await print.UntilAsync(job.Id, PrintJobState.Printed);
        var (fine, _) = print.AddPrinter("Fein", dpi: 300);
        await print.Service.ReprintAsync(print.System, job.Id, new ReprintRequest { Printer = fine.Id }).Throws(PrintingErrors.Incompatible);
        var again = await print.Service.ReprintAsync(print.System, job.Id, new ReprintRequest { Printer = fine.Id, Regenerate = true });
        var text = Encoding.UTF8.GetString(await print.DataAsync(again.Id));
        Assert.Contains("PX-800", text);
        Assert.Contains("S/N 102", text);
        Assert.Contains("S/N 103", text);
    }

    /// <summary>„Neu erzeugen“ zählt weiter, auch wenn beim ersten Mal jemand die Nummer eingegeben hat; danach ist keine Nummer doppelt.</summary>
    [DbTheory]
    public async Task A_regenerated_reprint_does_not_set_a_counter_back(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        var template = print.Stubs.Library.Add("Test/Serie", StubTemplates.Document(50, 25,
            [new CounterVariable { Name = "Serie", Start = 1, PromptForStart = true, RememberLastValue = true }, new CounterVariable { Name = "Platz", Start = 1, PromptForStart = true }],
            new TextItem { X = 2, Y = 2, Content = "S{Serie}-P{Platz}" }));
        foreach (var asText in new[] { true, false })
        {
            var from = asText ? 100 : 200;
            var first = await PrintAsync(2, from, asText);
            Assert.Equal([$"S{from}-P7", $"S{from + 1}-P8"], await NumbersAsync(first));
            Assert.Equal([$"S{from + 2}-P1"], await NumbersAsync(await PrintAsync(1)));
            await print.UntilAsync(first.Id, PrintJobState.Printed);
            var again = await print.Service.ReprintAsync(print.System, first.Id, new ReprintRequest { Regenerate = true });
            Assert.Equal([$"S{from + 3}-P7", $"S{from + 4}-P8"], await NumbersAsync(again));
            Assert.Equal([$"S{from + 5}-P1"], await NumbersAsync(await PrintAsync(1)));
        }

        Task<PrintJobInfo> PrintAsync(int quantity, int? start = null, bool asText = false) => print.Service.SubmitAsync(print.System, new PrintRequest
        {
            Template = template.File.Id, Printer = print.Printer.Id, Quantity = quantity, Source = PrintSource.Api,
            Values = start is null || !asText ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Serie"] = $"{start}", ["Platz"] = "7" },
            CounterStarts = start is null || asText ? new Dictionary<string, long>() : new Dictionary<string, long> { ["serie"] = start.Value, ["Platz"] = 7 },
        });

        async Task<List<string>> NumbersAsync(PrintJobInfo job) => [.. System.Text.RegularExpressions.Regex.Matches(Encoding.UTF8.GetString(await print.DataAsync(job.Id)), @"S\d+-P\d+").Select(m => m.Value)];
    }

    [Fact]
    public async Task A_regenerated_reprint_keeps_the_number_of_labels_with_records()
    {
        await using var print = await PrintServer.StartAsync();
        var job = await print.Service.SubmitAsync(print.System, print.Request() with
        {
            Quantity = 2, Copies = 2, Records = [new Dictionary<string, string> { ["Artikel"] = "111" }, new Dictionary<string, string> { ["Artikel"] = "222" }, new Dictionary<string, string> { ["Artikel"] = "333" }],
        });
        await print.UntilAsync(job.Id, PrintJobState.Printed);
        Assert.Equal(12, job.Labels);
        Assert.Equal(6, (await print.Queues.GetAsync(print.System, job.Id)).Quantity); // verschiedene Etiketten über alle Datensätze

        var again = await print.Service.ReprintAsync(print.System, job.Id, new ReprintRequest { Regenerate = true });
        Assert.Equal(12, again.Labels);
        Assert.Equal(6, (await print.Queues.GetAsync(print.System, again.Id)).Quantity);
        var part = await print.Service.ReprintAsync(print.System, job.Id, new ReprintRequest { Regenerate = true, Labels = [3], Copies = 1 });
        Assert.Equal(1, part.Labels);
        var text = Encoding.UTF8.GetString(await print.DataAsync(part.Id));
        Assert.Contains("222", text);
        Assert.DoesNotContain("111", text);
    }

    [Fact]
    public async Task A_reprint_needs_an_approved_template_and_a_finished_job()
    {
        await using var print = await PrintServer.StartAsync();
        var job = await print.PrintAsync();
        await print.UntilAsync(job.Id, PrintJobState.Printed);
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var open = await print.PrintAsync();
        await print.Service.ReprintAsync(print.System, open.Id, new ReprintRequest()).Throws(PrintingErrors.WrongState);

        await print.Server.Db.WriteAsync(tx => print.Server.Get<ISettings>().UpdateAsync<ReprintSettings>(tx, print.System.Actor, s => s with { ReasonRequired = true }));
        Assert.Contains("reason", (await print.Service.ReprintAsync(print.System, job.Id, new ReprintRequest()).Throws(CommonErrors.Invalid)).Fields!.Keys);

        print.Stubs.Gate.WithdrawnRevisions[print.Template.RevisionId] = true;
        await print.Service.ReprintAsync(print.System, job.Id, new ReprintRequest { Reason = "x" }).Throws(StubGate.Withdrawn);
        print.Stubs.Library.Remove(print.Template.File.Id);
        await print.Service.ReprintAsync(print.System, job.Id, new ReprintRequest { Reason = "x" }).Throws(CommonErrors.NotFound);
    }

    [DbTheory]
    public async Task Data_values_and_jobs_expire_one_after_the_other(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        var job = await print.PrintAsync();
        await print.UntilAsync(job.Id, PrintJobState.Printed);
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var open = await print.PrintAsync("2");
        var cleanup = new PrintingCleanupTask(print.Server.Db, print.Server.Get<ISettings>(), print.Server.Get<Clock>());

        print.Server.Time.Advance(TimeSpan.FromDays(31));
        await cleanup.RunAsync(default);
        await print.Service.ReprintAsync(print.System, job.Id, new ReprintRequest()).Throws(PrintingErrors.DataExpired);
        print.Server.Time.Advance(TimeSpan.FromDays(60));
        await cleanup.RunAsync(default);
        await print.Service.ReprintAsync(print.System, job.Id, new ReprintRequest { Regenerate = true }).Throws(PrintingErrors.ValuesExpired);
        print.Server.Time.Advance(TimeSpan.FromDays(300));
        await cleanup.RunAsync(default);
        await print.Service.GetAsync(print.System, job.Id).Throws(CommonErrors.NotFound);
        var kept = await print.Queues.GetAsync(print.System, open.Id); // offene Aufträge behalten alles
        Assert.True(kept is { HasData: true, HasValues: true });
    }

    [DbTheory]
    public async Task Nothing_prints_by_itself_after_a_restore(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var queued = await print.PrintAsync("1");
        var later = await print.Service.SubmitAsync(print.System, print.Request("2") with { HoldUntil = DateTimeOffset.UtcNow.AddMinutes(5) });
        await print.Server.Db.WriteAsync(tx => new PrintingRestoreCleanup(print.Server.Get<PrintJobStore>()).RunAsync(tx, default));
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = false });
        print.Server.Time.Advance(TimeSpan.FromHours(1));
        await Task.Delay(600);
        foreach (var id in new[] { queued.Id, later.Id })
        {
            var job = await print.Service.GetAsync(print.System, id);
            Assert.Equal((PrintJobState.Held, PrintingErrors.Restored.Code), (job.State, job.Error!.Code));
        }
        Assert.Empty(print.Device.Jobs);
        await print.Service.ControlAsync(print.System, queued.Id, PrintJobAction.Release);
        await print.UntilAsync(queued.Id, PrintJobState.Printed);
    }

    [Theory]
    [InlineData("^XA^FO1,1^FDx^FS^PQ6,0,1,Y^XZ", 3, 2, new[] { 2 }, 1, "^XA^FO1,1^FDx^FS^PQ1,0,1,Y^XZ")]
    [InlineData("^XA^FO1,1^FDx^FS^SN1,1,Y^FS^PQ3,0,1,Y^XZ", 3, 1, new[] { 2 }, 1, null)]
    [InlineData("^XA^FDa^FS^XZ^XA^FDb^FS^XZ", 3, 1, new[] { 2 }, 1, null)]
    public void Labels_are_taken_only_from_data_that_allows_it(string data, int quantity, int copies, int[] labels, int newCopies, string? expected)
    {
        var part = ZplFormats.Select(Encoding.Latin1.GetBytes(data), labels, quantity, copies, newCopies);
        Assert.Equal(expected, part is null ? null : Encoding.Latin1.GetString(part));
    }
}
