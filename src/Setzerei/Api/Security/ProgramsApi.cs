// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Hosting;

namespace Setzerei.Api;

/// <summary>Anmeldung von Programmen mit dem Konto einer Person und die Verwaltung dieser Zugänge.</summary>
internal sealed class ProgramsApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var client = api.MapGroup("/client").WithTags("Programs");
        client.MapPost("/sign-in", async (ProgramSignIn input, HttpContext context, ProgramService service, ISettings settings, CancellationToken ct) =>
            await service.StartAsync(input, RequestConnection.Address(context), await ExternalSignIn.BaseAsync(context, settings), ct)).Anonymous().WithSummary("Start signing in a program; the user confirms the code in the browser");
        client.MapPost("/token", (DeviceCode input, HttpContext context, ProgramService service, CancellationToken ct) => service.CollectAsync(input.Code, RequestConnection.Address(context), ct))
            .Anonymous().WithSummary("Ask whether the user has confirmed and collect the tokens once");
        client.MapPost("/refresh", (RefreshRequest input, HttpContext context, ProgramService service, CancellationToken ct) => service.RefreshAsync(input.RefreshToken, RequestConnection.Address(context), ct))
            .Anonymous().WithSummary("Exchange the refresh token for new tokens");
        client.MapDelete("/session", async (IAccess access, ProgramService service, CancellationToken ct) =>
        {
            await service.SignOutAsync(access, ct);
            return TypedResults.NoContent();
        }).SignedIn().WithSummary("Sign out the program that sends this request");

        client.MapGet("/requests/{code}", (string code, IAccess access, ProgramService service, CancellationToken ct) => service.RequestAsync(access, code, ct)).SignedIn().WithSummary("Program waiting with this code");
        client.MapPost("/requests/{code}/approve", (string code, IAccess access, ProgramService service, CancellationToken ct) => DecideAsync(code, true, access, service, ct)).SignedIn().WithSummary("Sign the program in");
        client.MapPost("/requests/{code}/deny", (string code, IAccess access, ProgramService service, CancellationToken ct) => DecideAsync(code, false, access, service, ct)).SignedIn().WithSummary("Refuse the program");

        api.MapGet("/me/programs", async (IAccess access, ProgramService service, CancellationToken ct) => new ItemList<ProgramInfo>(await service.OfUserAsync(access, Own(access), ct)))
            .WithTags("Me").SignedIn().WithSummary("Programs signed in with the own account");
        api.MapDelete("/me/programs/{id}", async (string id, IAccess access, ProgramService service, CancellationToken ct) =>
        {
            await service.RevokeAsync(access, id, ownOnly: true, ct);
            return TypedResults.NoContent();
        }).WithTags("Me").SignedIn().WithSummary("Sign out one of the own programs");

        var programs = api.MapGroup("/programs").WithTags("Programs").Require(Permissions.UsersSessions);
        programs.MapGet("", (IAccess access, ProgramService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("Programs signed in by all users");
        programs.MapDelete("/{id}", async (string id, IAccess access, ProgramService service, CancellationToken ct) =>
        {
            await service.RevokeAsync(access, id, ct: ct);
            return TypedResults.NoContent();
        }).WithSummary("Sign out a program");
        programs.MapPost("/bulk", (BulkRequest input, IAccess access, ProgramService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).WithSummary("Sign out several programs");
        api.MapGet("/users/{id}/programs", async (string id, IAccess access, ProgramService service, CancellationToken ct) => new ItemList<ProgramInfo>(await service.OfUserAsync(access, id, ct)))
            .WithTags("Users").Require(Permissions.UsersSessions).WithSummary("Programs of a user");

        MapDevices(api);
    }

    /// <summary>Zugänge einzelner Geräte zum Netzlaufwerk.</summary>
    private static void MapDevices(IEndpointRouteBuilder api)
    {
        api.MapGet("/me/devices", async (IAccess access, DeviceKeyService service, CancellationToken ct) => new ItemList<DeviceKeyInfo>(await service.OfUserAsync(access, Own(access), ct)))
            .WithTags("Me").SignedIn().WithSummary("Own device keys for the network drive");
        api.MapPost("/me/devices", async (DeviceKeyInput input, IAccess access, DeviceKeyService service, CancellationToken ct) => TypedResults.Json(await service.CreateAsync(access, input, ct), statusCode: StatusCodes.Status201Created))
            .WithTags("Me").Require(Permissions.ClientConnect).Produces<DeviceKeyCreated>(StatusCodes.Status201Created).WithSummary("Create a device key; the key is shown only in this answer");
        api.MapDelete("/me/devices/{id}", async (string id, IAccess access, DeviceKeyService service, CancellationToken ct) =>
        {
            await service.RevokeAsync(access, id, ownOnly: true, ct);
            return TypedResults.NoContent();
        }).WithTags("Me").SignedIn().WithSummary("Revoke one of the own device keys");

        var devices = api.MapGroup("/devices").WithTags("Programs").Require(Permissions.UsersSessions);
        devices.MapGet("", (IAccess access, DeviceKeyService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("Device keys of all users");
        devices.MapDelete("/{id}", async (string id, IAccess access, DeviceKeyService service, CancellationToken ct) =>
        {
            await service.RevokeAsync(access, id, ct: ct);
            return TypedResults.NoContent();
        }).WithSummary("Revoke a device key");
        devices.MapPost("/bulk", (BulkRequest input, IAccess access, DeviceKeyService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).WithSummary("Revoke several device keys");
        api.MapGet("/users/{id}/devices", async (string id, IAccess access, DeviceKeyService service, CancellationToken ct) => new ItemList<DeviceKeyInfo>(await service.OfUserAsync(access, id, ct)))
            .WithTags("Users").Require(Permissions.UsersSessions).WithSummary("Device keys of a user");
    }

    private static async Task<IResult> DecideAsync(string code, bool approve, IAccess access, ProgramService service, CancellationToken ct)
    {
        await service.DecideAsync(access, code, approve, ct);
        return TypedResults.NoContent();
    }

    private static string Own(IAccess access) => access.Actor.UserId ?? throw SecurityErrors.BrowserOnly.Error();
}

/// <summary>Gerätecode aus dem Beginn der Anmeldung.</summary>
internal sealed record DeviceCode
{
    /// <summary>Code.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("deviceCode")]
    public string? Code { get; init; }
}

/// <summary>Schlüssel zum Erneuern.</summary>
internal sealed record RefreshRequest(string? RefreshToken);
