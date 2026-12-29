// SPDX-License-Identifier: MIT
using System.Globalization;
using Microsoft.AspNetCore.Http.HttpResults;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Api;

/// <summary>Drucker, Druckergruppen, Druckprofile, Suche und Import.</summary>
internal sealed class PrintersApi : IApiModule
{
    private const int MaxExport = 10_000;

    public void Map(IEndpointRouteBuilder api)
    {
        MapPrinters(api.MapGroup("/printers").WithTags("Printers"));
        MapGroups(api.MapGroup("/printer-groups").WithTags("Printer groups"));
        MapProfiles(api.MapGroup("/printer-profiles").WithTags("Print profiles"));
    }

    private static void MapPrinters(RouteGroupBuilder printers)
    {
        printers.MapGet("", (HttpContext context, IAccess access, PrinterService service, string? group, CancellationToken ct) =>
            service.ListAsync(access, ListRequest.Read(context, "group").Query, group, ct)).SignedIn().WithSummary("List printers");
        printers.MapGet("/summary", (IAccess access, PrinterService service, CancellationToken ct) => service.SummaryAsync(access, ct)).SignedIn().WithSummary("Number of printers by health");
        printers.MapGet("/tags", async (IAccess access, PrinterService service, CancellationToken ct) => new ItemList<TagCount>(await service.TagsAsync(access, ct))).SignedIn().WithSummary("Tags in use");
        printers.MapGet("/options", async (HttpContext context, PrinterCatalog catalog, ISettings settings) => catalog.Options(await ExportStream.LanguageAsync(context, settings)))
            .SignedIn().WithSummary("Printer languages, device profiles and resolutions");
        printers.MapGet("/export", ExportAsync).SignedIn().WithSummary("Export printers as CSV in the format of the import");
        printers.MapPost("", async (PrinterInput input, HttpContext context, IAccess access, PrinterService service, CancellationToken ct) =>
        {
            var printer = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/printers/{printer.Id}", printer, printer.Version);
        }).Require(Permissions.PrintersManage).WithSummary("Add a printer");
        printers.MapPost("/bulk", (PrinterBulk input, IAccess access, PrinterService service, CancellationToken ct) =>
        {
            var (action, ids) = new BulkRequest { Action = input.Action, Ids = input.Ids }.Checked();
            return service.BulkAsync(access, input with { Action = action, Ids = ids }, ct);
        }).SignedIn().WithSummary("Hold, resume, move, tag, check or delete several printers");

        printers.MapPost("/usage", (IdList input, IAccess access, PrinterUsage service, CancellationToken ct) => service.OfAsync(access, input.Checked(), ct))
            .SignedIn().WithSummary("Web applications, stations and automations that use these printers");
        printers.MapPost("/test", (PrinterTest input, IAccess access, PrinterDiscoveryService service, CancellationToken ct) => service.TestAsync(access, input, ct))
            .Require(Permissions.PrintersManage).WithSummary("Check a connection without printing");
        printers.MapGet("/discover", (IAccess access, PrinterDiscoveryService service, string? computerId, CancellationToken ct) => service.ScopeAsync(access, computerId, ct))
            .Require(Permissions.PrintersDiscover).WithSummary("Networks that may be searched, by the server or by the agent of a computer");
        printers.MapPost("/discover", async (DiscoveryRequest input, IAccess access, PrinterDiscoveryService service, CancellationToken ct) =>
            new ItemList<DiscoveredDevice>(await service.DiscoverAsync(access, input, ct))).Require(Permissions.PrintersDiscover).WithSummary("Search a network for printers");
        printers.MapGet("/import/template", TemplateAsync).Require(Permissions.PrintersManage).WithSummary("Empty table for the import, as XLSX with choice lists or as CSV");
        printers.MapPost("/import/preview", (PrinterImportRequest input, IAccess access, PrinterImport service, CancellationToken ct) => service.PreviewAsync(access, input, ct))
            .Require(Permissions.PrintersManage).LargeBody().WithSummary("Check a CSV or XLSX file without changing anything");
        printers.MapPost("/import", (PrinterImportRequest input, IAccess access, PrinterImport service, CancellationToken ct) => service.RunAsync(access, input, ct))
            .Require(Permissions.PrintersManage).LargeBody().WithSummary("Add or change printers from a CSV or XLSX file");

        printers.MapGet("/{id}", async (string id, HttpContext context, IAccess access, PrinterService service, CancellationToken ct) =>
        {
            var printer = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, printer, printer.Version);
        }).SignedIn().WithSummary("Get a printer");
        printers.MapPatch("/{id}", async (string id, PrinterInput input, HttpContext context, IAccess access, PrinterService service, CancellationToken ct) =>
        {
            var printer = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, printer, printer.Version);
        }).SignedIn().WithSummary("Change a printer");
        printers.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, PrinterService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).Require(Permissions.PrintersManage).WithSummary("Delete a printer");
        printers.MapPost("/{id}/control", async (string id, PrinterControl input, HttpContext context, IAccess access, PrinterService service, CancellationToken ct) =>
        {
            var printer = await service.ControlAsync(access, id, input, ct);
            return Versions.Ok(context, printer, printer.Version);
        }).SignedIn().WithSummary("Hold, resume, redirect or block for automation");
        printers.MapPost("/{id}/check", async (string id, HttpContext context, IAccess access, PrinterService service, CancellationToken ct) =>
        {
            var printer = await service.CheckAsync(access, id, ct);
            return Versions.Ok(context, printer, printer.Version);
        }).SignedIn().WithSummary("Ask the device for its state now");
        printers.MapGet("/{id}/history", (string id, IAccess access, PrinterService service, ListRequest list, CancellationToken ct) => service.HistoryAsync(access, id, list.Query, ct))
            .SignedIn().WithSummary("Changes of state, newest first");
    }

    private static void MapGroups(RouteGroupBuilder groups)
    {
        groups.MapGet("", async (IAccess access, PrinterGroupService service, CancellationToken ct) => new ItemList<PrinterGroupItem>(await service.ListAsync(access, ct)))
            .SignedIn().WithSummary("All visible printer groups, ordered by path");
        groups.MapGet("/{id}", async (string id, HttpContext context, IAccess access, PrinterGroupService service, CancellationToken ct) =>
        {
            var group = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, group, group.Version);
        }).SignedIn().WithSummary("Get a printer group");
        groups.MapPost("", async (PrinterGroupInput input, HttpContext context, IAccess access, PrinterGroupService service, CancellationToken ct) =>
        {
            var group = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/printer-groups/{group.Id}", group, group.Version);
        }).Require(Permissions.PrintersManageGroups).WithSummary("Create a printer group");
        groups.MapPatch("/{id}", async (string id, PrinterGroupInput input, HttpContext context, IAccess access, PrinterGroupService service, CancellationToken ct) =>
        {
            var group = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, group, group.Version);
        }).Require(Permissions.PrintersManageGroups).WithSummary("Rename or move a printer group");
        groups.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, PrinterGroupService service, CancellationToken ct, bool moveContents = false) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), moveContents, ct);
            return TypedResults.NoContent();
        }).Require(Permissions.PrintersManageGroups).WithSummary("Delete a printer group; moveContents=true moves its contents to the parent");
    }

    private static void MapProfiles(RouteGroupBuilder profiles)
    {
        profiles.MapGet("", (IAccess access, PrintProfileService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).SignedIn().WithSummary("List print profiles");
        profiles.MapGet("/{id}", async (string id, HttpContext context, IAccess access, PrintProfileService service, CancellationToken ct) =>
        {
            var profile = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, profile, profile.Version);
        }).SignedIn().WithSummary("Get a print profile and the printers that use it");
        profiles.MapPost("", async (PrintProfileInput input, HttpContext context, IAccess access, PrintProfileService service, CancellationToken ct) =>
        {
            var profile = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/printer-profiles/{profile.Id}", profile, profile.Version);
        }).Require(Permissions.PrintersManageProfiles).WithSummary("Create a print profile");
        profiles.MapPatch("/{id}", async (string id, PrintProfileInput input, HttpContext context, IAccess access, PrintProfileService service, CancellationToken ct) =>
        {
            var profile = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, profile, profile.Version);
        }).Require(Permissions.PrintersManageProfiles).WithSummary("Change a print profile");
        profiles.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, PrintProfileService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).Require(Permissions.PrintersManageProfiles).WithSummary("Delete a print profile that no printer uses");
    }

    private static async Task<EmptyHttpResult> TemplateAsync(HttpContext context, IAccess access, PrinterImport import, ISettings settings, ITexts texts, CancellationToken ct, string format = "csv")
    {
        if (format is not ("csv" or "xlsx")) throw ListRequest.BadParameter("format");
        var language = await ExportStream.LanguageAsync(context, settings);
        if (format == "xlsx")
        {
            var choices = await import.ChoicesAsync(access, language, ct);
            ExportStream.SetAttachment(context, "printers.xlsx");
            context.Response.ContentType = XlsxWriter.ContentType;
            var book = await XlsxWriter.StartAsync(context.Response.BodyWriter.AsStream(leaveOpen: true), texts.Get(language, "printers.nav.list"),
                [.. PrinterImport.Columns.Select(c => new XlsxColumn(texts.Get(language, $"printers.column.{c}"), choices.GetValueOrDefault(c), c is "name" or "address" or "group" or "deviceProfile" or "description" ? 28 : null))], TimeZoneInfo.Utc, ct);
            await book.CompleteAsync();
            return TypedResults.Empty;
        }
        var file = ExportStream.Start(context, "printers.csv", "text/csv; charset=utf-8");
        await file.WriteAsync(Csv.ByteOrderMark + Header(texts, language));
        await file.FlushAsync();
        return TypedResults.Empty;
    }

    private static async Task<EmptyHttpResult> ExportAsync(
        HttpContext context, IAccess access, PrinterService service, PrinterCatalog catalog, Db db, ISettings settings, ITexts texts, Clock clock, string? group, CancellationToken ct, string format = "csv")
    {
        if (format is not "csv") throw ListRequest.BadParameter("format");
        var query = ListRequest.Read(context, "group", "language", "format").Query;
        var language = await ExportStream.LanguageAsync(context, settings);
        var printers = await service.ExportAsync(access, query, group, MaxExport, ct);
        var groups = await db.ReadAsync(r => PrinterGroupTree.NodesAsync(r), ct);
        var options = catalog.Options(language);
        var file = ExportStream.Start(context, $"printers-{clock.Now:yyyy-MM-dd}.csv", "text/csv; charset=utf-8");
        await file.WriteAsync(Csv.ByteOrderMark + Header(texts, language));
        // Ein Verbund lässt sich nicht einlesen: Seine Mitglieder stehen in keiner Spalte.
        foreach (var printer in printers.Where(p => p.Connection != PrinterConnection.Group))
        {
            await file.WriteAsync(Csv.Line(Csv.Separator(language),
                printer.Name, PrinterGroupService.PathText(groups, printer.Group?.Id), texts.Get(language, $"printers.connection.{EnumText.Of(printer.Connection)}"), printer.Address, printer.CertificateSha256,
                options.Languages.FirstOrDefault(l => l.Id == printer.Language)?.Name, printer.DeviceProfile, printer.Dpi.ToString(CultureInfo.InvariantCulture), printer.Manufacturer, printer.Model,
                printer.Location, printer.Description, string.Join(", ", printer.Tags), printer.PrintProfile?.Name, texts.Get(language, printer.Enabled ? "ui.common.yes" : "ui.common.no"), printer.Computer?.Name));
        }
        await file.FlushAsync();
        return TypedResults.Empty;
    }

    private static string Header(ITexts texts, string language) => Csv.Line(Csv.Separator(language), PrinterImport.Columns.Select(c => texts.Get(language, $"printers.column.{c}")));
}
