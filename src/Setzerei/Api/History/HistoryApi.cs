// SPDX-License-Identifier: MIT
using System.Globalization;
using Microsoft.AspNetCore.Http.HttpResults;
using Setzerei.Core;
using Setzerei.Core.History;
using Setzerei.Core.Operations;
using Setzerei.Core.Reports;
using Setzerei.Core.Security;

namespace Setzerei.Api;

/// <summary>Druckverlauf, Ereignisse, Gesamtansicht, gespeicherte Ansichten, Meldungen von Programmen, Aufbewahrung und Archiv.</summary>
internal sealed class HistoryApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var history = api.MapGroup("/history").WithTags("History");
        MapJobs(history.MapGroup("/jobs").Require(Permissions.HistoryViewOwn));
        MapEvents(history.MapGroup("/events").Require(Permissions.HistoryViewAlerts));
        history.MapGet("/activities", (IAccess access, ActivityHistory service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct))
            .Require(Permissions.HistoryViewOwn, Permissions.HistoryViewAlerts, Permissions.AuditView).WithSummary("Print jobs, events and audit entries in one timeline");
        history.MapPost("/reports", async (ClientReportBatch input, IAccess access, ClientReports service, CancellationToken ct) =>
        {
            var checks = new Validation();
            if (input.Items is null or { Count: 0 }) checks.Add("items", "common.required");
            else if (input.Items.Count > ClientReports.MaxItems) checks.Add("items", "common.tooMany", ("max", ClientReports.MaxItems));
            checks.ThrowIfInvalid();
            return new ItemList<ClientReportResult>(await service.AcceptAsync(access, input.Items!, ct));
        }).Require(Permissions.ClientConnect).LargeBody().WithSummary("Report print jobs and log entries of a client; safe to repeat");
        MapViews(history.MapGroup("/views").SignedIn());
        MapArchives(history.MapGroup("/archives").Require(Permissions.OperationsArchive));
        history.MapPost("/retention/preview", (RetentionInput input, IAccess access, Retention service, CancellationToken ct) => service.PreviewAsync(access, input.Value, ct))
            .Require(Permissions.OperationsArchive).WithSummary("How many entries are stored and how many the given periods would remove");
    }

    private static void MapJobs(RouteGroupBuilder jobs)
    {
        jobs.MapGet("", (IAccess access, JobHistory service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List printed jobs, newest first");
        jobs.MapGet("/facets/{field}", async (string field, IAccess access, JobHistory service, ListRequest list, CancellationToken ct) =>
            new ItemList<HistoryFacet>(await service.FacetAsync(access, list.Query, field, ct))).WithSummary("Values that occur in a field, most frequent first");
        jobs.MapGet("/export", (HttpContext context, IAccess access, JobHistory service, CancellationToken ct) =>
            ExportFile.WriteAsync(context, "print-history", JobColumns, (query, format, write) => service.ExportAsync(access, query, format, write, ct)))
            .Require(Permissions.HistoryExport).WithSummary("Export printed jobs as CSV, XLSX or JSON lines");
        jobs.MapGet("/{id}", (string id, IAccess access, JobHistory service, CancellationToken ct) => service.GetAsync(access, id, ct)).WithSummary("Get a print job with its steps and events");
        jobs.MapGet("/{id}/labels", (string id, IAccess access, JobHistory service, CancellationToken ct, int first = 1, int count = 50) => service.LabelsAsync(access, id, first, count, ct))
            .WithSummary("Labels of a job with the printed values, if they were recorded");
        jobs.MapGet("/{id}/labels/{number:int}/preview", async (string id, int number, HttpContext context, IAccess access, JobHistory service, CancellationToken ct, int size = 800) =>
        {
            var image = await service.PreviewAsync(access, id, number, Math.Clamp(size, 100, 2000), ct);
            context.Response.Headers.CacheControl = "private, no-store"; // zeigt gedruckte Werte
            return TypedResults.Bytes(image.Png, "image/png");
        }).WithSummary("Preview of a label with the printed values");
        jobs.MapPost("/{id}/inspections", async (string id, InspectionBatch input, IAccess access, JobHistory service, CancellationToken ct) =>
        {
            if (input.Items is null or { Count: 0 }) throw new Validation().Add("items", "common.required").ToException();
            await service.InspectAsync(access, id, input.Items, ct);
            return TypedResults.NoContent();
        }).Require(Permissions.ClientConnect).WithSummary("Report inspection results for labels");
    }

    private static void MapEvents(RouteGroupBuilder events)
    {
        events.MapGet("", (IAccess access, EventHistory service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List events and errors, newest first");
        events.MapGet("/facets/{field}", async (string field, IAccess access, EventHistory service, ListRequest list, CancellationToken ct) =>
            new ItemList<HistoryFacet>(await service.FacetAsync(access, list.Query, field, ct))).WithSummary("Values that occur in a field, most frequent first");
        events.MapGet("/export", (HttpContext context, IAccess access, EventHistory service, CancellationToken ct) =>
            ExportFile.WriteAsync(context, "events", EventColumns, (query, format, write) => service.ExportAsync(access, query, format, write, ct)))
            .Require(Permissions.HistoryExport).WithSummary("Export events as CSV, XLSX or JSON lines");
        events.MapGet("/{id}", (string id, IAccess access, EventHistory service, CancellationToken ct) => service.GetAsync(access, id, ct)).WithSummary("Get an event with what led to it and what followed");
        events.MapPost("/{id}/resolve", async (string id, ResolveInput input, IAccess access, EventHistory service, CancellationToken ct) =>
        {
            await service.ResolveAsync(access, id, input.Comment, ct);
            return TypedResults.NoContent();
        }).WithSummary("Mark an error as dealt with");
        events.MapPost("/resolve", (ResolveInput input, IAccess access, EventHistory service, CancellationToken ct) =>
            BulkResult.RunAsync(new IdList { Ids = input.Ids }.Checked(), id => service.ResolveAsync(access, id, input.Comment, ct))).WithSummary("Mark several errors as dealt with");
    }

    private static void MapViews(RouteGroupBuilder views)
    {
        views.MapGet("", async (string list, IAccess access, HistoryViews service, CancellationToken ct) => new ItemList<HistoryView>(await service.ListAsync(access, list, ct))).WithSummary("Saved views of a list: own and shared");
        views.MapPost("", async (HistoryViewInput input, HttpContext context, IAccess access, HistoryViews service, CancellationToken ct) =>
        {
            var view = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/history/views/{view.Id}", view, view.Version);
        }).WithSummary("Save a view");
        views.MapPut("/{id}", async (string id, HistoryViewInput input, HttpContext context, IAccess access, HistoryViews service, CancellationToken ct) =>
        {
            var view = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, view, view.Version);
        }).WithSummary("Change a view");
        views.MapDelete("/{id}", async (string id, IAccess access, HistoryViews service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a view");
    }

    private static void MapArchives(RouteGroupBuilder archives)
    {
        archives.MapGet("", (IAccess access, ArchiveService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List archive files");
        archives.MapPost("/run", async (IAccess access, ArchiveService service, CancellationToken ct) =>
        {
            await service.RequestRunAsync(access, ct);
            return TypedResults.Accepted((string?)null);
        }).WithSummary("Apply the retention periods now");
        archives.MapGet("/{id}", (string id, IAccess access, ArchiveService service, CancellationToken ct) => service.GetAsync(access, id, ct)).WithSummary("Get an archive file");
        archives.MapPost("/{id}/load", async (string id, IAccess access, ArchiveService service, CancellationToken ct) =>
        {
            await service.LoadAsync(access, id, ct);
            return TypedResults.Accepted((string?)null);
        }).WithSummary("Bring the entries of an archive back into the history");
        archives.MapPost("/{id}/unload", async (string id, IAccess access, ArchiveService service, CancellationToken ct) =>
        {
            await service.UnloadAsync(access, id, ct);
            return TypedResults.Accepted((string?)null);
        }).WithSummary("Remove the entries again; the file stays");
        archives.MapPost("/{id}/verify", async (string id, IAccess access, ArchiveService service, CancellationToken ct) =>
        {
            await service.VerifyAsync(access, id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Compare an archive file with its checksum");
        archives.MapGet("/{id}/file", async (string id, HttpContext context, IAccess access, ArchiveService service, CancellationToken ct) =>
        {
            var (name, content) = await service.DownloadAsync(access, id, ct);
            ExportStream.SetAttachment(context, name);
            return TypedResults.Stream(content, "application/vnd.sqlite3");
        }).WithSummary("Download an archive file");
        archives.MapDelete("/{id}", async (string id, IAccess access, ArchiveService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete an archive file for good");
    }

    private static IReadOnlyList<ExportColumn<HistoryJob>> JobColumns(ExportTexts texts) =>
    [
        new("history.column.createdAt", j => j.CreatedAt), new("history.column.finishedAt", j => j.FinishedAt), new("history.column.state", j => texts.Of("printing.state.", EnumText.Of(j.State))),
        new("history.column.name", j => j.Name), new("history.column.printer", j => j.Printer.Name), new("history.column.template", j => j.Template?.Name), new("history.column.revision", j => j.Revision),
        new("history.column.labels", j => j.Labels), new("history.column.copies", j => j.Copies), new("history.column.person", j => j.PersonHidden ? texts.Get("history.personHidden") : j.CreatedBy?.Name), new("history.column.onBehalfOf", j => j.OnBehalfOf),
        new("history.column.computer", j => j.Computer), new("history.column.source", j => texts.Of("printing.source.", EnumText.Of(j.Source))), new("history.column.origin", j => j.Origin?.Name),
        new("history.column.material", j => Material(j.Material)), new("history.column.error", j => texts.Error(j.Error)), new("history.column.metadata", j => string.Join("; ", j.Metadata.Select(m => $"{m.Key}={m.Value}"))),
        new("history.column.id", j => j.Id),
    ];

    private static IReadOnlyList<ExportColumn<HistoryEvent>> EventColumns(ExportTexts texts) =>
    [
        new("history.column.at", e => e.At), new("history.column.severity", e => texts.Of("history.severity.", EnumText.Of(e.Severity))), new("history.column.message", e => Message(texts, e)), new("history.column.error", e => texts.Error(e.Error)),
        new("history.column.detail", e => e.Detail), new("history.column.source", e => texts.Of("history.source.", e.Source)), new("history.column.type", e => e.Type), new("history.column.printer", e => e.Printer?.Name),
        new("history.column.template", e => e.File?.Name), new("history.column.person", e => e.PersonHidden ? texts.Get("history.personHidden") : e.Actor?.Name), new("history.column.computer", e => e.Computer),
        new("history.column.status", e => texts.Of("history.status.", EnumText.Of(e.Status))), new("history.column.resolvedAt", e => e.ResolvedAt), new("history.column.resolvedBy", e => e.ResolvedBy?.Name),
        new("history.column.comment", e => e.ResolvedComment), new("history.column.job", e => e.JobId), new("history.column.id", e => e.Id),
    ];

    private static string Message(ExportTexts texts, HistoryEvent e) => e.Message ?? (texts.Of("event.", e.Type) is { } text && text != e.Type ? texts.Get($"event.{e.Type}", e.Args) : e.Type);

    internal static string? Material(HistoryMaterial? material) => material is null ? null : string.Create(CultureInfo.InvariantCulture, $"{material.WidthMm:0.#} x {(material.HeightMm is { } height ? height.ToString("0.#", CultureInfo.InvariantCulture) : "?")} mm{(material.StockNumber is { } stock ? $" ({stock})" : "")}");
}

/// <summary>Meldungen eines Programms.</summary>
internal sealed record ClientReportBatch(IReadOnlyList<ClientReport>? Items);

/// <summary>Geplante Fristen.</summary>
internal sealed record RetentionInput(HistoryRetentionSettings? Value);

/// <summary>Prüfergebnisse.</summary>
internal sealed record InspectionBatch(IReadOnlyList<InspectionInput>? Items);

/// <summary>Erledigen mit Anmerkung.</summary>
internal sealed record ResolveInput(string? Comment = null, IReadOnlyList<string>? Ids = null);
