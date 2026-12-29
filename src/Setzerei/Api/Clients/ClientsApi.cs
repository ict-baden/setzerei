// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Clients;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Hosting;

namespace Setzerei.Api;

/// <summary>Auskünfte für verbundene Programme, Netzlaufwerk der eigenen Person und Beobachten.</summary>
internal sealed class ClientsApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var client = api.MapGroup("/client").WithTags("Programs");
        client.MapGet("/compatibility", (ClientService service, CancellationToken ct, string? program = null, string? version = null, int? api = null) => service.CompatibilityAsync(program, version, api, ct))
            .Anonymous().WithSummary("Whether a program and this server fit together; ask before signing in");
        client.MapGet("/session", (IAccess access, ClientService service, CancellationToken ct) => service.SessionAsync(access, ct)).SignedIn().WithSummary("Who is signed in, permissions, versions and rules of the library");

        client.MapPost("/texts", (TextsInput input, HttpContext context, ITexts texts) =>
        {
            if (input.Items is not { Count: > 0 and <= MaxTexts }) throw new Validation().Add("items", input.Items is { Count: > MaxTexts } ? "common.tooMany" : "common.required", ("max", MaxTexts)).ToException();
            var language = RequestLanguage.Of(context);
            return new ItemList<string>([.. input.Items.Select(i => texts.Get(language, i.Key ?? "", i.Args))]);
        }).SignedIn().WithSummary("Sentences for keys with their values, in the language of `Accept-Language`; for programs without texts of their own");

        var drive = api.MapGroup("/me/drive").WithTags("Me").SignedIn();
        drive.MapGet("", async (HttpContext context, IAccess access, ClientService service, ISettings settings, CancellationToken ct) =>
                new DriveView(await service.StatusAsync(access, ct), $"/{WebDav.Root}/", !RequestConnection.IsInsecure(context), (await settings.GetAsync<GeneralSettings>(ct)).PublicUrl?.TrimEnd('/')))
            .WithSummary("Network drive: state, refused saves and working copies waiting to be checked in");
        drive.MapDelete("/refusals", async (IAccess access, ClientService service, CancellationToken ct) =>
        {
            await service.ClearRefusalsAsync(access, ct);
            return TypedResults.NoContent();
        }).WithSummary("Forget the refused saves");

        var watches = api.MapGroup("/me/watches").WithTags("Me").SignedIn();
        watches.MapGet("", async (IAccess access, WatchService service, CancellationToken ct) => new ItemList<WatchItem>(await service.ListAsync(access, ct))).WithSummary("Watched files and folders");
        watches.MapGet("/news", (IAccess access, WatchService service, CancellationToken ct) => service.NewsAsync(access, ct)).WithSummary("Changes by others to watched files and folders, newest first");
        watches.MapPost("/seen", async (SeenInput input, IAccess access, WatchService service, CancellationToken ct) =>
        {
            await service.SeenAsync(access, input.Position, ct);
            return TypedResults.NoContent();
        }).WithSummary("Mark everything up to a position as seen");
        watches.MapPut("/{kind}/{id}", async (string kind, string id, WatchInput input, IAccess access, WatchService service, CancellationToken ct) =>
        {
            await service.SetAsync(access, Kind(kind), id, input, ct);
            return TypedResults.NoContent();
        }).WithSummary("Watch a file or folder, optionally with mails");
        watches.MapDelete("/{kind}/{id}", async (string kind, string id, IAccess access, WatchService service, CancellationToken ct) =>
        {
            await service.RemoveAsync(access, Kind(kind), id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Stop watching a file or folder");
    }

    private const int MaxTexts = 100;

    private static string Kind(string kind) => kind is "file" or "folder" ? kind : throw ListRequest.BadParameter("kind");

    /// <summary>Schlüssel, zu denen ein Programm Sätze möchte.</summary>
    internal sealed record TextsInput(IReadOnlyList<TextInput>? Items);

    /// <summary>Ein Schlüssel mit seinen Werten, wie er in Antworten steht.</summary>
    internal sealed record TextInput(string? Key, IReadOnlyDictionary<string, object?>? Args);

    /// <summary>Bis hier gesehen.</summary>
    internal sealed record SeenInput(long Position);

    /// <summary>Zustand des Netzlaufwerks und wie es von hier aus zu erreichen ist.</summary>
    /// <param name="Status">Zustand.</param>
    /// <param name="Path">Pfad hinter der Adresse des Servers.</param>
    /// <param name="Secure">Der Browser ist verschlüsselt oder vom selben Rechner verbunden; nur so antwortet auch das Netzlaufwerk.</param>
    /// <param name="Address">Öffentliche Adresse des Servers für Programme; <c>null</c>, wenn keine eingetragen ist. Dann gilt die, unter der der Browser ihn erreicht.</param>
    internal sealed record DriveView(DriveStatus Status, string Path, bool Secure, string? Address);
}
