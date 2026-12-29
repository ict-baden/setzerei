// SPDX-License-Identifier: MIT
using Microsoft.AspNetCore.Mvc;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Hosting;

namespace Setzerei.Api;

/// <summary>Druckaufträge und Warteschlangen. Die Form der Druck-API von Plakette steht in <see cref="PlaketteApi"/>.</summary>
internal sealed class PrintingApi : IApiModule
{
    /// <summary>Längstes Warten auf einen Auftrag in einer Anfrage.</summary>
    internal const int MaxWaitSeconds = 60;

    private static readonly string[] Everyone = [Permissions.PrintSubmit, Permissions.HistoryViewOwn, Permissions.HistoryViewAll];

    public void Map(IEndpointRouteBuilder api)
    {
        var print = api.MapGroup("/print").WithTags("Printing").AddEndpointFilter(RequestLanguage.Apply);
        print.MapGet("/form", (string template, string? revision, IAccess access, PrintFormService forms, CancellationToken ct) => forms.GetAsync(access, template, revision, ct))
            .Require(Permissions.PrintSubmit).WithSummary("Input fields of a template");
        print.MapGet("/templates", (IAccess access, PrintFormService forms, ListRequest list, CancellationToken ct) => forms.TemplatesAsync(access, list.Query, ct)).Require(Permissions.PrintSubmit).WithSummary("Templates the caller may print");
        print.MapGet("/templates/recent", async (IAccess access, PrintFormService forms, CancellationToken ct) => new ItemList<PrintTemplate>(await forms.RecentAsync(access, ct))).Require(Permissions.PrintSubmit)
            .WithSummary("Templates the caller printed recently, the latest first");
        print.MapGet("/printers", async (IAccess access, PrintFormService forms, CancellationToken ct, double? width = null, double? height = null) =>
                new ItemList<PrintTarget>(await forms.TargetsAsync(access, width is { } mm ? new PrintPaper(mm, height) : null, ct))).Require(Permissions.PrintSubmit)
            .WithSummary("Printers and printer pools the caller may print on, with their state and, for a label of the given size in mm, whether it fits the loaded media");
        print.MapPost("/preview", PreviewAsync).Require(Permissions.PrintSubmit).Produces<byte[]>(200, "image/png").WithSummary("Preview image of a label with values");
        print.MapPost("/check", (PrintJobInput input, IAccess access, PrintJobService service, CancellationToken ct) => service.CheckAsync(access, input.ToRequest(access, null), ct))
            .Require(Permissions.PrintSubmit).LargeBody().WithSummary("Check values, printer and permissions without printing");
        print.MapPost("/pdf", (PrintJobInput input, IAccess access, PrintJobService service, CancellationToken ct) =>
                FileAsync(access, service, new PrintFileRequest { Kind = PrintFileKind.Pdf, Print = input.ToRequest(access, null) }, ct))
            .Require(Permissions.PrintSubmit).LargeBody().Produces<byte[]>(200, "application/pdf").WithSummary("Labels as a PDF instead of printing, one page per label");
        print.MapPost("/png", (PrintPngInput input, IAccess access, PrintJobService service, CancellationToken ct) =>
                FileAsync(access, service, new PrintFileRequest { Kind = PrintFileKind.Png, Dpi = input.Dpi, Print = input.ToRequest(access, null) }, ct))
            .Require(Permissions.PrintSubmit).LargeBody().Produces<byte[]>(200, "image/png", "application/zip").WithSummary("Labels as PNG images instead of printing: one image, or a ZIP file for several labels");
        print.MapPost("/raw", RawAsync).Require(Permissions.PrintRaw).LargeBody().Accepts<RawJobInput>("application/json", "application/octet-stream").Produces<PrintJobInfo>(201).Produces<PrintJobInfo>()
            .WithSummary("Send finished printer data");
        print.MapPost("/test", async (TestLabelInput input, HttpContext context, IAccess access, PrintJobService service, int? wait, CancellationToken ct) =>
        {
            var limit = Wait(wait);
            return await AnswerAsync(access, service, await service.TestAsync(access, new TestLabelRequest(input.Printer, input.WidthMm, input.HeightMm, Key(context)), ct), limit, ct);
        }).Require(Permissions.PrintSubmit, Permissions.PrintersManage).Produces<PrintJobInfo>(201).Produces<PrintJobInfo>().WithSummary("Print a test label that shows name, language and resolution of the printer");
        MapJobs(print.MapGroup("/jobs"));
        MapQueues(print.MapGroup("/queues"));
    }

    private static void MapJobs(RouteGroupBuilder jobs)
    {
        jobs.MapPost("", async (PrintJobInput input, HttpContext context, IAccess access, IPrintService service, int? wait, CancellationToken ct) =>
        {
            var limit = Wait(wait);
            return await AnswerAsync(access, service, await service.SubmitAsync(access, input.ToRequest(access, Key(context)), ct), limit, ct);
        }).Require(Permissions.PrintSubmit).LargeBody().Produces<PrintJobInfo>(201).Produces<PrintJobInfo>().WithSummary("Print");
        jobs.MapGet("", (IAccess access, PrintQueueService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).Require(Everyone).WithSummary("List print jobs");
        jobs.MapGet("/{id}", async (string id, IAccess access, PrintQueueService queues, IPrintService service, int? wait, CancellationToken ct) =>
        {
            if (Wait(wait) is { } limit) await service.WaitAsync(access, id, limit, ct);
            return await queues.GetAsync(access, id, ct);
        }).Require(Everyone).WithSummary("Get a print job, optionally waiting for its result");
        jobs.MapGet("/{id}/preview", JobPreviewAsync).Require(Everyone).Produces<byte[]>(200, "image/png").WithSummary("Preview image of a printed label");
        jobs.MapPost("/{id}/control", (string id, JobControlInput input, IAccess access, IPrintService service, CancellationToken ct) =>
            service.ControlAsync(access, id, input.Action ?? throw new Validation().Add("action", "common.required").ToException(), input.Comment, ct)).Require(Everyone).WithSummary("Hold, release, retry, cancel or settle a job");
        jobs.MapPost("/{id}/move", (string id, JobMoveInput input, IAccess access, PrintQueueService service, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Printer)) throw new Validation().Add("printer", "common.required").ToException();
            return service.MoveAsync(access, id, input.Printer.Trim(), ct);
        }).Require(Everyone).WithSummary("Move a waiting job to another printer");
        jobs.MapPost("/{id}/order", (string id, JobOrderInput input, IAccess access, PrintQueueService service, CancellationToken ct) =>
            service.OrderAsync(access, id, input.Move ?? throw new Validation().Add("move", "common.required").ToException(), ct)).Require(Everyone).WithSummary("Change the position of a job in its queue");
        jobs.MapPost("/{id}/reprint", async (string id, ReprintInput input, HttpContext context, IAccess access, IPrintService service, int? wait, CancellationToken ct) =>
        {
            var limit = Wait(wait);
            return await AnswerAsync(access, service, await service.ReprintAsync(access, id, input.ToRequest(Key(context)), ct), limit, ct);
        }).Require(Permissions.HistoryReprint).Produces<PrintJobInfo>(201).Produces<PrintJobInfo>().WithSummary("Print a job again");
        jobs.MapPost("/bulk", (BulkRequest input, IAccess access, IPrintService service, CancellationToken ct) =>
        {
            var (name, ids) = input.Checked();
            PrintJobAction action = name switch
            {
                "hold" => PrintJobAction.Hold,
                "release" => PrintJobAction.Release,
                "retry" => PrintJobAction.Retry,
                "cancel" => PrintJobAction.Cancel,
                _ => throw new Validation().Add("action", "common.unknownValue").ToException(),
            };
            return BulkResult.RunAsync(ids, id => service.ControlAsync(access, id, action, null, ct));
        }).Require(Everyone).WithSummary("Hold, release, retry or cancel several jobs");
    }

    private static void MapQueues(RouteGroupBuilder queues)
    {
        queues.MapGet("", async (IAccess access, PrintQueueService service, CancellationToken ct) => new ItemList<PrintQueueInfo>(await service.QueuesAsync(access, ct))).SignedIn().WithSummary("Queues of all visible printers");
        queues.MapPost("/{printerId}/hold", async (string printerId, QueueHoldInput? input, IAccess access, PrintQueueService service, CancellationToken ct) =>
        {
            await service.SetHeldAsync(access, printerId, true, input?.Reason, ct);
            return TypedResults.NoContent();
        }).SignedIn().WithSummary("Hold a queue: jobs are accepted but not sent");
        queues.MapPost("/{printerId}/continue", async (string printerId, IAccess access, PrintQueueService service, CancellationToken ct) =>
        {
            await service.SetHeldAsync(access, printerId, false, null, ct);
            return TypedResults.NoContent();
        }).SignedIn().WithSummary("Continue a held queue");
        queues.MapPost("/{printerId}/clear", async (string printerId, IAccess access, PrintQueueService service, CancellationToken ct) => new ClearedQueue(await service.ClearAsync(access, printerId, ct)))
            .SignedIn().WithSummary("Cancel all jobs of a queue that are not being sent");
    }

    /// <summary>Wiederholschlüssel aus der Kopfzeile.</summary>
    internal static string? Key(HttpContext context) => context.Request.Headers["Idempotency-Key"] is [{ Length: > 0 } key, ..] ? key : null;

    /// <summary>Wartezeit aus <c>?wait=</c> in Sekunden.</summary>
    internal static TimeSpan? Wait(int? seconds) => seconds switch
    {
        null or 0 => null,
        > 0 and <= MaxWaitSeconds => TimeSpan.FromSeconds(seconds.Value),
        _ => throw ListRequest.BadParameter("wait"),
    };

    /// <summary>Herkunft eines Auftrags über die API.</summary>
    internal static PrintSource SourceOf(IAccess access) => access.Actor.Kind == ActorKind.ApiClient ? PrintSource.Api : PrintSource.Web;

    private static async Task<IResult> FileAsync(IAccess access, PrintJobService service, PrintFileRequest request, CancellationToken ct)
    {
        var file = await service.FileAsync(access, request, ct);
        return TypedResults.File(file.Bytes, file.MediaType, file.FileName);
    }

    /// <summary>201 für einen neuen, 200 für einen wiederholten Auftrag.</summary>
    private static async Task<IResult> AnswerAsync(IAccess access, IPrintService service, PrintJobInfo job, TimeSpan? wait, CancellationToken ct)
    {
        if (wait is { } limit) job = await service.WaitAsync(access, job.Id, limit, ct) with { Repeated = job.Repeated };
        return job.Repeated ? TypedResults.Ok(job) : TypedResults.Created($"/api/v1/print/jobs/{job.Id}", job);
    }

    private static async Task<IResult> PreviewAsync(PreviewInput input, HttpContext context, IAccess access, CancellationToken ct, [FromServices] ILibrary? library, [FromServices] IPreviewRenderer? renderer, PrintDataBuilder builder)
    {
        if (library is null || renderer is null) throw CommonErrors.NotFound.Error();
        var v = new Validation();
        var name = v.Required("template", input.Template, 1000);
        v.ThrowIfInvalid();
        var template = await library.GetForPrintAsync(access, name, input.Revision, TemplateUse.Print, ct);
        var image = await renderer.RenderAsync(access, new PreviewRequest
        {
            Template = template,
            Values = input.Values ?? new Dictionary<string, string>(),
            Copy = Math.Clamp(input.Index ?? 0, 0, 99_999),
            Quantity = input.Quantity is { } quantity ? Math.Clamp(quantity, 1, 100_000) : null,
            Remembered = await builder.RememberedValuesAsync(template.File.Id, ct, follows: SourceOf(access) == PrintSource.Api),
            MaxSize = Math.Clamp(input.MaxSize ?? 1200, 64, 4000),
            PrinterId = input.PrinterId,
        }, ct);
        return Image(context, image);
    }

    private static async Task<IResult> JobPreviewAsync(string id, HttpContext context, IAccess access, PrintQueueService queues, int? index, int? maxSize, CancellationToken ct, [FromServices] ILibrary? library, [FromServices] IPreviewRenderer? renderer)
    {
        if (library is null || renderer is null) throw CommonErrors.NotFound.Error();
        var (fileId, revision, input, printerId) = await queues.PreviewSourceAsync(access, id, ct);
        var template = await library.GetForPrintAsync(access, fileId, revision, TemplateUse.Preview, ct);
        var number = Math.Max(0, index ?? 0);
        var values = new Dictionary<string, string>(input.Values, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, start) in input.CounterStarts) values[name] = start.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var quantity = input.Quantity;
        if (input.Records is { Count: > 0 } records)
        {
            // Werte des Satzes, aber über alle Sätze gezählt: Zähler laufen im Auftrag durch.
            quantity *= records.Count;
            number = Math.Min(number, quantity - 1);
            foreach (var (name, value) in records[number / input.Quantity]) values[name] = value;
        }
        var image = await renderer.RenderAsync(access, new PreviewRequest
        {
            Template = template, Values = values, Copy = number, Quantity = quantity, Globals = input.Globals, Remembered = input.Remembered, MaxSize = Math.Clamp(maxSize ?? 1200, 64, 4000), PrinterId = printerId,
        }, ct);
        return Image(context, image);
    }

    internal static IResult Image(HttpContext context, PreviewImage image)
    {
        context.Response.Headers.CacheControl = "private, no-cache";
        return TypedResults.File(image.Png, "image/png", entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{image.Tag}\""));
    }

    /// <summary>Fertige Druckdaten: als JSON mit Base64 oder unmittelbar als Rumpf, die Angaben dann in der Adresse.</summary>
    private static async Task<IResult> RawAsync(HttpContext context, IAccess access, IPrintService service, int? wait, string? printer, string? jobName, int? labels, string? user, string? computer, CancellationToken ct)
    {
        var limit = Wait(wait);
        RawJobInput input;
        if (context.Request.HasJsonContentType())
        {
            input = await context.Request.ReadFromJsonAsync<RawJobInput>(ct) ?? throw CommonErrors.BadRequest.Error();
        }
        else
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, ct);
            input = new RawJobInput { Printer = printer, Data = body.ToArray(), JobName = jobName, Labels = labels, OnBehalfOf = user, Computer = computer };
        }
        var job = await service.SubmitRawAsync(access, new RawPrintRequest
        {
            Printer = input.Printer ?? "",
            Data = input.Data ?? [],
            Labels = input.Labels ?? 0,
            JobName = input.JobName,
            OnBehalfOf = input.OnBehalfOf,
            Computer = input.Computer,
            Metadata = input.Metadata ?? new Dictionary<string, string>(),
            Source = SourceOf(access),
            IdempotencyKey = Key(context),
        }, ct);
        return await AnswerAsync(access, service, job, limit, ct);
    }
}

/// <summary>Testetikett über die API.</summary>
internal sealed record TestLabelInput(string? Printer, double? WidthMm = null, double? HeightMm = null);

/// <summary>Druckwunsch über die API.</summary>
internal record PrintJobInput
{
    public string? Template { get; init; }

    public string? Revision { get; init; }

    /// <summary>Kennung der Fassung, die der Aufrufer gesehen hat; eine andere wird nicht gedruckt.</summary>
    public string? ExpectedRevisionId { get; init; }

    public string? Printer { get; init; }

    public int? Quantity { get; init; }

    public int? Copies { get; init; }

    public IReadOnlyDictionary<string, string>? Values { get; init; }

    public IReadOnlyDictionary<string, long>? CounterStarts { get; init; }

    public IReadOnlyList<IReadOnlyDictionary<string, string>>? Records { get; init; }

    public string? JobName { get; init; }

    public int? Priority { get; init; }

    public DateTimeOffset? HoldUntil { get; init; }

    public string? OnBehalfOf { get; init; }

    public string? Computer { get; init; }

    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    public PrintRequest ToRequest(IAccess access, string? key) => new()
    {
        Template = Template ?? "",
        Revision = Revision,
        ExpectedRevisionId = ExpectedRevisionId,
        Printer = Printer,
        Quantity = Quantity ?? 1,
        Copies = Copies ?? 1,
        Values = Values ?? new Dictionary<string, string>(),
        CounterStarts = CounterStarts ?? new Dictionary<string, long>(),
        Records = Records,
        JobName = JobName,
        Priority = Priority ?? 0,
        HoldUntil = HoldUntil,
        OnBehalfOf = OnBehalfOf,
        Computer = Computer,
        Metadata = Metadata ?? new Dictionary<string, string>(),
        Source = PrintingApi.SourceOf(access),
        IdempotencyKey = key,
    };
}

/// <summary>Etiketten als Bilder: ein Druckwunsch, für den kein Drucker nötig ist.</summary>
internal sealed record PrintPngInput : PrintJobInput
{
    /// <summary>Punkte je Zoll; ohne Angabe die Auflösung der Vorlage.</summary>
    public int? Dpi { get; init; }
}

/// <summary>Werte für ein Vorschaubild.</summary>
internal sealed record PreviewInput
{
    public string? Template { get; init; }

    public string? Revision { get; init; }

    public string? PrinterId { get; init; }

    public IReadOnlyDictionary<string, string>? Values { get; init; }

    /// <summary>Welches Etikett der Menge, ab 0.</summary>
    public int? Index { get; init; }

    /// <summary>Menge des Auftrags, für Angaben wie „1 von 10“.</summary>
    public int? Quantity { get; init; }

    public int? MaxSize { get; init; }
}

/// <summary>Fertige Druckdaten, in JSON als Base64.</summary>
internal sealed record RawJobInput
{
    public string? Printer { get; init; }

    public byte[]? Data { get; init; }

    public int? Labels { get; init; }

    public string? JobName { get; init; }

    public string? OnBehalfOf { get; init; }

    public string? Computer { get; init; }

    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>Aktion auf einen Auftrag.</summary>
internal sealed record JobControlInput(PrintJobAction? Action, string? Comment);

/// <summary>Anderer Drucker.</summary>
internal sealed record JobMoveInput(string? Printer);

/// <summary>Warum eine Warteschlange angehalten wird; die Angabe ist freiwillig.</summary>
internal sealed record QueueHoldInput(string? Reason);

/// <summary>Neuer Platz.</summary>
internal sealed record JobOrderInput(QueueMove? Move);

/// <summary>Abgebrochene Aufträge.</summary>
internal sealed record ClearedQueue(int Canceled);

/// <summary>Nachdruck über die API.</summary>
internal sealed record ReprintInput
{
    public string? Printer { get; init; }

    public string? Reason { get; init; }

    public bool? Regenerate { get; init; }

    public IReadOnlyList<int>? Labels { get; init; }

    public int? Copies { get; init; }

    public string? OnBehalfOf { get; init; }

    public string? Computer { get; init; }

    public ReprintRequest ToRequest(string? key) => new()
    {
        Printer = Printer, Reason = Reason, Regenerate = Regenerate ?? false, Labels = Labels, Copies = Copies, OnBehalfOf = OnBehalfOf, Computer = Computer, IdempotencyKey = key,
    };
}
