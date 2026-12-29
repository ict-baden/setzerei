// SPDX-License-Identifier: MIT
using System.Net.Mime;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Setzerei.Core;
using Setzerei.Core.Computers;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Hosting;

namespace Setzerei.Api;

/// <summary>Computer und Standorte verwalten.</summary>
internal sealed class ComputersApi : IApiModule
{
    private const int MaxExport = 50_000;

    public void Map(IEndpointRouteBuilder api)
    {
        MapComputers(api.MapGroup("/computers").WithTags("Computers"));
        MapSites(api.MapGroup("/sites").WithTags("Sites"));
    }

    private static void MapComputers(RouteGroupBuilder computers)
    {
        computers.MapGet("", (IAccess access, ComputerService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).SignedIn().WithSummary("List computers with an agent");
        computers.MapGet("/summary", (IAccess access, ComputerService service, CancellationToken ct) => service.SummaryAsync(access, ct)).SignedIn().WithSummary("Number of computers by state");
        computers.MapGet("/queues", (IAccess access, ComputerService service, ListRequest list, CancellationToken ct) => service.EnvironmentAsync(access, list.Query, ct))
            .SignedIn().WithSummary("System printers reported by the agents, with driver and driver version");
        computers.MapGet("/queues/export", ExportAsync).SignedIn().WithSummary("Export the reported system printers as CSV");
        computers.MapPost("", async (ComputerInput input, HttpContext context, IAccess access, ComputerService service, CancellationToken ct) =>
        {
            var computer = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/computers/{computer.Id}", computer, computer.Version);
        }).Require(Permissions.PrintersComputers).WithSummary("Add a computer; connect it with a one-time code");
        computers.MapGet("/drivers", async (IAccess access, ComputerService service, CancellationToken ct) => new ItemList<DriverUsage>(await service.DriversAsync(access, ct)))
            .SignedIn().WithSummary("Printer drivers with the versions in use, mixed ones first");
        computers.MapPost("/bulk", (ComputerBulk input, IAccess access, ComputerService service, CancellationToken ct) =>
        {
            var (action, ids) = new BulkRequest { Action = input.Action, Ids = input.Ids }.Checked();
            return service.BulkAsync(access, input with { Action = action, Ids = ids }, ct);
        }).Require(Permissions.PrintersComputers).WithSummary("Block, unblock, move or delete several computers");
        computers.MapGet("/{id}", async (string id, HttpContext context, IAccess access, ComputerService service, CancellationToken ct) =>
        {
            var computer = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, computer, computer.Version);
        }).SignedIn().WithSummary("Get a computer with its reported system printers");
        computers.MapPatch("/{id}", async (string id, ComputerInput input, HttpContext context, IAccess access, ComputerService service, CancellationToken ct) =>
        {
            var computer = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, computer, computer.Version);
        }).Require(Permissions.PrintersComputers).WithSummary("Rename, move, block or unblock a computer");
        computers.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, ComputerService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).Require(Permissions.PrintersComputers).WithSummary("Delete a computer without printers; its key stops working at once");
        computers.MapPost("/{id}/code", async (string id, ComputerCodeRequest input, HttpContext context, IAccess access, ComputerService service, ISettings settings, ServerCertificate certificate, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var publicUrl = (await settings.GetAsync<GeneralSettings>(ct)).PublicUrl;
            var server = (publicUrl ?? RequestConnection.Origin(context)).TrimEnd('/');
            return await service.CreateCodeAsync(access, id, input, ct) with { Server = server, Fingerprint = Fingerprint(context, certificate, publicUrl, server) };
        }).Require(Permissions.PrintersComputers).WithSummary("Create a one-time code that connects an agent to this computer");
        computers.MapPost("/{id}/refresh", async (string id, IAccess access, ComputerService service, CancellationToken ct) =>
        {
            await service.RefreshAsync(access, id, ct);
            return TypedResults.NoContent();
        }).SignedIn().WithSummary("Ask the agent for a new list of its system printers");
    }

    /// <summary>
    /// Einem selbst signierten Zertifikat traut ein Agent nur, wenn er den Fingerabdruck kennt. Genannt wird er nur, wenn unter der Adresse
    /// wirklich dieser Server antwortet und nicht ein vorgeschalteter mit eigenem Zertifikat.
    /// </summary>
    private static string? Fingerprint(HttpContext context, ServerCertificate certificate, string? publicUrl, string server)
    {
        if (certificate.Holder?.Context.TargetCertificate is not { } own || own.Subject != own.Issuer || !Uri.TryCreate(server, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        var direct = publicUrl is null && context.Features.Get<ITlsHandshakeFeature>() is not null;
        return direct || own.MatchesHostname(uri.Host.Trim('[', ']')) ? own.GetCertHashString(HashAlgorithmName.SHA256) : null;
    }

    private static void MapSites(RouteGroupBuilder sites)
    {
        sites.MapGet("", async (IAccess access, SiteService service, CancellationToken ct) => new ItemList<SiteItem>(await service.ListAsync(access, ct))).SignedIn().WithSummary("Sites with the state of their computers and printers");
        sites.MapGet("/{id}", async (string id, HttpContext context, IAccess access, SiteService service, CancellationToken ct) =>
        {
            var site = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, site, site.Version);
        }).SignedIn().WithSummary("Get a site");
        sites.MapPost("", async (SiteInput input, HttpContext context, IAccess access, SiteService service, CancellationToken ct) =>
        {
            var site = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/sites/{site.Id}", site, site.Version);
        }).Require(Permissions.PrintersComputers).WithSummary("Create a site");
        sites.MapPatch("/{id}", async (string id, SiteInput input, HttpContext context, IAccess access, SiteService service, CancellationToken ct) =>
        {
            var site = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, site, site.Version);
        }).Require(Permissions.PrintersComputers).WithSummary("Change a site");
        sites.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, SiteService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).Require(Permissions.PrintersComputers).WithSummary("Delete a site without computers");
    }

    private static async Task<EmptyHttpResult> ExportAsync(HttpContext context, IAccess access, ComputerService service, ISettings settings, ITexts texts, Clock clock, CancellationToken ct, string format = "csv")
    {
        if (format is not "csv") throw ListRequest.BadParameter("format");
        var language = await ExportStream.LanguageAsync(context, settings);
        var rows = await service.ExportEnvironmentAsync(access, ListRequest.Read(context, "language", "format").Query, MaxExport, ct);
        var file = ExportStream.Start(context, $"system-printers-{clock.Now:yyyy-MM-dd}.csv", "text/csv; charset=utf-8");
        var separator = Csv.Separator(language);
        string[] columns = ["computer", "site", "system", "queue", "driver", "driverVersion", "model", "port", "default", "printer", "reportedAt"];
        await file.WriteAsync(Csv.ByteOrderMark + Csv.Line(separator, columns.Select(c => texts.Get(language, $"computers.column.{c}"))));
        foreach (var row in rows)
        {
            await file.WriteAsync(Csv.Line(separator,
                row.Computer.Name, row.Site?.Name, row.System, row.Queue.Name, row.Queue.Driver, row.Queue.DriverVersion, row.Queue.Model, row.Queue.Port, texts.Get(language, row.Queue.IsDefault ? "ui.common.yes" : "ui.common.no"),
                row.Queue.Printer?.Name, row.ReportedAt?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)));
        }
        await file.FlushAsync();
        return TypedResults.Empty;
    }
}

/// <summary>
/// Endpunkte für die Agenten (<see cref="AgentProtocol"/>). Ein Agent weist sich mit dem Schlüssel seines Computers aus; Konten und
/// API-Schlüssel gelten hier nicht. Felder, die dieser Server nicht kennt, übergeht er: Neuere Agenten sollen mit ihm sprechen können.
/// </summary>
internal sealed class AgentApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var agent = api.MapGroup("/agent").WithTags("Agent").Anonymous().Except(EndpointExceptionKind.OwnKey);
        agent.MapPost("/enroll", async (HttpContext context, AgentService service, CancellationToken ct) => Json(context, await service.EnrollAsync(await ReadAsync<AgentEnroll>(context, ct), RequestConnection.Address(context), ct)))
            .WithSummary("Exchange a one-time code for the key of a computer");
        agent.MapPost("/poll", async (HttpContext context, AgentService service, CancellationToken ct) => Json(context, await service.PollAsync(KeyOf(context), await ReadAsync<AgentPoll>(context, ct), RequestConnection.Address(context), ct)))
            .WithSummary("Wait for work; the answer comes at once or after 25 seconds at the latest");
        agent.MapPost("/report", async (HttpContext context, AgentService service, CancellationToken ct) => Json(context, await service.ReportAsync(KeyOf(context), await ReadAsync<AgentReport>(context, ct), RequestConnection.Address(context), ct)))
            .WithSummary("Report results and system printers");
        agent.MapGet("/orders/{id}/data", async (string id, HttpContext context, AgentService service, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return TypedResults.Bytes(await service.DataAsync(KeyOf(context), id, RequestConnection.Address(context), ct), MediaTypeNames.Application.Octet, enableRangeProcessing: true);
        }).WithSummary("Get the print data of an order this computer has been offered; a range continues an interrupted transfer");
        agent.MapGet("/status", async (HttpContext context, AgentService service, CancellationToken ct, string? boot = null, int min = AgentProtocol.Oldest, int max = AgentProtocol.Version) =>
                Json(context, await service.StatusAsync(KeyOf(context), boot, min, max, RequestConnection.Address(context), ct)))
            .WithSummary("Tell an agent what the server knows about its computer, without taking over");
    }

    private static string? KeyOf(HttpContext context) =>
        context.Request.Headers.Authorization is [{ } authorization, ..] && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..].Trim() : null;

    private static async Task<T> ReadAsync<T>(HttpContext context, CancellationToken ct) where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(context.Request.Body, SetzereiJson.Column, ct) ?? throw CommonErrors.BadRequest.Error();
        }
        catch (JsonException)
        {
            throw CommonErrors.BadRequest.Error();
        }
    }

    private static ContentHttpResult Json<T>(HttpContext context, T value)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Content(AgentProtocol.Write(value), MediaTypeNames.Application.Json);
    }
}
