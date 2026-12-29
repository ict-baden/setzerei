// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Exchange;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Hosting;

namespace Setzerei.Api;

/// <summary>Auswahl von Gegenständen einer Übernahme.</summary>
/// <param name="Ids">Gegenstände.</param>
/// <param name="Include">Mit übernehmen oder auslassen.</param>
public sealed record ImportSelection(IReadOnlyList<string>? Ids, bool Include);

/// <summary>Archive der Ablage und die Übernahme von Beständen.</summary>
internal sealed class ImportApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        api.MapPost("/library/export", async (ArchiveRequest input, HttpContext context, IAccess access, ArchiveService service, CancellationToken ct) =>
        {
            if (input.FolderIds is null || input.FileIds is null || input.FolderIds.Concat(input.FileIds).Any(string.IsNullOrEmpty)) throw CommonErrors.BadRequest.Error();
            var plan = await service.PlanAsync(access, input, ct);
            ExportStream.SetAttachment(context, plan.Name);
            context.Response.ContentType = "application/zip";
            await service.WriteAsync(plan, context.Response.BodyWriter.AsStream(leaveOpen: true), ct);
            return TypedResults.Empty;
        }).WithTags("Library").Require(Permissions.LibraryImport).WithSummary("Export folders and files as a ZIP archive with index, revisions and properties");

        var imports = api.MapGroup("/imports").WithTags("Imports").Require(Permissions.LibraryImport);
        imports.MapGet("", (IAccess access, ImportService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List imports, newest first");
        imports.MapPost("", async (ImportCreate input, HttpContext context, IAccess access, ImportService service, CancellationToken ct) =>
        {
            var created = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/imports/{created.Id}", created, created.Version);
        }).WithSummary("Start an import: upload files afterwards, or name an approved folder on the server that is read and checked at once");
        imports.MapGet("/folders", async (IAccess access, ImportService service, CancellationToken ct) => new ItemList<ImportRoot>(await service.RootsAsync(access, ct))).WithSummary("Folders on the server that may be imported from");
        imports.MapGet("/folders/browse", async (string root, string? path, IAccess access, ImportService service, CancellationToken ct) => new ItemList<ImportPlace>(await service.PlacesAsync(access, root, path, ct)))
            .WithSummary("Subfolders and ZIP archives of an approved folder");
        imports.MapPost("/bulk", (BulkRequest input, IAccess access, ImportService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).WithSummary("Delete several imports with their reports; imported files stay");
        imports.MapGet("/{id}", async (string id, HttpContext context, IAccess access, ImportService service, CancellationToken ct) => Ok(context, await service.GetAsync(access, id, ct))).WithSummary("Get an import with the summary of its check");
        imports.MapPatch("/{id}", async (string id, ImportChange input, HttpContext context, IAccess access, ImportService service, CancellationToken ct) => Ok(context, await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct)))
            .WithSummary("Change name and options; another target folder or other parts start a new check");
        imports.MapDelete("/{id}", async (string id, IAccess access, ImportService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Discard an import with its report; imported files stay");
        imports.MapPut("/{id}/files", async (string id, string path, HttpContext context, IAccess access, ImportService service, CancellationToken ct) =>
            Ok(context, await service.UploadAsync(access, id, path is { Length: > 0 } ? path : throw ListRequest.BadParameter("path"), context.Request.Body, ct))).LargeBody().WithSummary("Add a file by its relative path; the body is its content, a ZIP archive is unpacked");
        imports.MapPost("/{id}/check", async (string id, HttpContext context, IAccess access, ImportService service, CancellationToken ct) => Accepted(context, await service.CheckAsync(access, id, ct))).WithSummary("Check everything that was added, in the background");
        imports.MapPost("/{id}/start", async (string id, HttpContext context, IAccess access, ImportService service, CancellationToken ct) => Accepted(context, await service.StartAsync(access, id, Versions.Required(context), ct)))
            .WithSummary("Import in the background, or continue an import that stopped");
        imports.MapPost("/{id}/cancel", async (string id, HttpContext context, IAccess access, ImportService service, CancellationToken ct) => Accepted(context, await service.CancelAsync(access, id, ct))).WithSummary("Stop; what is imported stays, and the import can be continued");
        imports.MapPost("/{id}/selection", async (string id, ImportSelection input, HttpContext context, IAccess access, ImportService service, CancellationToken ct) =>
            Ok(context, await service.SelectAsync(access, id, new IdList { Ids = input.Ids }.Checked(), input.Include, ct))).WithSummary("Leave items out or take them in again");
        imports.MapGet("/{id}/items", (string id, IAccess access, ImportService service, ListRequest list, CancellationToken ct) => service.EntriesAsync(access, id, list.Query, ct)).WithSummary("Items of an import with findings and results");
        imports.MapGet("/{id}/items/export", (string id, HttpContext context, IAccess access, ImportService service, CancellationToken ct) =>
            ExportFile.WriteAsync(context, "import-report", Columns, (query, _, write) => service.ExportAsync(access, id, query, write, ct))).WithSummary("Export the report as CSV, XLSX or JSON lines");
    }

    private static IReadOnlyList<ExportColumn<ImportEntryItem>> Columns(ExportTexts texts) =>
    [
        new("exchange.items.kind", i => texts.Of("exchange.import.kind.", EnumText.Of(i.Kind))),
        new("exchange.items.path", i => i.Path),
        new("exchange.items.size", i => i.Size),
        new("exchange.items.state", i => texts.Of("exchange.import.itemState.", EnumText.Of(i.State))),
        new("exchange.items.severity", i => texts.Of("exchange.import.severity.", EnumText.Of(i.Severity))),
        new("exchange.items.findings", i => string.Join(" | ", i.Issues.Select(f => texts.Get(f.Key, f.Args)))),
        new("exchange.items.paths", i => string.Join(" | ", i.Paths.Select(p => $"{p.From} -> {p.To}"))),
        new("exchange.items.versions", i => i.Versions),
        new("exchange.items.outcome", i => i.Outcome is { } outcome ? texts.Of("exchange.import.outcome.", EnumText.Of(outcome)) : null),
        new("exchange.items.error", i => texts.Error(i.Error)),
    ];

    private static IResult Ok(HttpContext context, ImportItem item) => Versions.Ok(context, item, item.Version);

    private static IResult Accepted(HttpContext context, ImportItem item)
    {
        Versions.Ok(context, item, item.Version); // setzt die Fassung in den Kopf
        return TypedResults.Accepted($"/api/v1/imports/{item.Id}", item);
    }
}
