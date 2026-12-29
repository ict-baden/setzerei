// SPDX-License-Identifier: MIT
using System.Text;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Printing;

/// <summary>Annahme von Aufträgen: Rechte, Werte, Nummern, Wiederholung.</summary>
public sealed class PrintServiceTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(15);

    [DbTheory]
    public async Task A_job_is_printed_and_confirmed(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        var job = await print.PrintAsync("4711", 3);
        Assert.Equal(PrintJobState.Queued, job.State);
        Assert.Equal(3, job.Labels);
        Assert.Equal("Artikel", job.Name);
        Assert.Equal(print.Template.Revision, job.Revision);

        var done = await print.UntilAsync(job.Id, PrintJobState.Printed);
        Assert.Null(done.Error);
        var received = Assert.Single(print.Device.Jobs);
        Assert.Contains("4711", received.Text);
        Assert.Equal(3, received.Labels);
        Assert.Equal(await print.DataAsync(job.Id), received.Data);
        Assert.Equal(["accepted", "sending", "sent", "printed"], await print.HistoryAsync(job.Id));
    }

    [Fact]
    public async Task Waiting_returns_as_soon_as_the_job_is_settled()
    {
        await using var print = await PrintServer.StartAsync();
        var sent = await print.Service.WaitAsync(print.System, (await print.PrintAsync()).Id, Soon);
        Assert.True(sent.State is PrintJobState.Sent or PrintJobState.Printed);

        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var stuck = await print.Service.WaitAsync(print.System, (await print.PrintAsync()).Id, TimeSpan.FromMilliseconds(200));
        Assert.Equal(PrintJobState.Queued, stuck.State);
    }

    [DbTheory]
    public async Task The_same_key_gives_the_same_job(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        var request = print.Request() with { IdempotencyKey = "bestellung-1" };
        // Ohne die Angabe bleibt der Inhalt zum Schlüssel wie vor ihrer Einführung: Wer über eine Aktualisierung hinweg nachfragt, bekommt seinen Auftrag.
        Assert.DoesNotContain("expectedRevisionId", System.Text.Json.JsonSerializer.Serialize(request, SetzereiJson.Column), StringComparison.Ordinal);
        var jobs = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => print.Service.SubmitAsync(print.System, request)));
        Assert.Single(jobs.Select(j => j.Id).Distinct());
        Assert.Single(jobs, j => !j.Repeated);
        await print.UntilAsync(jobs[0].Id, PrintJobState.Printed);
        Assert.Single(print.Device.Jobs);

        await print.Service.SubmitAsync(print.System, request with { Quantity = 2 }).Throws(PrintingErrors.KeyReused);
        // Ein anderer Handelnder hat seine eigenen Schlüssel.
        var other = await print.Server.Get<IAccessFactory>().ForUserAsync(print.Server.AdminId);
        Assert.False((await print.Service.SubmitAsync(other!, request)).Repeated);
        // Nach einem Tag ist der Schlüssel wieder frei.
        print.Server.Time.Advance(TimeSpan.FromHours(25));
        Assert.False((await print.Service.SubmitAsync(print.System, request)).Repeated);
    }

    [Fact]
    public async Task Order_of_values_does_not_matter_for_the_key()
    {
        await using var print = await PrintServer.StartAsync();
        var parcel = print.Stubs.Library.Add("Versand/Paket", StubTemplates.Parcel());
        PrintRequest With(params (string, string)[] values) => new()
        {
            Template = parcel.File.Id, Printer = print.Printer.Id, Source = PrintSource.Api, IdempotencyKey = "k", Values = values.ToDictionary(v => v.Item1, v => v.Item2),
        };
        await print.Service.SubmitAsync(print.System, With(("Ort", "99999 Ort"), ("Strasse", "Weg 1")));
        Assert.True((await print.Service.SubmitAsync(print.System, With(("Strasse", "Weg 1"), ("Ort", "99999 Ort")))).Repeated);
    }

    [Fact]
    public async Task Wrong_input_is_refused_before_a_job_exists()
    {
        await using var print = await PrintServer.StartAsync();
        await Fields(print.Request() with { Values = new Dictionary<string, string>() }, "values.Artikel");
        await Fields(print.Request("abc"), "values.Artikel");
        await Fields(print.Request() with { Values = new Dictionary<string, string> { ["Artikel"] = "1", ["Farbe"] = "rot" } }, "values.Farbe");
        await Fields(print.Request() with { Quantity = 0, Copies = 1000, Priority = 10 }, "copies", "priority", "quantity");
        await Fields(print.Request() with { Printer = "Gibt es nicht" }, "printer");
        await Fields(print.Request() with { Printer = null }, "printer");
        await Fields(print.Request() with { Records = [new Dictionary<string, string> { ["Artikel"] = "1" }, new Dictionary<string, string> { ["Artikel"] = "x" }] }, "records[1].Artikel");
        await print.Service.SubmitAsync(print.System, print.Request() with { Template = "Fehlt" }).Throws(CommonErrors.NotFound);
        Assert.Equal(0, await print.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM print_jobs")));

        async Task Fields(PrintRequest request, params string[] fields)
        {
            var error = await print.Service.SubmitAsync(print.System, request).Throws(CommonErrors.Invalid);
            Assert.Equal(fields, error.Fields!.Keys.Order());
        }
    }

    [Fact]
    public async Task Limits_of_the_template_apply()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Library.Limits = new TemplateLimits { MaxLabels = 100 };
        var error = await print.PrintAsync(quantity: 101).Throws(CommonErrors.Invalid);
        Assert.Contains("quantity", error.Fields!.Keys);
        print.Stubs.Library.Limits = new TemplateLimits { MaxOutputBytes = 50 };
        await print.PrintAsync().Throws(PrintingErrors.TooLarge);
    }

    [Fact]
    public async Task Rights_decide_who_prints_what()
    {
        await using var print = await PrintServer.StartAsync();
        var nobody = await AccessAsync(print, "niemand");
        await print.Service.SubmitAsync(nobody, print.Request()).Throws(CommonErrors.Forbidden);
        var onlySubmit = await AccessAsync(print, "nurrecht", Permissions.PrintSubmit);
        await print.Service.SubmitAsync(onlySubmit, print.Request()).Throws(CommonErrors.NotFound); // Ordner nicht sichtbar

        var operatorAccess = await RoleAccessAsync(print, "bediener", BuiltInRoles.Operator);
        var job = await print.Service.SubmitAsync(operatorAccess, print.Request());
        await print.Service.SubmitAsync(operatorAccess, print.Request() with { Priority = 5 }).Throws(CommonErrors.Forbidden);
        await print.Service.SubmitRawAsync(operatorAccess, new RawPrintRequest { Printer = print.Printer.Id, Data = "^XA^XZ"u8.ToArray(), Source = PrintSource.Web }).Throws(CommonErrors.Forbidden);
        Assert.Equal(job.Id, (await print.Service.GetAsync(operatorAccess, job.Id)).Id);
        await print.Service.GetAsync(nobody, job.Id).Throws(CommonErrors.NotFound);
        Assert.Empty((await print.Queues.ListAsync(nobody, new ListQuery())).Items);
        Assert.Single((await print.Queues.ListAsync(operatorAccess, new ListQuery())).Items);
    }

    [Fact]
    public async Task The_label_knows_user_and_workplace()
    {
        await using var print = await PrintServer.StartAsync();
        var template = print.Stubs.Library.Add("Test/Wer", StubTemplates.Document(50, 25,
            [new Plakette.Core.Data.SpecialVariable { Name = "Wer", Value = Plakette.Core.Data.SpecialValue.UserName }, new Plakette.Core.Data.SpecialVariable { Name = "Wo", Value = Plakette.Core.Data.SpecialValue.ComputerName }],
            new Plakette.Core.Model.TextItem { X = 2, Y = 2, Content = "{Wer}/{Wo}" }));
        var data = await print.Service.RenderAsync(print.System, new PrintRequest { Template = template.File.Id, Source = PrintSource.Api, OnBehalfOf = "Lena", Computer = "HALLE-3" });
        Assert.Contains("Lena/HALLE-3", Encoding.UTF8.GetString(data.Bytes));
        Assert.Equal("zpl", data.Language);
    }

    [DbTheory]
    public async Task Shared_numbers_are_reserved_once_per_label(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        print.Stubs.Variables.AddCounter("Seriennummer", 100);
        var serial = print.Stubs.Library.Add("Produktion/Typenschild", StubTemplates.Serial());
        var request = new PrintRequest { Template = serial.File.Id, Printer = print.Printer.Id, Quantity = 5, Source = PrintSource.Web };
        // Prüfen und Vorschau verbrauchen nichts, falsche Eingaben auch nicht.
        await print.Service.RenderAsync(print.System, request);
        await print.Service.SubmitAsync(print.System, request with { Values = new Dictionary<string, string> { ["Spannung"] = "9000" } }).Throws(CommonErrors.Invalid);
        Assert.Equal("100", print.Stubs.Variables.Value("Seriennummer"));

        var jobs = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => print.Service.SubmitAsync(print.System, request)));
        Assert.Equal("130", print.Stubs.Variables.Value("Seriennummer"));
        var numbers = new List<string>();
        foreach (var job in jobs)
        {
            var text = Encoding.UTF8.GetString(await print.DataAsync(job.Id));
            numbers.AddRange(System.Text.RegularExpressions.Regex.Matches(text, @"S/N (\d+)").Select(m => m.Groups[1].Value));
        }
        Assert.Equal(Enumerable.Range(100, 30).Select(n => n.ToString()), numbers.Order());
    }

    [DbTheory]
    public async Task Remembered_counters_continue_with_the_next_job(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        var template = print.Stubs.Library.Add("Test/Weiter", StubTemplates.Remembering());
        var request = new PrintRequest { Template = template.File.Id, Printer = print.Printer.Id, Quantity = 3, Source = PrintSource.Web };
        var jobs = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => print.Service.SubmitAsync(print.System, request)));
        var numbers = new List<string>();
        foreach (var job in jobs) numbers.AddRange(System.Text.RegularExpressions.Regex.Matches(Encoding.UTF8.GetString(await print.DataAsync(job.Id)), @"Nr (\d+)").Select(m => m.Groups[1].Value));
        Assert.Equal(Enumerable.Range(1, 12).Select(n => n.ToString("0000")), numbers.Order());
    }

    [Fact]
    public async Task Records_are_one_job_and_counters_run_through()
    {
        await using var print = await PrintServer.StartAsync();
        var template = print.Stubs.Library.Add("Lager/Platz", StubTemplates.Shelf());
        var job = await print.Service.SubmitAsync(print.System, new PrintRequest
        {
            Template = "lager/platz", Printer = "versand 1", Quantity = 2, Copies = 2, Source = PrintSource.Api, CounterStarts = new Dictionary<string, long> { ["Platz"] = 7 },
            Records = [new Dictionary<string, string> { ["Zone"] = "A Wareneingang" }, new Dictionary<string, string> { ["Zone"] = "C Kühllager" }],
        });
        Assert.Equal(8, job.Labels);
        var text = Encoding.UTF8.GetString(await print.DataAsync(job.Id));
        Assert.Equal(["007", "008", "009", "010"], System.Text.RegularExpressions.Regex.Matches(text, @"Platz (\d+)").Select(m => m.Groups[1].Value));
        await print.UntilAsync(job.Id, PrintJobState.Printed);
        Assert.Equal(8, print.Device.Labels);
        _ = template;
    }

    [Fact]
    public async Task Raw_data_goes_out_unchanged()
    {
        await using var print = await PrintServer.StartAsync();
        var data = Encoding.Latin1.GetBytes("^XA^FO20,20^FDRoh äöü^FS^XZ");
        var job = await print.Service.SubmitRawAsync(print.System, new RawPrintRequest { Printer = "Versand 1", Data = data, Labels = 1, JobName = "Fremd", Source = PrintSource.Api });
        await print.UntilAsync(job.Id, PrintJobState.Printed);
        Assert.Equal(data, Assert.Single(print.Device.Jobs).Data);
        Assert.Null(job.Template);
        await print.Service.SubmitRawAsync(print.System, new RawPrintRequest { Printer = "Versand 1", Data = [], Source = PrintSource.Api }).Throws(CommonErrors.Invalid);
    }

    [Fact]
    public async Task Priority_and_time_decide_the_order()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var first = await print.PrintAsync("1");
        var second = await print.PrintAsync("2");
        var urgent = await print.Service.SubmitAsync(print.System, print.Request("3") with { Priority = 9 });
        var later = await print.Service.SubmitAsync(print.System, print.Request("4") with { HoldUntil = DateTimeOffset.UtcNow.AddHours(1) });
        Assert.Equal(PrintJobState.Held, later.State);
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = false });
        var jobs = await print.Device.WaitForJobsAsync(3, Soon);
        // Maßgeblich ist, in welcher Folge der Server zu senden begann; der Simulator vermerkt je Verbindung, unter Last also womöglich vertauscht.
        var received = string.Join(", ", jobs.Select(j => System.Text.RegularExpressions.Regex.Match(j.Text, @"Artikel (\d)").Groups[1].Value));
        var begun = await print.Server.Get<Db>().ReadAsync(r => r.QueryAsync<string>("SELECT job_id FROM print_job_events WHERE action = 'sending' ORDER BY id"));
        Assert.True(begun.SequenceEqual([urgent.Id, first.Id, second.Id]), $"Gesendet: {string.Join(", ", begun)}; angekommen: {received}");
        Assert.Equal(["1", "2", "3"], received.Split(", ").Order());

        print.Server.Time.Advance(TimeSpan.FromMinutes(61));
        await print.UntilAsync(later.Id, PrintJobState.Printed);
        Assert.Equal(["accepted", "due", "sending", "sent", "printed"], await print.HistoryAsync(later.Id));
    }

    [Fact]
    public async Task Printers_that_are_blocked_accept_nothing()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { BlockedForAutomation = true });
        await print.Service.SubmitAsync(print.System, print.Request() with { Source = PrintSource.Automation }).Throws(PrintingErrors.AutomationBlocked);
        await print.PrintAsync();
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Enabled = false });
        await print.PrintAsync().Throws(PrintingErrors.PrinterDisabled);
    }

    [Fact]
    public async Task Unapproved_templates_are_not_printed()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Gate.UnapprovedRevisions[print.Template.RevisionId] = true;
        await print.PrintAsync().Throws(StubGate.NotApproved);
        await print.Service.RenderAsync(print.System, print.Request()).Throws(StubGate.NotApproved);
    }

    internal static async Task<IAccess> AccessAsync(PrintServer print, string name, params string[] permissions) =>
        (await print.Server.Get<IAccessFactory>().ForUserAsync((await print.Server.CreateUserAsync(name, permissions)).Id))!;

    internal static async Task<IAccess> RoleAccessAsync(PrintServer print, string name, string role)
    {
        var user = await print.Server.Get<UserService>().CreateAsync(print.System, new UserCreate
        {
            UserName = name, DisplayName = $"Name {name}", Password = SetzereiFixture.Password, PasswordChangeRequired = false, RoleIds = [await print.Server.BuiltInRoleAsync(role)],
        });
        return (await print.Server.Get<IAccessFactory>().ForUserAsync(user.Id))!;
    }
}
