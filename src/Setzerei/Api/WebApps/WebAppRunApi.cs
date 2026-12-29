// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Core.WebApps;
using Setzerei.Hosting;

namespace Setzerei.Api;

/// <summary>Web-Anwendungen benutzen: Anmeldung am Arbeitsplatz, Maske, Vorschau, Druck.</summary>
internal sealed class WebAppRunApi : IApiModule
{
    /// <inheritdoc/>
    public void Map(IEndpointRouteBuilder api)
    {
        var run = api.MapGroup("/webapps/run").WithTags("Web apps").SignedIn().Except(EndpointExceptionKind.LimitedSession).AddEndpointFilter(RequestLanguage.Apply);
        run.MapGet("", (IAccess access, RequestIdentity identity, WebAppRuntime runtime, CancellationToken ct) => runtime.StartAsync(access, identity.Limit, ct)).WithSummary("Web apps the caller may use here");
        run.MapGet("/{id}", (string id, string? q, IAccess access, RequestIdentity identity, WebAppRuntime runtime, CancellationToken ct) => runtime.GetAsync(access, identity.Limit, id, q, ct)).WithSummary("Open a web app: options and templates");
        run.MapGet("/{id}/form", (string id, string template, IAccess access, RequestIdentity identity, WebAppRuntime runtime, CancellationToken ct) => runtime.FormAsync(access, identity.Limit, id, template, ct))
            .WithSummary("Input form of a template with allowed printers");
        run.MapPost("/{id}/lookup", (string id, RunInput input, IAccess access, RequestIdentity identity, WebAppRuntime runtime, CancellationToken ct) => runtime.LookupAsync(access, identity.Limit, id, input, ct))
            .WithSummary("Choices of a field from a data connection, matching the values entered so far");
        run.MapPost("/{id}/records", (string id, RunInput input, IAccess access, RequestIdentity identity, WebAppRuntime runtime, CancellationToken ct) => runtime.RecordsAsync(access, identity.Limit, id, input, ct))
            .WithSummary("Records to print from a data connection");
        run.MapPost("/{id}/preview", async (string id, RunInput input, int? maxSize, HttpContext context, IAccess access, RequestIdentity identity, WebAppRuntime runtime, CancellationToken ct) =>
            PrintingApi.Image(context, await runtime.PreviewAsync(access, identity.Limit, id, input, maxSize, ct))).Produces<byte[]>(200, "image/png").WithSummary("Preview image of the label with the values entered so far");
        run.MapGet("/{id}/image", async (string id, string template, int? maxSize, HttpContext context, IAccess access, RequestIdentity identity, WebAppRuntime runtime, CancellationToken ct) =>
            PrintingApi.Image(context, await runtime.PreviewAsync(access, identity.Limit, id, new RunInput { Template = template }, Math.Min(maxSize ?? 320, 640), ct))).Produces<byte[]>(200, "image/png").WithSummary("Small image of a template for the selection");
        run.MapPost("/{id}/print", async (string id, RunInput input, HttpContext context, IAccess access, RequestIdentity identity, WebAppRuntime runtime, int? wait, CancellationToken ct) =>
        {
            var limit = PrintingApi.Wait(wait);
            return await AnswerAsync(access, identity, runtime, id, await runtime.PrintAsync(access, identity.Limit, id, input, PrintingApi.Key(context), ct), limit, ct);
        }).LargeBody().Produces<RunJob>(201).Produces<RunJob>().WithSummary("Print; templates, printers and values are checked against the web app");
        run.MapGet("/{id}/jobs", async (string id, string? key, IAccess access, RequestIdentity identity, WebAppRuntime runtime, CancellationToken ct) => new ItemList<RunJob>(await runtime.JobsAsync(access, identity.Limit, id, key, ct)))
            .WithSummary("Own jobs from this web app in the last 24 hours, or the one that was accepted with an Idempotency-Key");
        run.MapGet("/{id}/jobs/{jobId}", (string id, string jobId, int? wait, IAccess access, RequestIdentity identity, WebAppRuntime runtime, CancellationToken ct) => runtime.JobAsync(access, identity.Limit, id, jobId, PrintingApi.Wait(wait), ct))
            .WithSummary("State of an own job, optionally waiting for its result");
        run.MapPost("/{id}/jobs/{jobId}/reprint", async (string id, string jobId, RunReprint input, HttpContext context, IAccess access, RequestIdentity identity, WebAppRuntime runtime, int? wait, CancellationToken ct) =>
        {
            var limit = PrintingApi.Wait(wait);
            return await AnswerAsync(access, identity, runtime, id, await runtime.ReprintAsync(access, identity.Limit, id, jobId, input.Printer, input.Reason, PrintingApi.Key(context), ct), limit, ct);
        }).Produces<RunJob>(201).Produces<RunJob>().WithSummary("Print an own job again, if the web app allows it");

        MapStation(api.MapGroup("/webapps/station").WithTags("Web apps").Anonymous().Except(EndpointExceptionKind.PasswordPending));

        api.MapPost("/webapps/hand-over", (HandOverInput input, IAccess access, WebAppLinks links, CancellationToken ct) => links.CreateAsync(access, input.User, input.AppId, ct))
            .WithTags("Web apps").Require(Permissions.WebAppsHandOver).WithSummary("Issue a link that opens one web app for one user, valid once for 60 seconds");
        api.MapPost("/webapps/hand-over/redeem", async (HandOverKey input, HttpContext context, RequestIdentity identity, WebAppLinks links, CancellationToken ct) =>
        {
            RefuseApiClient(context);
            var (session, appId) = await links.RedeemAsync(input.Key, RequestConnection.Client(context, identity.SessionId), ct);
            SessionCookie.Set(context, session);
            return new HandedOver(appId);
        }).WithTags("Web apps").Anonymous().Except(EndpointExceptionKind.PasswordPending).WithSummary("Redeem a link and start a session for its web app");
    }

    private static void MapStation(RouteGroupBuilder station)
    {
        station.MapGet("", async (HttpContext context, StationService service, CancellationToken ct) =>
        {
            var found = await service.FindAsync(StationCookie.Get(context), RequestConnection.Address(context), ct);
            if (found is null) return new StationInfo(false);
            var settings = await service.SettingsAsync(ct);
            return new StationInfo(true) { Name = found.Name, CodeSignIn = found.CodeSignIn, PasswordSignIn = found.PasswordSignIn, ManagementSignIn = found.ManagementSignIn, IdleSeconds = found.IdleSeconds, Title = settings.Title, Notice = settings.Notice };
        }).WithSummary("Whether this device is a station, and how to sign in here");
        station.MapPost("/pair", async (StationCode input, HttpContext context, RequestIdentity identity, StationService service, CancellationToken ct) =>
        {
            RefuseApiClient(context);
            var (key, found) = await service.PairAsync(input.Code, RequestConnection.Client(context, identity.SessionId), ct);
            StationCookie.Set(context, key);
            return new StationInfo(true) { Name = found.Name, CodeSignIn = found.CodeSignIn, PasswordSignIn = found.PasswordSignIn, ManagementSignIn = found.ManagementSignIn, IdleSeconds = found.IdleSeconds };
        }).WithSummary("Turn this device into the station a pairing code was issued for");
        station.MapPost("/session", async (StationSignIn input, HttpContext context, RequestIdentity identity, StationService service, CancellationToken ct) =>
        {
            RefuseApiClient(context);
            var found = await service.FindAsync(StationCookie.Get(context), RequestConnection.Address(context), ct) ?? throw WebAppsErrors.StationUnknown.Error();
            var client = RequestConnection.Client(context, identity.SessionId);
            var session = input.Code is not null ? await service.SignInAsync(found, input.Code, client, ct) : await service.SignInAsync(found, input.UserName, input.Password, input.Provider, client, ct);
            SessionCookie.Set(context, session);
            return TypedResults.NoContent();
        }).WithSummary("Sign in at this station with a short code, a badge or a password; the session only reaches web apps");
    }

    private static async Task<IResult> AnswerAsync(IAccess access, RequestIdentity identity, WebAppRuntime runtime, string id, PrintJobInfo job, TimeSpan? wait, CancellationToken ct)
    {
        var answer = await runtime.JobAsync(access, identity.Limit, id, job.Id, wait, ct);
        return job.Repeated ? TypedResults.Ok(answer) : TypedResults.Created($"/api/v1/webapps/run/{id}/jobs/{job.Id}", answer);
    }

    private static void RefuseApiClient(HttpContext context)
    {
        if (context.Request.Headers.Authorization.Count > 0) throw SecurityErrors.BrowserOnly.Error();
    }
}

/// <summary>Merkmal eines eingerichteten Geräts. Es meldet niemanden an, sondern erlaubt nur, sich hier mit Kurzcode oder Ausweis anzumelden.</summary>
internal static class StationCookie
{
    /// <summary>Name.</summary>
    public const string Name = "setzerei_station";

    /// <summary>Schlüssel des Geräts.</summary>
    public static string? Get(HttpContext context) => context.Request.Cookies[Name];

    /// <summary>Hinterlegt den Schlüssel; Browser bewahren ihn höchstens etwa ein Jahr auf.</summary>
    public static void Set(HttpContext context, string key) => context.Response.Cookies.Append(Name, key, new CookieOptions
    {
        HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = context.Request.IsHttps, Path = "/", MaxAge = TimeSpan.FromDays(400), IsEssential = true,
    });
}

/// <summary>Woher eine Anmeldung mit allen Rechten kommt, samt dem Arbeitsplatz, wenn das Gerät einer ist.</summary>
internal static class DeviceSignIn
{
    /// <summary>Angaben zur Anfrage; SET-5024, wenn an diesem Gerät keine Anmeldung an der Verwaltung vorgesehen ist.</summary>
    /// <param name="context">Anfrage.</param>
    /// <param name="identity">Bisherige Anmeldung.</param>
    /// <param name="stations">Arbeitsplätze.</param>
    /// <param name="stationId">Schon bekannter Arbeitsplatz: Bei der Rückkehr von einem Anmeldedienst schickt der Browser das Merkmal des Geräts nicht mit.</param>
    /// <param name="ct">Abbruch.</param>
    public static async Task<ClientInfo> ClientAsync(HttpContext context, RequestIdentity identity, StationService stations, string? stationId, CancellationToken ct)
    {
        var station = stationId is null ? await stations.FindAsync(StationCookie.Get(context), RequestConnection.Address(context), ct) : await stations.FindByIdAsync(stationId, ct);
        return RequestConnection.Client(context, identity.SessionId) with { Device = station is null ? null : StationService.DeviceOf(station) };
    }
}

/// <summary>Nachdruck.</summary>
internal sealed record RunReprint(string? Printer, string? Reason);

/// <summary>Für wen und wofür ein Link gilt.</summary>
/// <param name="User">Anmeldename oder Kennung.</param>
/// <param name="AppId">Anwendung.</param>
internal sealed record HandOverInput(string? User, string? AppId);

/// <summary>Schlüssel aus einem Link.</summary>
internal sealed record HandOverKey(string? Key);

/// <summary>Eingelöster Link.</summary>
internal sealed record HandedOver(string AppId);

/// <summary>Einrichtungscode.</summary>
internal sealed record StationCode(string? Code);

/// <summary>Anmeldung am Arbeitsplatz: entweder <see cref="Code"/> oder Name und Kennwort.</summary>
internal sealed record StationSignIn
{
    /// <summary>Kurzcode oder Inhalt des Ausweises.</summary>
    public string? Code { get; init; }

    /// <summary>Anmeldename.</summary>
    public string? UserName { get; init; }

    /// <summary>Kennwort.</summary>
    public string? Password { get; init; }

    /// <summary>Anmeldedienst; leer = örtliche Konten.</summary>
    public string? Provider { get; init; }
}

/// <summary>Was ein Gerät über sich wissen muss, bevor sich jemand anmeldet.</summary>
/// <param name="Paired">Ist ein Arbeitsplatz.</param>
internal sealed record StationInfo(bool Paired)
{
    /// <summary>Name des Arbeitsplatzes.</summary>
    public string? Name { get; init; }

    /// <summary>Anmeldung mit Kurzcode oder Ausweis.</summary>
    public bool CodeSignIn { get; init; }

    /// <summary>Anmeldung mit Name und Kennwort.</summary>
    public bool PasswordSignIn { get; init; }

    /// <summary>Anmeldung an der Verwaltung mit allen Rechten.</summary>
    public bool ManagementSignIn { get; init; }

    /// <summary>Abmeldung nach so vielen Sekunden ohne Bedienung.</summary>
    public int? IdleSeconds { get; init; }

    /// <summary>Überschrift.</summary>
    public string? Title { get; init; }

    /// <summary>Hinweis.</summary>
    public string? Notice { get; init; }
}
