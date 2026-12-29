// SPDX-License-Identifier: MIT
using System.Globalization;
using Microsoft.AspNetCore.Http.HttpResults;
using Setzerei.Core;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Api;

/// <summary>Ablage: Ordner, Dateien, Revisionen, Papierkorb.</summary>
internal sealed class LibraryApi : IApiModule
{
    private const string Root = "root";

    public void Map(IEndpointRouteBuilder api)
    {
        var library = api.MapGroup("/library").WithTags("Library").SignedIn();
        // Meldungen über den Aufbau von Vorlagen kommen von Plakette und sollen in der Sprache der Anfrage sein.
        library.AddEndpointFilter(async (context, next) =>
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(ExportStream.RequestLanguage(context.HttpContext) ?? "en");
            return await next(context);
        });
        library.MapGet("/info", (IAccess access, LibraryOverview overview, CancellationToken ct) => overview.InfoAsync(access, ct)).WithSummary("Rules of the library");
        library.MapGet("/usage", (IAccess access, LibraryOverview overview, CancellationToken ct) => overview.UsageAsync(access, ct)).Require(Permissions.OperationsStorage).WithSummary("Storage used by the library");
        library.MapGet("/fonts", (IAccess access, LibraryFonts fonts, CancellationToken ct) => fonts.GetAsync(access, ct)).WithSummary("Fonts the server can use");
        library.MapGet("/tags", async (IAccess access, FileService files, CancellationToken ct) => new ItemList<TagUsage>(await files.TagsAsync(access, ct))).WithSummary("Tags in use");
        library.MapGet("/changes", (IAccess access, LibraryChangeService changes, CancellationToken ct, string? since = null, int limit = 200) =>
            changes.ListAsync(access, since, limit is >= 1 and <= 1000 ? limit : throw ListRequest.BadParameter("limit"), ct)).WithSummary("Changes since a position; without `since` only the current position");
        MapFolders(library.MapGroup("/folders"));
        MapFiles(library.MapGroup("/files"));
        MapSeveral(library);
        MapTrash(library.MapGroup("/trash"));
    }

    private static void MapFolders(RouteGroupBuilder folders)
    {
        folders.MapGet("", (IAccess access, FolderService service, CancellationToken ct) => service.TreeAsync(access, ct)).WithSummary("Visible folders as a flat list, parents first");
        folders.MapGet("/{id}", async (string id, HttpContext context, IAccess access, FolderService service, CancellationToken ct) => Tagged(context, await service.GetAsync(access, id, ct))).WithSummary("Get a folder");
        folders.MapPost("", async (FolderInput input, HttpContext context, IAccess access, FolderService service, CancellationToken ct) =>
        {
            var folder = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/library/folders/{folder.Id}", folder, folder.Version);
        }).WithSummary("Create a folder");
        folders.MapPatch("/{id}", async (string id, FolderInput input, HttpContext context, IAccess access, FolderService service, CancellationToken ct) =>
            Tagged(context, await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct))).WithSummary("Rename or describe a folder");
        folders.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, TrashService trash, CancellationToken ct) =>
        {
            await trash.DeleteFolderAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Move a folder with its contents to the trash");
        folders.MapGet("/{id}/rights", async (string id, IAccess access, RoleService roles, CancellationToken ct) => new ItemList<TargetRole<FolderRight>>(await roles.FolderRolesAsync(access, Folder(id), ct)))
            .Require(Permissions.RolesManage).WithSummary("Rights of all roles on a folder; `root` for the library itself");
        folders.MapPut("/{id}/rights", async (string id, FolderRightsInput input, IAccess access, RoleService roles, CancellationToken ct) =>
        {
            if (input.Roles is null or { Count: 0 or > 200 }) throw new Validation().Add("roles", "common.required").ToException();
            return new ItemList<TargetRole<FolderRight>>(await roles.SetFolderRolesAsync(access, Folder(id), input.Roles, ct));
        }).Require(Permissions.RolesManage).WithSummary("Change the rights of roles on a folder");
    }

    private static void MapFiles(RouteGroupBuilder files)
    {
        files.MapGet("", (HttpContext context, IAccess access, FileService service, CancellationToken ct, string? folder = null, bool deep = false, bool content = false) =>
            service.ListAsync(access, ListRequest.Read(context, "folder", "deep", "content").Query, new FileScope(Folder(folder), deep, content), ct))
            .WithSummary("List files of a folder; `deep` includes subfolders, `content` searches inside templates");
        files.MapGet("/facets/{field}", async (string field, HttpContext context, IAccess access, FileService service, CancellationToken ct, string? folder = null, bool deep = false) =>
            new ItemList<LibraryFacet>(await service.FacetAsync(access, ListRequest.Read(context, "folder", "deep").Query, new FileScope(Folder(folder), deep, false), field, ct)))
            .WithSummary("Values that occur in a field of the files, most frequent first: tag, step, printer, font, barcodeType or variable");
        files.MapPost("", async (HttpContext context, IAccess access, FileService service, CancellationToken ct, string? folder = null, string? path = null, string? name = null, string? conflict = null, string? comment = null) =>
        {
            var how = conflict is null ? UploadConflict.Error : EnumText.TryParse<UploadConflict>(conflict, out var parsed) ? parsed : throw ListRequest.BadParameter("conflict");
            var result = await service.UploadAsync(access, new UploadInput { FolderId = Folder(folder), Path = path, Name = name ?? "", Conflict = how, Comment = comment, Content = await BodyAsync(context) ?? [] }, ct);
            return Versions.Created(context, $"/library/files/{result.File.Id}", result, result.File.Version);
        }).LargeBody().WithSummary("Upload a file; the request body is its content");
        files.MapPost("/example", async (ExampleInput input, HttpContext context, IAccess access, FileService service, ITexts texts, CancellationToken ct) =>
        {
            var language = ProductInfo.MatchLanguage(input.Language) ?? "en";
            var result = await service.UploadAsync(access, new UploadInput
            {
                FolderId = Folder(input.Folder), Name = LibraryExample.Name(texts, language), Conflict = UploadConflict.Rename, Comment = texts.Get(language, "library.example.comment"), Content = LibraryExample.Create(texts, language),
            }, ct);
            return Versions.Created(context, $"/library/files/{result.File.Id}", result, result.File.Version);
        }).WithSummary("Put a small example template into a folder");
        files.MapGet("/find", async (string? path, HttpContext context, IAccess access, FileService service, CancellationToken ct) =>
            Tagged(context, await service.FindAsync(access, path is { Length: > 0 } ? path : throw ListRequest.BadParameter("path"), ct))).WithSummary("Get a file by its path");
        files.MapPost("/bulk", (FileBulk input, IAccess access, FileService service, CancellationToken ct) =>
        {
            var (action, ids) = new BulkRequest { Action = input.Action, Ids = input.Ids }.Checked();
            return service.BulkAsync(access, action, ids, input.Comment, ct);
        }).WithSummary("Check out, check in, discard, release, retire or activate several files");
        files.MapGet("/{id}", async (string id, HttpContext context, IAccess access, FileService service, CancellationToken ct) => Tagged(context, await service.GetAsync(access, id, ct))).WithSummary("Get a file");
        files.MapPatch("/{id}", async (string id, FileInput input, HttpContext context, IAccess access, FileService service, CancellationToken ct) =>
            Tagged(context, await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct))).WithSummary("Rename, describe, tag or retire a file");
        files.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, TrashService trash, CancellationToken ct) =>
        {
            await trash.DeleteFileAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Move a file to the trash");

        files.MapGet("/{id}/content", async (string id, HttpContext context, IAccess access, FileService service, CancellationToken ct, string? revision = null) =>
        {
            var file = await service.ContentAsync(access, id, revision, ct);
            ExportStream.SetAttachment(context, file.Name);
            var tag = $"\"{file.ContentSha256}\"";
            context.Response.Headers.ETag = tag;
            context.Response.Headers.CacheControl = "private, no-cache";
            context.Response.Headers["X-Setzerei-Revision"] = file.Revision;
            return context.Request.Headers.IfNoneMatch.Contains(tag) ? (IResult)TypedResults.StatusCode(StatusCodes.Status304NotModified) : TypedResults.Bytes(file.Bytes, "application/octet-stream");
        }).WithSummary("Download a revision; `working` is the caller's working copy, `If-None-Match` saves the transfer");
        files.MapPut("/{id}/content", async (string id, HttpContext context, IAccess access, FileService service, CancellationToken ct, string? comment = null) =>
            Tagged(context, await service.SaveAsync(access, id, await BodyAsync(context) ?? [], comment, Versions.Optional(context), ct))).LargeBody().WithSummary("Save new content as a revision");
        files.MapGet("/{id}/revisions", async (string id, IAccess access, FileService service, CancellationToken ct) => new ItemList<RevisionItem>(await service.RevisionsAsync(access, id, ct))).WithSummary("Revisions, newest first");
        files.MapGet("/{id}/revisions/{revision}", (string id, string revision, IAccess access, FileService service, CancellationToken ct) => service.RevisionAsync(access, id, revision, ct))
            .WithSummary("One revision: number, `latest`, `published` or id");
        files.MapGet("/{id}/history", async (string id, IAccess access, FileService service, CancellationToken ct, int limit = 100) =>
            new ItemList<FileEvent>(await service.HistoryAsync(access, id, limit is >= 1 and <= 500 ? limit : throw ListRequest.BadParameter("limit"), ct))).WithSummary("What happened to a file, newest first");

        files.MapPost("/{id}/checkout", async (string id, HttpContext context, IAccess access, FileService service, CancellationToken ct) => Tagged(context, await service.CheckOutAsync(access, id, ct))).WithSummary("Check out a file");
        files.MapPut("/{id}/working-copy", async (string id, HttpContext context, IAccess access, FileService service, CancellationToken ct) =>
            Tagged(context, await service.SaveWorkingCopyAsync(access, id, await BodyAsync(context) ?? [], ct))).LargeBody().WithSummary("Save a working copy of a checked-out file");
        files.MapPost("/{id}/checkin", async (string id, HttpContext context, IAccess access, FileService service, CancellationToken ct, string? comment = null) =>
            Tagged(context, await service.CheckInAsync(access, id, await BodyAsync(context), comment, ct))).LargeBody().WithSummary("Check in the request body, or the working copy without one");
        files.MapPost("/{id}/discard", async (string id, HttpContext context, IAccess access, FileService service, CancellationToken ct) => Tagged(context, await service.DiscardAsync(access, id, ct))).WithSummary("Give up a check-out and its working copy");
        files.MapPost("/{id}/release", async (string id, HttpContext context, IAccess access, FileService service, CancellationToken ct) => Tagged(context, await service.ReleaseAsync(access, id, ct))).WithSummary("Release someone else's check-out");
        files.MapPost("/{id}/rollback", async (string id, RollbackInput input, HttpContext context, IAccess access, FileService service, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Revision)) throw new Validation().Add("revision", "common.required").ToException();
            return Tagged(context, await service.RollbackAsync(access, id, input.Revision, input.Comment, ct));
        }).WithSummary("Make an older revision the latest again");

        files.MapGet("/{id}/template", (string id, IAccess access, InspectionService service, CancellationToken ct, string? revision = null) => service.SheetAsync(access, id, revision, ct))
            .WithSummary("Labels, inputs, findings and references of a template");
        files.MapGet("/{id}/preview", async (string id, HttpContext context, IAccess access, InspectionService service, CancellationToken ct, string? revision = null, int? size = null, int label = 0, bool examples = false) =>
            Image(context, await service.PreviewAsync(access, id, revision, new PreviewRequest { Template = null!, LabelIndex = label }, Size(size), examples, ct))).WithSummary("Preview as PNG");
        files.MapPost("/{id}/preview", async (string id, PreviewInput input, HttpContext context, IAccess access, InspectionService service, CancellationToken ct) =>
            Image(context, await service.PreviewAsync(access, id, input.Revision,
                new PreviewRequest { Template = null!, Values = input.Values ?? new Dictionary<string, string>(), LabelIndex = input.Label, Copy = input.Copy, PrinterId = input.PrinterId }, Size(input.Size), false, ct))).WithSummary("Preview with values as PNG");
        files.MapGet("/{id}/compare", (string id, IAccess access, InspectionService service, CancellationToken ct, string? from = null, string? to = null, int label = 0, string? other = null) =>
            service.CompareAsync(access, id, from ?? (other is null ? throw ListRequest.BadParameter("from") : null), to, label, other, ct)).WithSummary("Compare two revisions of a file, or with `other` two files");
    }

    private static void MapSeveral(RouteGroupBuilder library)
    {
        library.MapPost("/report", async (ReportInput input, HttpContext context, IAccess access, ReportService reports, CancellationToken ct, string? format = null) =>
        {
            await ReportFile.WriteAsync(context, access, reports, input, format, ct);
            return TypedResults.Empty;
        }).WithSummary("Report on templates: texts, barcodes, images, variables, revision and approval steps as JSON, XML or CSV");
        library.MapPost("/move", (TransferInput input, IAccess access, TransferService service, CancellationToken ct) => service.MoveAsync(access, Checked(input), ct)).WithSummary("Move files and folders");
        library.MapPost("/copy", (TransferInput input, IAccess access, TransferService service, CancellationToken ct) => service.CopyAsync(access, Checked(input), ct)).WithSummary("Copy files and folders");
        library.MapPost("/delete", (TransferInput input, IAccess access, TrashService trash, CancellationToken ct) =>
        {
            input = Checked(input);
            return trash.DeleteAsync(access, input.FileIds ?? [], input.FolderIds ?? [], ct);
        }).WithSummary("Move files and folders to the trash");
        library.MapPost("/usage", (TransferInput input, IAccess access, UsageService usage, CancellationToken ct) =>
        {
            input = Checked(input);
            return usage.OfLibraryAsync(access, input.FileIds ?? [], input.FolderIds ?? [], ct);
        }).WithSummary("Web applications, automations and data connections that use these files and folders");
        library.MapPost("/downloads", async (TransferInput input, HttpContext context, IAccess access, PackService packs, Clock clock, CancellationToken ct) =>
        {
            input = Checked(input);
            var items = await packs.PlanAsync(access, input.FileIds ?? [], input.FolderIds ?? [], ct);
            ExportStream.SetAttachment(context, string.Create(CultureInfo.InvariantCulture, $"library-{clock.Now:yyyy-MM-dd}.zip"));
            context.Response.ContentType = "application/zip";
            // Das ZIP schreibt seine kurzen Köpfe synchron; der Schreiber der Antwort puffert sie, der Rumpf selbst lehnt sie ab.
            await packs.WriteAsync(items, context.Response.BodyWriter.AsStream(leaveOpen: true), ct);
            return TypedResults.Empty;
        }).WithSummary("Download files and folders as a ZIP archive");
    }

    private static void MapTrash(RouteGroupBuilder trash)
    {
        trash.MapGet("", (IAccess access, TrashService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).Require(Permissions.LibraryTrashView).WithSummary("List the trash, newest first");
        trash.MapPost("/restore", (RestoreInput input, IAccess access, TrashService service, CancellationToken ct) =>
            service.RestoreAsync(access, new IdList { Ids = input.Ids }.Checked(), input.TargetFolderId, ct)).Require(Permissions.LibraryTrashRestore).WithSummary("Restore entries, optionally to another folder");
        trash.MapPost("/purge", (IdList input, IAccess access, TrashService service, CancellationToken ct) => service.PurgeAsync(access, input.Checked(), ct)).Require(Permissions.LibraryTrashPurge).WithSummary("Delete entries for good");
        trash.MapPost("/empty", async (IAccess access, TrashService service, CancellationToken ct) => new Emptied(await service.EmptyAsync(access, ct))).Require(Permissions.LibraryTrashPurge).WithSummary("Empty the trash");
    }

    private static Ok<FolderItem> Tagged(HttpContext context, FolderItem folder) => Versions.Ok(context, folder, folder.Version);

    private static Ok<FileDetail> Tagged(HttpContext context, FileDetail file) => Versions.Ok(context, file, file.Version);

    private static Ok<UploadResult> Tagged(HttpContext context, UploadResult result) => Versions.Ok(context, result, result.File.Version);

    private static string? Folder(string? id) => string.IsNullOrEmpty(id) || id == Root ? null : id;

    private static int? Size(int? size) => size is null or (>= 16 and <= 8192) ? size : throw ListRequest.BadParameter("size");

    private static TransferInput Checked(TransferInput input)
    {
        _ = new BulkRequest { Action = "ids", Ids = [.. input.FileIds ?? [], .. input.FolderIds ?? []] }.Checked();
        return input;
    }

    /// <summary>Bild mit <c>ETag</c>; der Browser darf es behalten, fragt aber jedes Mal nach, denn Rechte können sich ändern.</summary>
    private static IResult Image(HttpContext context, PreviewImage image)
    {
        var tag = $"\"{image.Tag}\"";
        context.Response.Headers.ETag = tag;
        context.Response.Headers.CacheControl = "private, no-cache";
        return context.Request.Headers.IfNoneMatch.Contains(tag) ? TypedResults.StatusCode(StatusCodes.Status304NotModified) : TypedResults.Bytes(image.Png, "image/png");
    }

    /// <summary>Rumpf als Bytes; <c>null</c>, wenn keiner mitkam. Die Größe hat die Pipeline begrenzt.</summary>
    private static async Task<byte[]?> BodyAsync(HttpContext context)
    {
        using var buffer = new MemoryStream((int)Math.Clamp(context.Request.ContentLength ?? 0, 0, 512L * 1024 * 1024));
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
        return buffer.Length == 0 ? null : buffer.Capacity == buffer.Length ? buffer.GetBuffer() : buffer.ToArray();
    }

    /// <summary>Rechte an einem Ordner.</summary>
    internal sealed record FolderRightsInput(IReadOnlyList<TargetRoleInput<FolderRight>>? Roles);

    /// <summary>Wohin die Beispielvorlage kommt und in welcher Sprache sie beschriftet ist.</summary>
    internal sealed record ExampleInput(string? Folder, string? Language);

    /// <summary>Sammelaktion mit Kommentar.</summary>
    internal sealed record FileBulk(string? Action, IReadOnlyList<string>? Ids, string? Comment);

    /// <summary>Zurückholen einer Revision.</summary>
    internal sealed record RollbackInput(string? Revision, string? Comment);

    /// <summary>Vorschau mit Werten.</summary>
    internal sealed record PreviewInput(IReadOnlyDictionary<string, string>? Values, string? Revision, int Label, int Copy, int? Size, string? PrinterId);

    /// <summary>Wiederherstellen; ohne Ziel am alten Ort, <c>null</c> ist die Wurzel.</summary>
    internal sealed record RestoreInput(IReadOnlyList<string>? Ids, Optional<string?> TargetFolderId);

    /// <summary>Zahl endgültig gelöschter Einträge.</summary>
    internal sealed record Emptied(int Count);
}
