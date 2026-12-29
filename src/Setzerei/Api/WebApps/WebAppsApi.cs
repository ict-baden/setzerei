// SPDX-License-Identifier: MIT
using Microsoft.AspNetCore.Http.HttpResults;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Core.WebApps;
using Setzerei.Hosting;

namespace Setzerei.Api;

/// <summary>Web-Anwendungen und Arbeitsplätze verwalten.</summary>
internal sealed class WebAppsApi : IApiModule
{
    /// <inheritdoc/>
    public void Map(IEndpointRouteBuilder api)
    {
        var apps = api.MapGroup("/webapps").WithTags("Web apps");
        apps.MapGet("", (IAccess access, WebAppService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).Require(Permissions.WebAppsView).WithSummary("List web apps");
        apps.MapPost("", async (WebAppInput input, HttpContext context, IAccess access, WebAppService service, CancellationToken ct) =>
        {
            var app = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/webapps/{app.Id}", app, app.Version);
        }).Require(Permissions.WebAppsManage).WithSummary("Create a web app as a draft");
        apps.MapGet("/{id}", async (string id, HttpContext context, IAccess access, WebAppService service, CancellationToken ct) => Answer(context, await service.GetAsync(access, id, ct)))
            .Require(Permissions.WebAppsView).WithSummary("Get a web app with its draft, published state, members and hints");
        apps.MapPatch("/{id}", async (string id, WebAppInput input, HttpContext context, IAccess access, WebAppService service, CancellationToken ct) =>
            Answer(context, await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct))).Require(Permissions.WebAppsManage).WithSummary("Change name, description or draft");
        apps.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, WebAppService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).Require(Permissions.WebAppsManage).WithSummary("Delete a web app");
        apps.MapPost("/{id}/publish", async (string id, HttpContext context, IAccess access, WebAppService service, CancellationToken ct) =>
            Answer(context, await service.PublishAsync(access, id, Versions.Required(context), ct))).Require(Permissions.WebAppsManage).WithSummary("Make the draft effective");
        apps.MapPost("/{id}/withdraw", async (string id, HttpContext context, IAccess access, WebAppService service, CancellationToken ct) =>
            Answer(context, await service.SetEnabledAsync(access, id, false, Versions.Optional(context), ct))).Require(Permissions.WebAppsManage).WithSummary("Withdraw a published web app at once");
        apps.MapPost("/{id}/resume", async (string id, HttpContext context, IAccess access, WebAppService service, CancellationToken ct) =>
            Answer(context, await service.SetEnabledAsync(access, id, true, Versions.Optional(context), ct))).Require(Permissions.WebAppsManage).WithSummary("Offer the last published state again");
        apps.MapPost("/{id}/duplicate", async (string id, WebAppCopy input, HttpContext context, IAccess access, WebAppService service, CancellationToken ct) =>
        {
            var app = await service.DuplicateAsync(access, id, input.Name, ct);
            return Versions.Created(context, $"/webapps/{app.Id}", app, app.Version);
        }).Require(Permissions.WebAppsManage).WithSummary("Copy a web app with its members as a new draft");
        apps.MapPost("/bulk", (BulkRequest input, IAccess access, WebAppService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).Require(Permissions.WebAppsManage).WithSummary("Withdraw, resume or delete several web apps");
        apps.MapGet("/{id}/variables", (string id, IAccess access, WebAppService service, CancellationToken ct) => service.VariablesAsync(access, id, ct))
            .Require(Permissions.WebAppsView).WithSummary("Input fields that occur in the templates of the draft");
        apps.MapPost("/variables", (WebAppSources input, IAccess access, WebAppService service, CancellationToken ct) => service.VariablesAsync(access, input.Sources ?? [], input.Drafts, ct))
            .Require(Permissions.WebAppsManage).WithSummary("Input fields that occur in the given templates and folders");

        apps.MapPut("/{id}/members", async (string id, WebAppMembersInput input, HttpContext context, IAccess access, WebAppService service, CancellationToken ct) =>
            Answer(context, await service.SetMembersAsync(access, id, input, Versions.Required(context, input.Version), ct))).Require(Permissions.WebAppsManage).WithSummary("Set who may use a web app, effective at once");
        apps.MapGet("/roles", async (IAccess access, WebAppService service, CancellationToken ct) => new ItemList<RoleRef>(await service.RolesAsync(access, ct)))
            .Require(Permissions.WebAppsManage).WithSummary("Roles that can be given a web app");
        apps.MapGet("/{id}/effective/{userId}", (string id, string userId, IAccess access, WebAppService service, CancellationToken ct) => service.EffectiveAsync(access, id, userId, ct))
            .Require(Permissions.WebAppsView).WithSummary("What applies to a user: access, printers and values with their origin");
        apps.MapGet("/assignments/{kind}/{memberId}", async (string kind, string memberId, IAccess access, WebAppService service, CancellationToken ct) =>
            new ItemList<WebAppAssignment>(await service.AssignmentsAsync(access, Kind(kind), memberId, ct))).Require(Permissions.WebAppsView).WithSummary("Web apps of a user, group or role");
        apps.MapPut("/assignments/{kind}/{memberId}", async (string kind, string memberId, WebAppAssignInput input, IAccess access, WebAppService service, CancellationToken ct) =>
            new ItemList<WebAppAssignment>(await service.AssignAsync(access, Kind(kind), memberId, input, ct))).Require(Permissions.WebAppsManage).WithSummary("Set in which web apps a user, group or role is listed directly");
        apps.MapGet("/members/export", ExportAsync).Require(Permissions.WebAppsView).WithSummary("Export members of all web apps as CSV in the format of the import");
        apps.MapPost("/members/import/preview", (WebAppMemberImport input, IAccess access, WebAppMemberLists lists, CancellationToken ct) => lists.PreviewAsync(access, input, ct))
            .Require(Permissions.WebAppsManage).LargeBody().WithSummary("Check a CSV file with members without changing anything");
        apps.MapPost("/members/import", (WebAppMemberImport input, IAccess access, WebAppMemberLists lists, CancellationToken ct) => lists.RunAsync(access, input, ct))
            .Require(Permissions.WebAppsManage).LargeBody().WithSummary("Add and change members from a CSV file; nobody is removed");

        apps.MapPost("/data-check", (WebAppDataSource input, IAccess access, WebAppService service, CancellationToken ct) => service.CheckDataAsync(access, input, ct))
            .Require(Permissions.WebAppsManage).WithSummary("Look for values of a column that belong to several different rows");

        MapStations(apps.MapGroup("/stations"));
        MapCodes(apps);
    }

    private static void MapStations(RouteGroupBuilder stations)
    {
        stations.MapGet("", (IAccess access, StationService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).Require(Permissions.WebAppsStations).WithSummary("List stations");
        stations.MapPost("", async (WebAppStationInput input, HttpContext context, IAccess access, StationService service, CancellationToken ct) =>
        {
            var station = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/webapps/stations/{station.Id}", station, station.Version);
        }).Require(Permissions.WebAppsStations).WithSummary("Create a station");
        stations.MapGet("/{id}", async (string id, HttpContext context, IAccess access, StationService service, CancellationToken ct) => Answer(context, await service.GetAsync(access, id, ct)))
            .Require(Permissions.WebAppsStations).WithSummary("Get a station");
        stations.MapPatch("/{id}", async (string id, WebAppStationInput input, HttpContext context, IAccess access, StationService service, CancellationToken ct) =>
            Answer(context, await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct))).Require(Permissions.WebAppsStations).WithSummary("Change a station");
        stations.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, StationService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).Require(Permissions.WebAppsStations).WithSummary("Delete a station; whoever is signed in there is signed out");
        stations.MapPost("/{id}/pairing", (string id, IAccess access, StationService service, CancellationToken ct) => service.StartPairingAsync(access, id, ct))
            .Require(Permissions.WebAppsStations).WithSummary("Issue a pairing code that turns a device into this station, valid for ten minutes");
        stations.MapDelete("/{id}/pairing", async (string id, HttpContext context, IAccess access, StationService service, CancellationToken ct) => Answer(context, await service.UnpairAsync(access, id, ct)))
            .Require(Permissions.WebAppsStations).WithSummary("Disconnect the device of a station");
        stations.MapPost("/{id}/unlock", async (string id, HttpContext context, IAccess access, StationService service, CancellationToken ct) => Answer(context, await service.UnlockAsync(access, id, ct)))
            .Require(Permissions.WebAppsStations).WithSummary("Allow short codes and badges again at a station that is locked after too many wrong ones");
    }

    private static void MapCodes(RouteGroupBuilder apps)
    {
        var codes = apps.MapGroup("/codes/{userId}");
        codes.MapGet("", async (string userId, IAccess access, WebAppCodes service, CancellationToken ct) => new ItemList<WebAppCode>(await service.ListAsync(access, userId, ct)))
            .Require(Permissions.WebAppsStations).WithSummary("Short code and badges of a user, without their values");
        codes.MapPost("/code", (string userId, IAccess access, WebAppCodes service, CancellationToken ct) => service.RenewAsync(access, userId, ct))
            .Require(Permissions.WebAppsStations).WithSummary("Issue a new short code; it is shown only once");
        codes.MapPost("/badges", async (string userId, BadgeInput input, IAccess access, WebAppCodes service, CancellationToken ct) => new ItemList<WebAppCode>(await service.AddBadgeAsync(access, userId, input.Value, input.Label, ct)))
            .Require(Permissions.WebAppsStations).WithSummary("Register a badge by its scanned value");
        codes.MapDelete("/{id}", async (string userId, string id, IAccess access, WebAppCodes service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, userId, id, ct);
            return TypedResults.NoContent();
        }).Require(Permissions.WebAppsStations).WithSummary("Delete a short code or badge");

        apps.MapGet("/my-code", async (IAccess access, WebAppCodes service, CancellationToken ct) => new ItemList<WebAppCode>(await service.ListAsync(access, Me(access), ct))).SignedIn().WithSummary("Own short code and badges, without their values");
        apps.MapPost("/my-code", (IAccess access, WebAppCodes service, CancellationToken ct) => service.RenewAsync(access, Me(access), ct)).SignedIn().WithSummary("Issue a new short code for oneself; it is shown only once");
    }

    private static string Me(IAccess access) => access.Actor.UserId ?? throw SecurityErrors.BrowserOnly.Error();

    private static WebAppMemberKind Kind(string kind) => EnumText.TryParse<WebAppMemberKind>(kind, out var value) ? value : throw CommonErrors.NotFound.Error();

    private static Ok<WebAppDetail> Answer(HttpContext context, WebAppDetail app) => Versions.Ok(context, app, app.Version);

    private static Ok<WebAppStation> Answer(HttpContext context, WebAppStation station) => Versions.Ok(context, station, station.Version);

    private static async Task<EmptyHttpResult> ExportAsync(HttpContext context, IAccess access, WebAppMemberLists lists, ISettings settings, ITexts texts, Clock clock, CancellationToken ct)
    {
        var language = await ExportStream.LanguageAsync(context, settings);
        var separator = Csv.Separator(language);
        var lines = await lists.ExportAsync(access, ct);
        var file = ExportStream.Start(context, $"web-app-members-{clock.Now:yyyy-MM-dd}.csv", "text/csv; charset=utf-8");
        await file.WriteAsync(Csv.ByteOrderMark + Csv.Line(separator, WebAppMemberLists.Columns.Select(c => texts.Get(language, $"webapps.column.{c}"))));
        foreach (var line in lines) await file.WriteAsync(Csv.Line(separator, line.App, texts.Get(language, $"webapps.member.{EnumText.Of(line.Kind)}"), line.Member, string.Join(" | ", line.Printers)));
        await file.FlushAsync();
        return TypedResults.Empty;
    }
}

/// <summary>Name einer Kopie.</summary>
internal sealed record WebAppCopy(string? Name);

/// <summary>Vorlagen und Ordner, deren Felder gefragt sind.</summary>
internal sealed record WebAppSources
{
    /// <summary>Vorlagen und Ordner.</summary>
    public IReadOnlyList<WebAppSource>? Sources { get; init; }

    /// <summary>Auch nicht veröffentlichte Stände.</summary>
    public bool Drafts { get; init; }
}

/// <summary>Neuer Ausweis.</summary>
internal sealed record BadgeInput(string? Value, string? Label);
