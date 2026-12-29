// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Reports;
using Setzerei.Core.Security;
using Setzerei.Tests.History;

namespace Setzerei.Tests.Reports;

/// <summary>Tageszahlen, Auswertungen und Kacheln der Übersicht.</summary>
public sealed class ReportTests
{
    private static string Today(SetzereiFixture server, int days = 0) => TimeZoneInfo.ConvertTimeBySystemTimeZoneId(server.Time.GetUtcNow(), "Europe/Berlin").AddDays(days).ToString("yyyy-MM-dd");

    [DbTheory]
    public async Task Numbers_follow_every_change_of_a_job(DatabaseKind kind)
    {
        await using var server = await HistoryTests.StartAsync(kind);
        var printing = new FakePrinting(server);
        var job = await printing.PrintAsync(null, null, PrintJobState.Sending, PrintJobState.Unclear);
        var reports = server.Get<ReportService>();
        Assert.Equal(new ReportNumbers(0, 1, 1), await Total()); // unklar gilt als Fehler, bis jemand entscheidet
        job = await printing.MoveAsync(job, PrintJobState.Failed);
        Assert.Equal(new ReportNumbers(0, 1, 1), await Total());
        job = await printing.MoveAsync(job, PrintJobState.Queued); // erneut versucht
        Assert.Equal(new ReportNumbers(0, 0, 0), await Total());
        await printing.MoveAsync(await printing.MoveAsync(job, PrintJobState.Sent), PrintJobState.Printed);
        Assert.Equal(new ReportNumbers(2, 1, 0), await Total());
        await printing.PrintAsync(j => j with { Labels = 5 }, null, PrintJobState.Canceled);
        Assert.Equal(2, (await Total()).Labels);

        // Viele zugleich: keine Zahl geht verloren.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => printing.PrintAsync())));
        Assert.Equal(new ReportNumbers(42, 21, 0), await Total());

        async Task<ReportNumbers> Total() => (await reports.GetAsync(server.System, new ReportQuery { From = DateOnly.Parse(Today(server)), To = DateOnly.Parse(Today(server)) })).Total;
    }

    [DbTheory]
    public async Task Reports_break_down_filter_and_compare(DatabaseKind kind)
    {
        await using var server = await HistoryTests.StartAsync(kind);
        var printing = new FakePrinting(server);
        await printing.PrintAsync(j => j with { Labels = 10 }); // Vorzeitraum
        server.Time.Advance(TimeSpan.FromDays(7));
        await printing.PrintAsync(j => j with { Labels = 7 }, FakePrinting.Labels("a", "1"));
        await printing.PrintAsync(j => j with { Labels = 3, Printer = new NamedRef("p2", "Drucker B"), PrinterGroupId = "linie", Template = new NamedRef("t2", "Regal"), Source = PrintSource.Api, CreatedBy = new PrincipalRef("k1", "ERP", ActorKind.ApiClient), Computer = null });
        var failed = await printing.PrintAsync(j => j with { Printer = new NamedRef("p2", "Drucker B"), PrinterGroupId = "linie" }, null, PrintJobState.Sending);
        await printing.MoveAsync(failed, PrintJobState.Failed, new ErrorInfo("SET-6001", "common.notFound"));
        await server.Db.WriteAsync(tx => server.Get<IEventLog>().AppendAsync(tx, new OperationalEvent("printing", "job.failed", EventSeverity.Error) { Printer = new NamedRef("p2", "Drucker B"), PrinterGroupId = "linie", Error = new ErrorInfo("SET-6001", "common.notFound") }));
        var admin = await server.SignInAsync();
        var period = $"from={Today(server, -6)}&to={Today(server)}";

        var report = await admin.GetAsync($"/reports?by=template&{period}&compare=previous").Ok();
        Assert.Equal((10L, 3L, 1L), Numbers(report["total"]!));
        Assert.Equal((10L, 1L, 0L), Numbers(report["previousTotal"]!));
        Assert.Equal(["Versandetikett", "Regal"], report["rows"]!.AsArray().Select(r => (string)r!["label"]!));
        Assert.Equal(7, report["timeline"]!.AsArray().Count);
        Assert.Equal(["p1", "p2", "p3"], (await admin.GetAsync($"/reports?by=printer&{period}").Ok())["rows"]!.AsArray().Select(r => (string)r!["key"]!)); // auch der ungenutzte
        Assert.Contains((await admin.GetAsync($"/reports?by=printerGroup&{period}").Ok())["rows"]!.AsArray(), r => (string?)r!["label"] == "Linie 7");
        Assert.Equal((3L, 1L, 0L), Numbers((await admin.GetAsync($"/reports?by=source&{period}&filter.source=api").Ok())["total"]!));
        Assert.Contains((await admin.GetAsync($"/reports?by=material&{period}").Ok())["rows"]!.AsArray(), r => (string?)r!["key"] == "100x150");
        Assert.Contains((await admin.GetAsync($"/reports?by=computer&{period}").Ok())["rows"]!.AsArray(), r => r!["key"] is null);
        var errors = await admin.GetAsync($"/reports?by=error&{period}").Ok();
        Assert.Equal(("common.notFound", 1L), ((string)errors["rows"]![0]!["key"]!, (long)errors["rows"]![0]!["numbers"]!["errors"]!));

        // Nach Personen erst, wenn es eingeschaltet ist – und nur für den, der Namen sehen darf.
        await admin.GetAsync($"/reports?by=person&{period}").Fails(HistoryErrors.UserReportOff);
        await HistoryTests.SetAsync(server, "history.recording", v => v["userReport"] = true);
        Assert.Contains((await admin.GetAsync($"/reports?by=person&{period}").Ok())["rows"]!.AsArray(), r => (string?)r!["label"] == "Anna Admin");
        await HistoryTests.SetAsync(server, "history.recording", v => v["personNames"] = "userManagers");
        var viewer = await HistoryTests.OperatorAsync(server, "halle1", PrinterRight.See, Permissions.ReportsView, Permissions.HistoryExport);
        await viewer.GetAsync($"/reports?by=person&{period}").Fails(CommonErrors.Forbidden);
        await viewer.GetAsync($"/reports?by=template&{period}&filter.person={server.AdminId}").Fails(CommonErrors.Forbidden);
        Assert.Empty((await (await HistoryTests.OperatorAsync(server, "halle2", PrinterRight.See, Permissions.ReportsView)).GetAsync($"/reports?by=template&{period}").Ok())["rows"]!.AsArray());

        Assert.Contains("reports.periodReversed", (await admin.GetAsync($"/reports?from={Today(server)}&to={Today(server, -1)}")).FieldErrors("to"));
        await admin.GetAsync("/reports?from=gestern&to=heute").Fails(CommonErrors.BadRequest);
        await admin.GetAsync($"/reports?by=farbe&{period}").Fails(CommonErrors.BadRequest);

        var csv = await viewer.GetAsync($"/reports/export?by=printerGroup&detail=template&{period}&compare=previous&language=de").Ok();
        Assert.Contains("Linie 7;", csv.Text);
        Assert.Contains("Linie 7;Regal;3;1;0;0", csv.Text);
        Assert.Contains((await admin.GetAsync("/audit?filter.action=reports.exported").Ok())["items"]!.AsArray(), e => (string)e!["details"]!["report"]! == "printerGroup");

        static (long, long, long) Numbers(JsonNode n) => ((long)n["labels"]!, (long)n["jobs"]!, (long)n["errors"]!);
    }

    [Fact]
    public void Periods_are_compared_with_their_natural_predecessor()
    {
        static (DateOnly, DateOnly)? Previous(string from, string to, ReportComparison compare = ReportComparison.Previous) => ReportService.PreviousOf(new ReportQuery { From = DateOnly.Parse(from), To = DateOnly.Parse(to), Compare = compare });
        Assert.Equal((new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28)), Previous("2026-03-01", "2026-03-31"));
        Assert.Equal((new DateOnly(2025, 10, 1), new DateOnly(2025, 12, 31)), Previous("2026-01-01", "2026-03-31"));
        Assert.Equal((new DateOnly(2026, 3, 3), new DateOnly(2026, 3, 9)), Previous("2026-03-10", "2026-03-16"));
        Assert.Equal((new DateOnly(2023, 2, 28), new DateOnly(2023, 2, 28)), Previous("2024-02-29", "2024-02-29", ReportComparison.LastYear));
        Assert.Null(Previous("2026-03-10", "2026-03-16", ReportComparison.None));

        var (interval, slices) = ReportService.Slices(new DateOnly(2026, 1, 1), new DateOnly(2026, 3, 31), new Dictionary<int, ReportNumbers> { [new DateOnly(2026, 1, 5).DayNumber] = new(4, 1, 0) });
        Assert.Equal("week", interval);
        Assert.Equal((new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 4)), (slices[0].From, slices[0].To));
        Assert.Equal(4, slices[1].Numbers.Labels);
        Assert.Equal(new DateOnly(2026, 3, 31), slices[^1].To);
        Assert.Equal("month", ReportService.Slices(new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31), new Dictionary<int, ReportNumbers>()).Interval);
    }

    [DbTheory]
    public async Task The_overview_counts_only_visible_printers(DatabaseKind kind)
    {
        var printers = new FakePrinters();
        await using var server = await HistoryTests.StartAsync(kind, printers);
        var printing = new FakePrinting(server);
        await printing.PrintAsync();
        await printing.PrintAsync(j => j with { Printer = new NamedRef("p3", "Drucker C"), PrinterGroupId = "halle2" }, null, PrintJobState.Waiting);
        printers.Set("p1", PrinterHealth.Offline, server.Time.GetUtcNow().AddMinutes(-30), "printers.reason.offline");
        var admin = await server.SignInAsync();
        Assert.Equal(2, (long)(await admin.GetAsync("/overview/today").Ok())["today"]!["labels"]!);
        var days = (await admin.GetAsync("/overview/days?count=14").Ok())["items"]!.AsArray();
        Assert.Equal((14, 2L), (days.Count, (long)days[13]!["numbers"]!["labels"]!));
        var stopped = await admin.GetAsync("/overview/printers").Ok();
        Assert.Equal((3, "p1", "offline"), ((int)stopped["total"]!, (string)stopped["stopped"]![0]!["id"]!, (string)stopped["stopped"]![0]!["reason"]!));
        Assert.Equal("Drucker C", (string)Assert.Single((await admin.GetAsync("/overview/queues").Ok())["items"]!.AsArray())!["printer"]!["name"]!);
        Assert.Equal(2, (int)(await admin.GetAsync("/overview/computers").Ok())["items"]![0]!["jobs"]!);

        var hall2 = await HistoryTests.OperatorAsync(server, "halle2", PrinterRight.See, Permissions.OverviewView);
        Assert.Equal(0, (long)(await hall2.GetAsync("/overview/today").Ok())["today"]!["labels"]!);
        Assert.Null((await hall2.GetAsync("/overview/today").Ok())["openEvents"]);
        Assert.Empty((await hall2.GetAsync("/overview/printers").Ok())["stopped"]!.AsArray());
    }

    [DbTheory]
    public async Task Printer_use_names_the_last_job_and_idle_printers(DatabaseKind kind)
    {
        await using var server = await HistoryTests.StartAsync(kind);
        var printing = new FakePrinting(server);
        await printing.PrintAsync(j => j with { Labels = 4, Printer = new NamedRef("p2", "Drucker B"), PrinterGroupId = "linie" });
        server.Time.Advance(TimeSpan.FromDays(40));
        await printing.PrintAsync(j => j with { Labels = 7 });
        await printing.PrintAsync(j => j with { Labels = 3, Computer = "PC-9" });
        var admin = await server.SignInAsync();
        var items = (await admin.GetAsync("/reports/printers?days=30").Ok())["items"]!.AsArray();
        Assert.Equal(["Drucker A", "Drucker B"], items.Select(i => (string)i!["name"]!));
        Assert.Equal((10L, 2L, false, "PC-9"), ((long)items[0]!["labels"]!, (long)items[0]!["jobs"]!, (bool)items[0]!["unused"]!, (string)items[0]!["last"]!["computer"]!));
        Assert.Equal((0L, true), ((long)items[1]!["labels"]!, (bool)items[1]!["unused"]!));
        Assert.Equal(Today(server, -40), (string)items[1]!["lastDay"]!);
        var rows = Xlsx.Read((await admin.GetAsync("/reports/printers/export?days=30&format=xlsx&language=de").Ok()).Bytes, 10);
        Assert.Equal((3, "Drucker A"), (rows.Count, rows[1].Values[0]));
        await admin.GetAsync("/reports/printers?days=0").Fails(CommonErrors.Invalid);

        var hall2 = await HistoryTests.OperatorAsync(server, "linie", PrinterRight.See, Permissions.ReportsView);
        var visible = Assert.Single((await hall2.GetAsync("/reports/printers").Ok())["items"]!.AsArray())!;
        Assert.Equal("Drucker B", (string)visible["name"]!);
        Assert.Null(visible["last"]); // ohne Recht am Verlauf keine Einzelheiten
        await hall2.GetAsync("/reports/printers/export").Fails(CommonErrors.Forbidden);
    }

    [DbTheory]
    public async Task The_day_ends_at_midnight_of_the_server_zone(DatabaseKind kind)
    {
        await using var server = await HistoryTests.StartAsync(kind);
        // Um 23:30 Uhr UTC ist in Berlin das ganze Jahr über schon der nächste Tag.
        var now = server.Time.GetUtcNow();
        server.Time.Advance(now.UtcDateTime.Date.AddDays(1).AddHours(23.5) - now.UtcDateTime);
        await new FakePrinting(server).PrintAsync();
        var day = await server.Db.ReadAsync(r => r.ScalarAsync<int>("SELECT day FROM report_daily"));
        Assert.Equal(DateOnly.FromDateTime(now.UtcDateTime.Date.AddDays(2)).DayNumber, day);
    }
}
