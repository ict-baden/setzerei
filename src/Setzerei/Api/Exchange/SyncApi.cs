// SPDX-License-Identifier: MIT
using System.Net.Mime;
using Setzerei.Core;
using Setzerei.Core.Exchange;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Hosting;

namespace Setzerei.Api;

/// <summary>Entscheidungen zu einer Vorschau.</summary>
/// <param name="Items">Gegenstand und Entscheidung.</param>
public sealed record SyncDecisionsRequest(IReadOnlyList<SyncDecisionInput>? Items);

/// <summary>Zuordnungen.</summary>
/// <param name="Items">Gegenstand der Quelle und sein Gegenstück hier.</param>
public sealed record MappingsRequest(IReadOnlyList<MappingInput>? Items);

/// <summary>Kennung dieses Servers im Abgleich.</summary>
/// <param name="Id">Kennung.</param>
public sealed record SyncInstance(string Id);

/// <summary>Abgleich zwischen zwei Servern: Zugänge für andere, eigene Quellen, Läufe und das Verzeichnis, aus dem andere holen.</summary>
internal sealed class SyncApi : IApiModule
{
    private const int MaxDecisions = 5000;

    public void Map(IEndpointRouteBuilder api)
    {
        var sync = api.MapGroup("/sync").WithTags("Sync").Require(Permissions.OperationsSync);
        MapPartners(sync.MapGroup("/partners"));
        MapSources(sync.MapGroup("/sources"));
        MapRuns(sync.MapGroup("/runs"));
        sync.MapGet("/instance", async (IAccess access, SourceService service, CancellationToken ct) => new SyncInstance(await service.InstanceAsync(access, ct))).WithSummary("Identity of this server when syncing");
        sync.MapPost("/instance/renew", async (IAccess access, SourceService service, CancellationToken ct) => new SyncInstance(await service.RenewInstanceAsync(access, ct)))
            .WithSummary("Give a server that was copied from a backup its own identity");

        var feed = api.MapGroup("/sync/feed").WithTags("Sync feed").Anonymous().Except(EndpointExceptionKind.OwnKey);
        feed.MapGet("/hello", async (HttpContext context, PartnerService partners, FeedService service, CancellationToken ct) => await service.HelloAsync(await PartnerAsync(context, partners, ct), ct))
            .WithSummary("Who this server is and what the key shows; authenticate with a sync key");
        feed.MapGet("/manifest", async (HttpContext context, PartnerService partners, FeedService service, CancellationToken ct) => await service.ManifestAsync(await PartnerAsync(context, partners, ct), ct))
            .WithSummary("Released files, folders and objects the key shows; authenticate with a sync key");
        feed.MapGet("/content/{sha256}", async (string sha256, HttpContext context, PartnerService partners, FeedService service, CancellationToken ct) =>
            TypedResults.Bytes(await service.ContentAsync(await PartnerAsync(context, partners, ct), sha256, ct), MediaTypeNames.Application.Octet)).WithSummary("Content of a released file by its checksum; authenticate with a sync key");
        api.MapGet("/library/files/{id}/origin", (string id, IAccess access, SyncService service, CancellationToken ct) => service.OriginAsync(access, id, ct)).WithTags("Library").SignedIn()
            .WithSummary("Where a file and its revisions came from, and who released them there");
    }

    private static void MapPartners(RouteGroupBuilder partners)
    {
        partners.MapGet("", (IAccess access, PartnerService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List servers that may fetch from here");
        partners.MapGet("/{id}", async (string id, HttpContext context, IAccess access, PartnerService service, CancellationToken ct) => Ok(context, await service.GetAsync(access, id, ct))).WithSummary("Get a partner");
        partners.MapPost("", async (PartnerInput input, HttpContext context, IAccess access, PartnerService service, CancellationToken ct) =>
        {
            var created = await service.CreateAsync(access, input, ct);
            NoStore(context);
            return TypedResults.Created($"/api/v1/sync/partners/{created.Partner.Id}", created);
        }).WithSummary("Create a partner; the key is shown once");
        partners.MapPatch("/{id}", async (string id, PartnerInput input, HttpContext context, IAccess access, PartnerService service, CancellationToken ct) => Ok(context, await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct)))
            .WithSummary("Change what a partner may fetch");
        partners.MapPost("/{id}/key", async (string id, HttpContext context, IAccess access, PartnerService service, CancellationToken ct) =>
        {
            NoStore(context);
            return await service.RenewKeyAsync(access, id, ct);
        }).WithSummary("Replace the key; the old one stops working at once");
        partners.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, PartnerService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Revoke a partner; what it already fetched stays there");
        partners.MapPost("/bulk", (BulkRequest input, IAccess access, PartnerService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).WithSummary("Enable, disable or delete several partners");
    }

    private static void MapSources(RouteGroupBuilder sources)
    {
        sources.MapGet("", (IAccess access, SourceService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List servers this one fetches from");
        sources.MapPost("/probe", (SourceProbeInput input, IAccess access, SourceService service, CancellationToken ct) => service.ProbeAsync(access, input, ct)).WithSummary("Ask a server what the key shows, without storing anything");
        sources.MapGet("/{id}", async (string id, HttpContext context, IAccess access, SourceService service, CancellationToken ct) => Ok(context, await service.GetAsync(access, id, ct))).WithSummary("Get a source");
        sources.MapPost("", async (SourceInput input, HttpContext context, IAccess access, SourceService service, CancellationToken ct) => Created(context, await service.CreateAsync(access, input, ct))).WithSummary("Add a source");
        sources.MapPatch("/{id}", async (string id, SourceInput input, HttpContext context, IAccess access, SourceService service, CancellationToken ct) => Ok(context, await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct)))
            .WithSummary("Change a source");
        sources.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, SourceService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Remove a source; files stay and are no longer write-protected");
        sources.MapPost("/bulk", (BulkRequest input, IAccess access, SourceService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).WithSummary("Enable, disable or delete several sources");
        sources.MapPost("/{id}/preview", async (string id, IAccess access, SyncService service, CancellationToken ct) =>
        {
            var run = await service.PreviewAsync(access, id, ct);
            return TypedResults.Accepted($"/api/v1/sync/runs/{run.Id}", run);
        }).WithSummary("Compare with the source in the background; the run is ready for review when its state is ready");
        sources.MapGet("/{id}/mappings", async (string id, IAccess access, SourceService service, CancellationToken ct) => new ItemList<MappingItem>(await service.MappingsAsync(access, id, ct)))
            .WithSummary("Printers, groups, connections and others the source refers to, and what stands for them here");
        sources.MapPut("/{id}/mappings", async (string id, MappingsRequest input, IAccess access, SourceService service, SyncService runs, CancellationToken ct) =>
        {
            var result = await service.SetMappingsAsync(access, id, input.Items ?? [], ct);
            await runs.RemapAsync(id, ct);
            return new ItemList<MappingItem>(result);
        }).WithSummary("Assign printers, groups, connections and others");
    }

    private static void MapRuns(RouteGroupBuilder runs)
    {
        runs.MapGet("", (IAccess access, SyncService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List sync runs, newest first");
        runs.MapGet("/{id}", (string id, IAccess access, SyncService service, CancellationToken ct) => service.GetAsync(access, id, ct)).WithSummary("Get a run with its counters");
        runs.MapGet("/{id}/items", (string id, IAccess access, SyncService service, ListRequest list, CancellationToken ct) => service.EntriesAsync(access, id, list.Query, ct)).WithSummary("What a run changes or changed, with conflicts and errors");
        runs.MapPut("/{id}/decisions", (string id, SyncDecisionsRequest input, IAccess access, SyncService service, CancellationToken ct) =>
        {
            if (input.Items is not { Count: > 0 and <= MaxDecisions } items || items.Any(i => i is null || string.IsNullOrEmpty(i.Id)) || items.DistinctBy(i => i.Id).Count() != items.Count) throw CommonErrors.BadRequest.Error();
            return service.DecideAsync(access, id, items, ct);
        }).WithSummary("Decide conflicts of a preview: take, keep or rename; null takes a decision back");
        runs.MapPost("/{id}/start", (string id, IAccess access, SyncService service, CancellationToken ct) => service.StartAsync(access, id, ct)).WithSummary("Apply a preview in the background");
        runs.MapPost("/{id}/cancel", (string id, IAccess access, SyncService service, CancellationToken ct) => service.CancelAsync(access, id, ct)).WithSummary("Stop after the current item; what was applied stays");
        runs.MapPost("/{id}/resume", (string id, IAccess access, SyncService service, CancellationToken ct) => service.ResumeAsync(access, id, ct)).WithSummary("Continue an interrupted run and try failed items again");
    }

    private static Task<PartnerRow> PartnerAsync(HttpContext context, PartnerService partners, CancellationToken ct)
    {
        NoStore(context);
        var name = context.Request.Headers["X-Setzerei-Name"] is [{ Length: > 0 and <= 600 } text, ..] ? Uri.UnescapeDataString(text) : null;
        return partners.AuthenticateAsync(AutomationApi.KeyOf(context.Request), RequestConnection.Address(context), name, ct);
    }

    private static void NoStore(HttpContext context) => context.Response.Headers.CacheControl = "no-store";

    private static IResult Ok(HttpContext context, PartnerItem item) => Versions.Ok(context, item, item.Version);

    private static IResult Ok(HttpContext context, SourceItem item) => Versions.Ok(context, item, item.Version);

    private static IResult Created(HttpContext context, SourceItem item) => Versions.Created(context, $"/sync/sources/{item.Id}", item, item.Version);
}
