// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Setzerei.Core;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Hosting;

namespace Setzerei.Api;

/// <summary>Serverangaben, Einstellungen, Ereignisse, Hinweise, Mitteilungen, Aufgaben.</summary>
internal sealed class OperationsApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/info", InfoAsync).WithTags("Server").Anonymous().Except(EndpointExceptionKind.DuringSetup).Except(EndpointExceptionKind.PasswordPending).WithSummary("Server information for the sign-in page");
        api.MapGet("/system", (IAccess access, SystemInfoService system, CancellationToken ct) => system.GetAsync(access, ct)).WithTags("Server").Require(Permissions.OperationsSystem).WithSummary("Versions, nodes and storage");
        api.MapGet("/third-party-notices", () => TypedResults.Text(WebFiles.ThirdPartyNotices())).WithTags("Server").SignedIn().WithSummary("Licences of third-party components");
        api.MapGet("/events", (HttpContext context, RequestIdentity identity, EventStream stream, string? topics) => stream.RunAsync(context, identity, topics))
            .WithTags("Events").SignedIn().Produces<string>(200, EventStream.ContentType).WithSummary("Server-sent events");

        MapSettings(api.MapGroup("/settings").WithTags("Settings").SignedIn());
        MapNotices(api);

        var storage = api.MapGroup("/operations/storage").WithTags("Storage").Require(Permissions.OperationsStorage);
        storage.MapGet("", (IAccess access, StorageService service, CancellationToken ct) => service.GetAsync(access, ct)).WithSummary("What occupies space, and how long it is kept");
        storage.MapGet("/drafts", (IAccess access, DraftCleanup service, CancellationToken ct, int keep = 20, int days = 30) => service.PreviewAsync(access, new DraftRule { Keep = keep, Days = days }, ct))
            .WithSummary("Unreleased revisions a rule would remove; changes nothing");
        storage.MapPost("/drafts/cleanup", (DraftRule input, IAccess access, DraftCleanup service, CancellationToken ct) => service.RunAsync(access, input, ct))
            .WithSummary("Remove old unreleased revisions once; released ones and those still in use always stay");

        var backups = api.MapGroup("/operations/backups").WithTags("Backups").Require(Permissions.OperationsBackup);
        backups.MapGet("", (IAccess access, BackupSchedule service, CancellationToken ct) => service.GetAsync(access, ct)).WithSummary("Schedule, state and files of the backups on the server");
        backups.MapPost("", async (IAccess access, BackupSchedule service, CancellationToken ct) =>
        {
            await service.RequestAsync(access, ct);
            return TypedResults.Accepted((string?)null);
        }).WithSummary("Make a backup now, in the background");

        var tasks = api.MapGroup("/tasks").WithTags("Tasks").Require(Permissions.OperationsTasks);
        tasks.MapGet("", async (IAccess access, TaskRunner runner, CancellationToken ct) => new ItemList<TaskState>(await runner.ListAsync(access, ct))).WithSummary("List scheduled tasks");
        tasks.MapPost("/{name}/run", async (string name, IAccess access, TaskRunner runner, CancellationToken ct) =>
        {
            await runner.RequestAsync(access, name, ct);
            return TypedResults.Accepted((string?)null);
        }).WithSummary("Run a task now");
    }

    /// <summary>Jeder Bereich hat sein eigenes Recht; das prüft der Dienst.</summary>
    private static void MapSettings(RouteGroupBuilder settings)
    {
        settings.MapGet("", async (IAccess access, SettingsService service, CancellationToken ct) => new ItemList<SettingsSummary>(await service.ListAsync(access, ct))).WithSummary("Settings sections the caller may change");
        settings.MapGet("/{key}", async (string key, HttpContext context, IAccess access, SettingsService service, CancellationToken ct) =>
        {
            var state = await service.ReadAsync(access, key, ct);
            return Versions.Ok(context, state, state.Version);
        }).WithSummary("Get a settings section");
        settings.MapPut("/{key}", async (string key, SettingsInput input, HttpContext context, IAccess access, SettingsService service, CancellationToken ct) =>
        {
            if (input.Value is null) throw new Validation().Add("value", "common.required").ToException();
            var state = await service.WriteAsync(access, key, input.Value, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, state, state.Version);
        }).WithSummary("Change a settings section");
        settings.MapDelete("/{key}", async (string key, HttpContext context, IAccess access, SettingsService service, CancellationToken ct) =>
        {
            var state = await service.ResetAsync(access, key, Versions.Required(context), ct);
            return Versions.Ok(context, state, state.Version);
        }).WithSummary("Reset a settings section to its defaults");
    }

    private static void MapNotices(IEndpointRouteBuilder api)
    {
        var notices = api.MapGroup("/notices").WithTags("Notices").SignedIn();
        notices.MapGet("", async (HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
            new ItemList<Notice>(await service.GetAsync(RequestConnection.Notices(context, access), ct))).WithSummary("Current notices for the caller");
        notices.MapPost("/{id}/dismiss", async (string id, HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
        {
            await service.DismissAsync(RequestConnection.Notices(context, access), id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Hide a notice for the caller");

        var announcements = api.MapGroup("/announcements").WithTags("Notices").Require(Permissions.OperationsNotices);
        announcements.MapGet("", async (IAccess access, NoticeService service, CancellationToken ct) => new ItemList<Announcement>(await service.ListAsync(access, ct))).WithSummary("List announcements");
        announcements.MapPost("", async (AnnouncementInput input, HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
        {
            var announcement = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/announcements/{announcement.Id}", announcement, announcement.Version);
        }).WithSummary("Create an announcement");
        announcements.MapPatch("/{id}", async (string id, AnnouncementInput input, HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
        {
            var announcement = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, announcement, announcement.Version);
        }).WithSummary("Change an announcement");
        announcements.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete an announcement");
    }

    private static async Task<ServerInfo> InfoAsync(
        HttpContext context, RequestIdentity identity, SetzereiOptions options, SetupService setup, SignInService signIn, ISettings settings, ILogger<OperationsApi> log, CancellationToken ct)
    {
        var general = await settings.GetAsync<GeneralSettings>(ct);
        IReadOnlyList<ILoginProvider> providers = [];
        try
        {
            providers = await signIn.ProvidersAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Anmeldeanbieter sind nicht lesbar; eigene Konten gehen weiter."); // die Anmeldeseite muss trotzdem erscheinen
        }
        return new ServerInfo
        {
            Version = identity.IsSignedIn ? ProductInfo.Version : null,
            SetupRequired = await setup.IsRequiredAsync(ct),
            Demo = options.Demo,
            InstanceName = general.InstanceName,
            Environment = new ServerEnvironment(general.EnvironmentKind, general.EnvironmentName, general.EnvironmentColor),
            DefaultLanguage = general.DefaultLanguage,
            InsecureTransport = RequestConnection.IsInsecure(context),
            Login = new ServerLogin(true, [.. providers.Select(p => new ServerLoginProvider(p.Id, p.Name, p.Kind, p.Kind == LoginProviderKind.Redirect ? $"/api/v1/session/external/{Uri.EscapeDataString(p.Id)}" : null))]),
        };
    }
}

/// <summary>Neue Werte eines Bereichs.</summary>
internal sealed record SettingsInput(int? Version, JsonObject? Value);

/// <summary>Angaben ohne Anmeldung.</summary>
internal sealed record ServerInfo
{
    public string Product { get; init; } = ProductInfo.Name;

    public int ApiVersion { get; init; } = ProductInfo.ApiVersion;

    public string? Version { get; init; }

    public required bool SetupRequired { get; init; }

    public required bool Demo { get; init; }

    public required string InstanceName { get; init; }

    public required ServerEnvironment Environment { get; init; }

    public IReadOnlyList<string> Languages { get; init; } = ProductInfo.Languages;

    public required string DefaultLanguage { get; init; }

    public required bool InsecureTransport { get; init; }

    public required ServerLogin Login { get; init; }
}

/// <summary>Wege der Anmeldung.</summary>
internal sealed record ServerLogin(bool Local, IReadOnlyList<ServerLoginProvider> Providers);

/// <summary>Anmeldeanbieter.</summary>
internal sealed record ServerLoginProvider(string Id, string Name, LoginProviderKind Kind, string? StartUrl);
