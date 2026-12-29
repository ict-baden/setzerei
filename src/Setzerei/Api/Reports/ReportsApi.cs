// SPDX-License-Identifier: MIT
using System.Globalization;
using Microsoft.AspNetCore.Http.HttpResults;
using Setzerei.Core;
using Setzerei.Core.History;
using Setzerei.Core.Reports;
using Setzerei.Core.Security;

namespace Setzerei.Api;

/// <summary>Auswertungen und die Zahlen der Übersicht.</summary>
internal sealed class ReportsApi : IApiModule
{
    private static readonly string[] Parameters = ["by", "from", "to", "compare", "detail", .. ExportFile.Parameters];

    public void Map(IEndpointRouteBuilder api)
    {
        var reports = api.MapGroup("/reports").WithTags("Reports").Require(Permissions.ReportsView);
        reports.MapGet("", (HttpContext context, IAccess access, ReportService service, CancellationToken ct) => service.GetAsync(access, Read(context), ct))
            .WithSummary("Printed labels, jobs and errors in a period, broken down by one dimension");
        reports.MapGet("/export", ExportAsync).Require(Permissions.HistoryExport).WithSummary("The same report as CSV or JSON");
        reports.MapGet("/printers", async (IAccess access, PrinterUseService service, CancellationToken ct, int days = 90) => new ItemList<PrinterUseItem>(await service.GetAsync(access, days, ct)))
            .WithSummary("Who printed last on which printer, when and from where, and printers nobody used in the last days");
        reports.MapGet("/printers/export", (HttpContext context, IAccess access, PrinterUseService service, CancellationToken ct, int days = 90) =>
            ExportFile.WriteAsync(context, "printer-use", UseColumns, async (_, format, write) =>
            {
                foreach (var item in await service.ExportAsync(access, days, format, ct)) await write(item);
            }, "days")).Require(Permissions.HistoryExport).WithSummary("The same list as CSV, XLSX or JSON lines");

        var overview = api.MapGroup("/overview").WithTags("Overview").Require(Permissions.OverviewView);
        overview.MapGet("/today", (IAccess access, OverviewService service, CancellationToken ct) => service.TodayAsync(access, ct)).WithSummary("Numbers of today and yesterday");
        overview.MapGet("/days", async (IAccess access, OverviewService service, CancellationToken ct, int count = 14) => new ItemList<ReportSlice>(await service.DaysAsync(access, count, ct))).WithSummary("Numbers per day, oldest first");
        overview.MapGet("/printers", (IAccess access, OverviewService service, CancellationToken ct) => service.PrintersAsync(access, ct)).WithSummary("Printers that are not ready");
        overview.MapGet("/queues", async (IAccess access, OverviewService service, CancellationToken ct) => new ItemList<OverviewQueue>(await service.QueuesAsync(access, ct))).WithSummary("Printers with waiting jobs");
        overview.MapGet("/computers", async (IAccess access, OverviewService service, CancellationToken ct) => new ItemList<OverviewComputer>(await service.ComputersAsync(access, ct))).WithSummary("Computers that printed in the last 24 hours");
    }

    private static IReadOnlyList<ExportColumn<PrinterUseItem>> UseColumns(ExportTexts texts) =>
    [
        new("reports.printers.name", p => p.Name),
        new("reports.printers.group", p => p.Group),
        new("reports.printers.atComputer", p => p.AtComputer?.Name),
        new("reports.printers.site", p => p.Site?.Name),
        new("reports.printers.last", p => p.Last?.At ?? (object?)p.LastDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        new("reports.printers.person", p => p.Last?.Person?.Name),
        new("reports.printers.computer", p => p.Last?.Computer),
        new("reports.printers.source", p => p.Last is null ? null : texts.Of("printing.source.", p.Last.Source)),
        new("reports.printers.template", p => p.Last?.Template),
        new("reports.labels", p => p.Labels),
        new("reports.jobs", p => p.Jobs),
        new("reports.printers.unused", p => p.Unused),
    ];

    private static async Task<IResult> ExportAsync(HttpContext context, IAccess access, ReportService service, Clock clock, CancellationToken ct, string format = "csv")
    {
        if (format is not ("csv" or "json")) throw ListRequest.BadParameter("format");
        var query = Read(context);
        var texts = await ExportTexts.CreateAsync(context);
        var report = await service.ExportAsync(access, query, format, ct);
        var name = $"report-{EnumText.Of(query.By).ToLowerInvariant()}-{query.From:yyyyMMdd}-{query.To:yyyyMMdd}.{format}";
        if (format == "json")
        {
            ExportStream.SetAttachment(context, name);
            return TypedResults.Json(report, SetzereiJson.Api);
        }
        var compared = report.PreviousTotal is not null;
        var headers = new List<string> { texts.Get($"reports.by.{EnumText.Of(query.By)}") };
        if (query.Detail is { } detail) headers.Add(texts.Get($"reports.by.{EnumText.Of(detail)}"));
        headers.AddRange([texts.Get("reports.labels"), texts.Get("reports.jobs"), texts.Get("reports.errors"), texts.Get("reports.errorRate")]);
        if (compared) headers.AddRange(new[] { "labels", "jobs", "errors" }.Select(k => $"{texts.Get($"reports.{k}")} ({report.PreviousFrom:yyyy-MM-dd} – {report.PreviousTo:yyyy-MM-dd})"));
        var file = ExportStream.Start(context, name, "text/csv; charset=utf-8");
        await file.WriteAsync(Csv.ByteOrderMark + Csv.Line(texts.Separator, headers));
        foreach (var row in report.Rows)
        {
            await WriteAsync(row, null, query.By);
            foreach (var part in row.Details ?? []) await WriteAsync(row, part, query.Detail!.Value);
        }
        await file.FlushAsync();
        return TypedResults.Empty;

        ValueTask WriteAsync(ReportRow row, ReportRow? part, ReportDimension by)
        {
            var numbers = (part ?? row).Numbers;
            var cells = new List<object?> { Name(texts, row, query.By) };
            if (query.Detail is not null) cells.Add(part is null ? texts.Get("reports.total") : Name(texts, part, by));
            cells.AddRange([numbers.Labels, numbers.Jobs, numbers.Errors, numbers.Jobs == 0 ? null : Math.Round((decimal)numbers.Errors / numbers.Jobs, 4)]);
            if (compared) cells.AddRange(part is null ? [row.Previous?.Labels ?? 0, row.Previous?.Jobs ?? 0, row.Previous?.Errors ?? 0] : [null, null, null]);
            return file.WriteAsync(Csv.Line(texts.Separator, cells));
        }
    }

    /// <summary>Anzeigename einer Zeile, wie ihn auch die Oberfläche bildet.</summary>
    private static string Name(ExportTexts texts, ReportRow row, ReportDimension by) => (by, row.Key) switch
    {
        (_, null) => texts.Get("reports.unknown"),
        (ReportDimension.Source, { } key) => texts.Of("printing.source.", key)!,
        (ReportDimension.Error, { } key) => texts.Of("", key) is { } text && text != key ? text : texts.Of("event.", key)!,
        (ReportDimension.Material, { } key) => HistoryApi.Material(Materials.Parse(key)) ?? key,
        (_, { } key) => row.Label ?? key,
    };

    private static ReportQuery Read(HttpContext context)
    {
        var filters = ListRequest.Read(context, Parameters).Query;
        if (filters.Text is not null) throw ListRequest.BadParameter("q");
        var query = context.Request.Query;
        return new ReportQuery
        {
            By = Choice<ReportDimension>("by") ?? ReportDimension.Template, From = Day("from"), To = Day("to"), Compare = Choice<ReportComparison>("compare") ?? ReportComparison.None, Detail = Choice<ReportDimension>("detail"),
            Filters = filters.Filters,
        };

        T? Choice<T>(string name) where T : struct, Enum => query[name] is [{ Length: > 0 } text, ..] ? EnumText.TryParse<T>(text, out var value) ? value : throw ListRequest.BadParameter(name) : null;
        DateOnly Day(string name) => DateOnly.TryParseExact(query[name], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : throw ListRequest.BadParameter(name);
    }
}
