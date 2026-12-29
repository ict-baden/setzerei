// SPDX-License-Identifier: MIT
using System.Net.Mime;
using System.Text;
using Setzerei.Core;
using Setzerei.Core.Automation;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Hosting;

namespace Setzerei.Api;

/// <summary>Aktivieren: Fassung und Betriebsart.</summary>
/// <param name="Version">Fassung, die der Handelnde gesehen hat.</param>
/// <param name="Trial">Im Probebetrieb starten.</param>
public sealed record ActivateRequest(int? Version, bool Trial);

/// <summary>Starten.</summary>
/// <param name="Trial">Im Probebetrieb.</param>
public sealed record StartRequest(bool Trial);

/// <summary>Fassung, auf der eine Änderung beruht.</summary>
/// <param name="Version">Fassung.</param>
public sealed record VersionRequest(int? Version);

/// <summary>Kopieren.</summary>
/// <param name="Name">Name der Kopie.</param>
public sealed record CopyRequest(string? Name);

/// <summary>Quelle ausprobieren.</summary>
/// <param name="AutomationId">Automatik, zu der der Entwurf gehört.</param>
/// <param name="Definition">Entwurf.</param>
/// <param name="Password">Neues Kennwort des Postfachs.</param>
public sealed record SourceTestRequest(string? AutomationId, AutomationDefinition? Definition, string? Password);

/// <summary>Automatiken, ihre Ausführungen und der HTTP-Eingang.</summary>
internal sealed class AutomationApi : IApiModule
{
    /// <summary>So viele Angaben nimmt der Eingang aus der Adresse.</summary>
    private const int MaxExtra = 50;

    public void Map(IEndpointRouteBuilder api)
    {
        MapAutomations(api.MapGroup("/automations").WithTags("Automations").Require(Permissions.AutomationManage).AddEndpointFilter(RequestLanguage.Apply));
        MapRuns(api.MapGroup("/automation-runs").WithTags("Automation runs").Require(Permissions.AutomationView));
        api.MapPost("/inputs/{id}", ReceiveAsync).WithTags("Automation inputs").Anonymous().Except(EndpointExceptionKind.OwnKey).LargeBody()
            .WithSummary("Send an input to an automation with an HTTP source; authenticate with the key of the automation");
    }

    private static void MapAutomations(RouteGroupBuilder automations)
    {
        automations.MapGet("", (IAccess access, AutomationService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct))
            .Require(Permissions.AutomationView).WithSummary("List automations with state and counters");
        automations.MapGet("/options", (IAccess access, AutomationService service, CancellationToken ct) => service.OptionsAsync(access, ct)).WithSummary("Folders, ports, connections, accounts and targets an automation can use");
        automations.MapGet("/{id}", async (string id, HttpContext context, IAccess access, AutomationService service, CancellationToken ct) => Ok(context, await service.GetAsync(access, id, ct)))
            .Require(Permissions.AutomationView).WithSummary("Get an automation with draft, active version and what is missing before it can be activated");
        automations.MapPost("", async (AutomationInput input, HttpContext context, IAccess access, AutomationService service, CancellationToken ct) => Created(context, await service.CreateAsync(access, input, ct)))
            .WithSummary("Create an automation as a draft");
        automations.MapPatch("/{id}", async (string id, AutomationInput input, HttpContext context, IAccess access, AutomationService service, CancellationToken ct) =>
            Ok(context, await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct))).WithSummary("Change the draft; what is active stays as it is");
        automations.MapDelete("/{id}", async (string id, bool? leaveFiles, HttpContext context, IAccess access, AutomationService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), leaveFiles ?? false, ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a stopped automation with its runs; waiting files go back to the watched folder");

        automations.MapPost("/{id}/activate", async (string id, ActivateRequest input, HttpContext context, IAccess access, AutomationService service, CancellationToken ct) =>
            Ok(context, await service.ActivateAsync(access, id, Versions.Required(context, input.Version), input.Trial, ct))).WithSummary("Make the draft the active version and start");
        automations.MapPost("/{id}/start", async (string id, StartRequest input, HttpContext context, IAccess access, AutomationService service, CancellationToken ct) => Ok(context, await service.StartAsync(access, id, input.Trial, ct)))
            .Require(Permissions.AutomationControl).WithSummary("Start the active version, or switch between production and trial");
        automations.MapPost("/{id}/stop", async (string id, HttpContext context, IAccess access, AutomationService service, CancellationToken ct) => Ok(context, await service.StopAsync(access, id, ct)))
            .Require(Permissions.AutomationControl).WithSummary("Stop: nothing new is accepted, jobs at the printer are finished");
        automations.MapPost("/{id}/acknowledge", async (string id, HttpContext context, IAccess access, AutomationService service, CancellationToken ct) => Ok(context, await service.AcknowledgeAsync(access, id, ct)))
            .Require(Permissions.AutomationControl).WithSummary("Reset the error counter");
        automations.MapPost("/{id}/discard", async (string id, VersionRequest input, HttpContext context, IAccess access, AutomationService service, CancellationToken ct) =>
            Ok(context, await service.DiscardAsync(access, id, Versions.Required(context, input.Version), ct))).WithSummary("Discard changes of the draft");
        automations.MapPost("/{id}/copy", async (string id, CopyRequest input, HttpContext context, IAccess access, AutomationService service, CancellationToken ct) => Created(context, await service.CopyAsync(access, id, input.Name, ct)))
            .WithSummary("Copy as a new draft, without password and key");
        automations.MapPost("/{id}/key", (string id, InputKeyRenewal? input, IAccess access, AutomationService service, CancellationToken ct) => service.RenewKeyAsync(access, id, input?.GraceHours ?? 0, ct))
            .WithSummary("Create a new key for the HTTP source; the old one stops working at once or after graceHours");
        automations.MapGet("/{id}/versions", async (string id, IAccess access, AutomationService service, CancellationToken ct) => new ItemList<AutomationVersion>(await service.VersionsAsync(access, id, ct)))
            .Require(Permissions.AutomationView).WithSummary("Activated versions, newest first");
        automations.MapPost("/{id}/versions/{number:int}/restore", async (string id, int number, VersionRequest input, HttpContext context, IAccess access, AutomationService service, CancellationToken ct) =>
            Ok(context, await service.RestoreAsync(access, id, number, Versions.Required(context, input.Version), ct))).WithSummary("Copy an earlier version into the draft");
        automations.MapPut("/{id}/sample", async (string id, string? name, HttpContext context, IAccess access, AutomationService service, CancellationToken ct) =>
        {
            await service.SetSampleAsync(access, id, name, await ReadAsync(context, AutomationService.MaxSampleBytes, ct), ct);
            return TypedResults.NoContent();
        }).LargeBody().WithSummary("Store a sample input for the preview; the body is the file");
        automations.MapGet("/{id}/sample", async (string id, HttpContext context, IAccess access, AutomationService service, CancellationToken ct) =>
        {
            var (name, bytes) = await service.SampleAsync(access, id, ct);
            return Download(context, name ?? "sample", bytes);
        }).WithSummary("Download the sample input");
        automations.MapPost("/bulk", (BulkRequest input, IAccess access, AutomationService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).Require(Permissions.AutomationManage, Permissions.AutomationControl).WithSummary("Start, stop, acknowledge or delete several automations");

        automations.MapPost("/preview", (AutomationPreviewRequest input, IAccess access, PreviewService service, CancellationToken ct) => service.PreviewAsync(access, input, ct))
            .LargeBody().WithSummary("Read a sample with a draft: fields, records and the print jobs that would result; prints nothing");
        automations.MapPost("/preview/label", async (AutomationPreviewRequest input, int? maxSize, HttpContext context, IAccess access, PreviewService service, CancellationToken ct) =>
        {
            var image = await service.LabelAsync(access, input, maxSize ?? 1200, ct);
            context.Response.Headers.CacheControl = "private, no-store";
            return TypedResults.File(image.Png, "image/png");
        }).LargeBody().WithSummary("Finished label of a print job from the preview, as PNG");
        automations.MapPost("/suggest", (AutomationPreviewRequest input, IAccess access, PreviewService service, CancellationToken ct) => service.SuggestAsync(access, input, ct))
            .LargeBody().WithSummary("Suggest the format of a sample");
        automations.MapPost("/test-source", (SourceTestRequest input, IAccess access, PreviewService service, CancellationToken ct) =>
            service.TestSourceAsync(access, new AutomationPreviewRequest { AutomationId = input.AutomationId, Definition = input.Definition }, input.Password, ct)).WithSummary("Check whether a source is reachable and fetch a sample without changing anything");
    }

    private static void MapRuns(RouteGroupBuilder runs)
    {
        runs.MapGet("", (IAccess access, RunService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List runs, newest first");
        runs.MapGet("/{id}", (string id, IAccess access, RunService service, CancellationToken ct) => service.GetAsync(access, id, ct)).WithSummary("Get a run with print jobs, values and replies");
        runs.MapGet("/{id}/input", async (string id, HttpContext context, IAccess access, RunService service, CancellationToken ct) =>
        {
            var (name, bytes) = await service.InputAsync(access, id, ct);
            return Download(context, name, bytes);
        }).WithSummary("Download the input");
        runs.MapPost("/{id}/repeat", async (string id, IAccess access, RunService service, CancellationToken ct) =>
        {
            var run = await service.RepeatAsync(access, id, ct);
            return TypedResults.Created($"/api/v1/automation-runs/{run.Id}", run);
        }).Require(Permissions.AutomationControl).WithSummary("Process the input again with the active version; prints again");
        runs.MapPost("/{id}/cancel", async (string id, IAccess access, RunService service, CancellationToken ct) =>
        {
            await service.CancelAsync(access, id, ct);
            return TypedResults.NoContent();
        }).Require(Permissions.AutomationControl).WithSummary("Cancel a waiting run");
        runs.MapPost("/bulk", (BulkRequest input, IAccess access, RunService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).Require(Permissions.AutomationControl).WithSummary("Repeat or cancel several runs");
    }

    /// <summary>Nimmt eine Eingabe an. Erst der Schlüssel, dann der Inhalt: Fremde können dem Server keine Megabytes unterschieben.</summary>
    private static async Task<IResult> ReceiveAsync(string id, HttpContext context, InboundService service, CancellationToken ct)
    {
        var key = KeyOf(context.Request);
        var address = RequestConnection.Address(context);
        var limit = await service.AuthorizeAsync(id, key, address, ct);
        if (context.Request.Query.Count > MaxExtra) throw CommonErrors.BadRequest.Error();
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in context.Request.Query)
        {
            if (name.Length is 0 or > 100 || values.ToString() is not { Length: <= 4000 } value) throw CommonErrors.BadRequest.With(("name", name.Length > 100 ? name[..100] : name));
            query[name] = value;
        }
        var answer = await service.ReceiveAsync(new HttpInput
        {
            AutomationId = id, Key = key, Address = address, Bytes = await ReadAsync(context, limit, ct), Name = query.GetValueOrDefault("fileName"), Query = query, IdempotencyKey = PrintingApi.Key(context),
        }, ct);
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Text(answer.Text, answer.IsJson ? MediaTypeNames.Application.Json : MediaTypeNames.Text.Plain, Encoding.UTF8, answer.Status);
    }

    /// <summary>Schlüssel aus <c>Authorization: Bearer</c> oder <c>X-Api-Key</c>; nie aus der Adresse, die in Protokollen landet.</summary>
    internal static string? KeyOf(HttpRequest request) =>
        request.Headers.Authorization is [{ } authorization, ..] && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..].Trim() : request.Headers["X-Api-Key"] is [{ Length: > 0 } key, ..] ? key.Trim() : null;

    private static async Task<byte[]> ReadAsync(HttpContext context, long max, CancellationToken ct)
    {
        ApiException TooLarge(long length) => AutomationErrors.InputTooLarge.With(("megabytes", Math.Round(length / 1048576.0, 1)), ("max", max / 1048576));
        if (context.Request.ContentLength > max) throw TooLarge(context.Request.ContentLength.Value);
        using var content = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await context.Request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (content.Length + read > max) throw TooLarge(content.Length + read);
            content.Write(buffer, 0, read);
        }
        return content.ToArray();
    }

    /// <summary>Immer als Datei: Eine Eingabe kann HTML sein und darf nicht im Namen des Servers erscheinen.</summary>
    private static IResult Download(HttpContext context, string name, byte[] bytes)
    {
        ExportStream.SetAttachment(context, name);
        return TypedResults.Bytes(bytes, MediaTypeNames.Application.Octet);
    }

    private static IResult Ok(HttpContext context, AutomationDetail automation) => Versions.Ok(context, automation, automation.Version);

    private static IResult Created(HttpContext context, AutomationDetail automation) => Versions.Created(context, $"/automations/{automation.Id}", automation, automation.Version);
}
