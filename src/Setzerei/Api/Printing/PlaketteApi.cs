// SPDX-License-Identifier: MIT
using System.Net.Mime;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Plakette.Core.Data;
using Plakette.Core.Model;
using Plakette.Core.Production;
using Setzerei.Core;
using Setzerei.Core.Library;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Hosting;

namespace Setzerei.Api;

/// <summary>
/// Druck-API in der Form von Plakette: dieselben Pfade, Rümpfe und Antworten, damit vorhandene Anbindungen nur Adresse und Schlüssel
/// wechseln. Zusätzlich nimmt sie CSV und XML an, kann auf das Ergebnis warten und nennt Auftrag und Zustand.
/// </summary>
internal sealed class PlaketteApi : IApiModule
{
    /// <summary>Aufträge je Aufruf; mehr Datensätze gehen mit <c>combine=1</c> als ein Auftrag.</summary>
    private const int MaxJobs = 1000;

    private const int MaxTemplates = 1000;

    public void Map(IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("").WithTags("Print API (Plakette)").Require(Permissions.PrintSubmit).AddEndpointFilter(RequestLanguage.Apply).WithMetadata(new PlaketteAnswers());
        group.MapGet("/status", StatusAsync).WithSummary("Version and printers");
        group.MapGet("/templates", TemplatesAsync).WithSummary("Templates the caller may print");
        group.MapGet("/templates/{**name}", TemplateAsync).WithSummary("Variables of a template");
        group.MapPost("/print", PrintAsync).LargeBody().Accepts<JsonElement>("application/json", "text/csv", "application/xml").WithSummary("Print one or several jobs");
        group.MapPost("/zpl", ZplAsync).LargeBody().Accepts<JsonElement>("application/json", "text/csv", "application/xml").Produces<string>(200, MediaTypeNames.Text.Plain).WithSummary("Printer data of one job, nothing is printed");
    }

    private static async Task<PlaketteStatus> StatusAsync(IAccess access, CancellationToken ct, [FromServices] IPrinterDirectory? directory) => new()
    {
        Version = ProductInfo.Version,
        Printers = directory is null ? [] : [.. (await directory.ListAsync(access, PrinterRight.Print, ct)).Select(p => new PlakettePrinter(p.Id, p.Name, EnumText.Of(p.Connection), false))],
    };

    private static async Task<PlaketteTemplates> TemplatesAsync(IAccess access, CancellationToken ct, [FromServices] ILibrary? library)
    {
        var found = new List<PlaketteTemplate>();
        string? cursor = null;
        while (library is not null && found.Count < MaxTemplates)
        {
            var page = await library.TemplatesAsync(access, limit: 500, cursor: cursor, ct: ct);
            found.AddRange(page.Items.Select(t => new PlaketteTemplate(t.Path, t.PublishedRevision is not null, t.PublishedRevision ?? t.Revision)));
            if (page.Next is null) break;
            cursor = page.Next;
        }
        return new PlaketteTemplates([.. found.Take(MaxTemplates)]);
    }

    private static async Task<PlaketteTemplateInfo> TemplateAsync(string name, IAccess access, CancellationToken ct, [FromServices] ILibrary? library, [FromServices] ITemplateGuard? guard)
    {
        if (library is null || guard is null) throw CommonErrors.NotFound.Error();
        var file = await library.GetForPrintAsync(access, Uri.UnescapeDataString(name), null, TemplateUse.Print, ct);
        using var guarded = await guard.OpenAsync(access, file, TemplateUse.Print, ct);
        return new PlaketteTemplateInfo(file.File.Path, [.. guarded.Document.Variables.Where(v => v is not null).Select(VariableOf)]);
    }

    private static PlaketteVariable VariableOf(Variable variable)
    {
        var type = variable.GetType().Name;
        type = type.EndsWith("Variable", StringComparison.Ordinal) ? type[..^"Variable".Length] : type;
        var common = new PlaketteVariable { Name = variable.Name, Type = JsonNamingPolicy.CamelCase.ConvertName(type) };
        return variable switch
        {
            PromptVariable prompt => common with { Prompt = prompt.Prompt, Required = prompt.Required, Default = prompt.DefaultValue },
            CounterVariable { PromptForStart: true } => common with { Start = true },
            _ => common,
        };
    }

    private static async Task<IResult> PrintAsync(
        HttpContext context, IAccess access, IPrintService service, PrintFormService forms, ITexts texts, string? label, string? template, string? printer, string? user, string? computer, int? wait, int? combine,
        CancellationToken ct)
    {
        var limit = PrintingApi.Wait(wait);
        var jobs = await ReadAsync(context, label ?? template, printer, ct);
        var requests = new List<PrintRequest>();
        var key = PrintingApi.Key(context);
        if (combine is 1)
        {
            requests.Add(await RequestAsync(access, forms, jobs, user, computer, key, ct));
        }
        else
        {
            if (jobs.Count > MaxJobs) throw PrintingErrors.JobCount.With(("max", MaxJobs), ("found", jobs.Count));
            for (var i = 0; i < jobs.Count; i++)
            {
                requests.Add(await RequestAsync(access, forms, [jobs[i]], user, computer, key is null || jobs.Count == 1 ? key : $"{key}#{i + 1}", ct));
            }
        }

        // Jeder Auftrag für sich: Was angenommen ist, bleibt es, auch wenn ein späterer scheitert.
        var language = RequestLanguage.Of(context);
        var accepted = new List<(PrintJobInfo? Job, string? Error, string? Code)>();
        foreach (var request in requests)
        {
            try
            {
                accepted.Add((await service.SubmitAsync(access, request, ct), null, null));
            }
            catch (ApiException ex) when (ex.Status is >= 400 and < 500 && !ct.IsCancellationRequested)
            {
                accepted.Add((null, PlaketteAnswers.TextOf(texts, language, ex), ex.Code));
            }
        }
        var results = new List<PlaketteResult>();
        var until = limit is { } time ? DateTime.UtcNow + time : (DateTime?)null;
        foreach (var (job, error, code) in accepted)
        {
            if (job is null)
            {
                results.Add(new PlaketteResult { Ok = false, Message = error!, Code = code });
                continue;
            }
            var state = job;
            if (until is { } end && end - DateTime.UtcNow is var left && left > TimeSpan.Zero) state = await service.WaitAsync(access, job.Id, left, ct);
            var ok = state.State is not (PrintJobState.Unclear or PrintJobState.Failed or PrintJobState.Canceled);
            var message = texts.Get(language, $"printing.answer.{EnumText.Of(state.State)}", new Dictionary<string, object?> { ["printer"] = state.Printer.Name, ["count"] = state.Labels });
            if (state.Error is { } reason) message += " " + texts.Get(language, reason.Key, reason.Args);
            results.Add(new PlaketteResult { Ok = ok, Message = message, Labels = state.Labels, JobId = state.Id, State = state.State, Code = state.Error?.Code });
        }
        var all = results.All(r => r.Ok);
        return Results.Json(new PlaketteResults(all, results), SetzereiJson.Api, statusCode: all ? 200 : 422);
    }

    private static async Task<IResult> ZplAsync(
        HttpContext context, IAccess access, IPrintService service, PrintFormService forms, string? label, string? template, string? printer, string? user, string? computer, CancellationToken ct)
    {
        var jobs = await ReadAsync(context, label ?? template, printer, ct);
        if (jobs.Count != 1) throw PrintingErrors.JobCount.With(("max", 1), ("found", jobs.Count));
        var data = await service.RenderAsync(access, await RequestAsync(access, forms, jobs, user, computer, null, ct), ct);
        if (data.Language != EnumText.Of(PrinterLanguage.Zpl)) throw PrintingErrors.NotZpl.Error();
        return TypedResults.Bytes(data.Bytes, "text/plain; charset=utf-8");
    }

    /// <summary>Liest den Rumpf nach seinem <c>Content-Type</c>; fehlt er oder passt er nicht, entscheidet der Inhalt.</summary>
    private static async Task<IReadOnlyList<ProductionJob>> ReadAsync(HttpContext context, string? label, string? printer, CancellationToken ct)
    {
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body, ct);
        if (body.Length > CommandFiles.MaxBytes) throw CommonErrors.TooLarge.Error();
        try
        {
            var text = CommandFiles.Decode(body.ToArray());
            var type = context.Request.ContentType?.Split(';')[0].Trim().ToLowerInvariant();
            // Weitere Formate (Zeilenbefehle, Name=Wert) gelten nur in überwachten Ordnern, nicht hier.
            var format = type is "text/csv" ? CommandFileFormat.Csv : CommandFiles.Detect(type is not null && type.EndsWith("json", StringComparison.Ordinal) ? "x.json" : type is not null && type.EndsWith("xml", StringComparison.Ordinal) ? "x.xml" : "", text);
            if (string.IsNullOrWhiteSpace(text)) format = CommandFileFormat.Json;
            if (format is CommandFileFormat.Job or CommandFileFormat.KeyValue) throw CommonErrors.UnsupportedMedia.Error();
            var jobs = CommandFiles.Parse(text, "", format, null, ct);
            if (jobs.Count == 0) throw PrintingErrors.JobCount.With(("max", MaxJobs), ("found", 0));
            if (jobs.FirstOrDefault(j => j.PrintToFile is not null) is not null) throw PrintingErrors.PrintToFile.Error();
            return [.. jobs.Select(j => j with { Template = j.Template ?? label, Printer = j.Printer ?? printer })];
        }
        catch (CommandFileException ex)
        {
            throw PrintingErrors.CommandFile.With(("message", ex.Message));
        }
    }

    /// <summary>Ein Druckwunsch aus einem Auftrag, oder aus mehreren mit gleichen Angaben als Datensätze.</summary>
    private static async Task<PrintRequest> RequestAsync(IAccess access, PrintFormService forms, IReadOnlyList<ProductionJob> jobs, string? user, string? computer, string? key, CancellationToken ct)
    {
        var first = jobs[0];
        if (jobs.Any(j => j.Template != first.Template || j.Printer != first.Printer || (j.Quantity ?? 1) != (first.Quantity ?? 1) || (j.Copies ?? 1) != (first.Copies ?? 1)))
        {
            throw new Validation().Add("combine", "printing.combineMixed").ToException();
        }
        IReadOnlySet<string>? names = null;
        if (jobs.Any(j => !j.Strict) && first.Template is not null) names = await forms.NamesAsync(access, first.Template, ct);
        var records = jobs.Select(j =>
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in j.Variables)
            {
                if (j.Strict || names is null || names.Contains(name)) values[name] = value; // weitere Spalten einer Tabelle stören nicht
            }
            return (IReadOnlyDictionary<string, string>)values;
        }).ToList();
        return new PrintRequest
        {
            Template = first.Template ?? "",
            Printer = first.Printer,
            Quantity = first.Quantity ?? 1,
            Copies = first.Copies ?? 1,
            JobName = first.JobName,
            Values = records.Count == 1 ? records[0] : new Dictionary<string, string>(),
            Records = records.Count == 1 ? null : records,
            OnBehalfOf = user,
            Computer = computer,
            Source = PrintingApi.SourceOf(access),
            IdempotencyKey = key,
        };
    }
}

/// <summary>Kennzeichnet Endpunkte, die Fehler in der Form von Plakette melden: <c>{ "ok": false, "error": "Text" }</c>.</summary>
internal sealed record PlaketteAnswers
{
    /// <summary>Schreibt einen Fehler; Status und Kopfzeilen sind schon gesetzt.</summary>
    public static Task WriteErrorAsync(HttpContext context, ApiException error)
    {
        var texts = context.RequestServices.GetRequiredService<ITexts>();
        var body = new PlaketteError(TextOf(texts, RequestLanguage.Of(context), error), error.Code, context.TraceIdentifier);
        return context.Response.WriteAsJsonAsync(body, SetzereiJson.Api, context.RequestAborted);
    }

    /// <summary>Ein Fehler als Satz; Feldfehler mit dem Namen des Felds, wo ihn der Text nicht schon nennt.</summary>
    public static string TextOf(ITexts texts, string language, ApiException error)
    {
        var text = texts.Get(language, error.Key, error.Args);
        if (error.Fields is not { Count: > 0 } fields) return text;
        return text + " " + string.Join(" ", fields.SelectMany(f => f.Value.Select(e =>
        {
            var reason = texts.Get(language, e.Key, e.Args);
            return e.Key == "printing.data" ? reason : $"{f.Key}: {reason}";
        })).Take(10));
    }
}

/// <summary>Fehler in der Form von Plakette, ergänzt um Code und Kennung der Anfrage.</summary>
internal sealed record PlaketteError(string Error, string Code, string RequestId)
{
    [JsonPropertyOrder(-1)]
    public bool Ok { get; } = false;
}

/// <summary>Antwort auf <c>GET /status</c>.</summary>
internal sealed record PlaketteStatus
{
    public bool Ok { get; } = true;

    public required string Version { get; init; }

    public bool ReadOnly { get; init; }

    public bool ApprovalLock { get; init; }

    public required IReadOnlyList<PlakettePrinter> Printers { get; init; }
}

/// <summary>Drucker, auf dem der Aufrufer drucken darf.</summary>
internal sealed record PlakettePrinter(string Id, string Name, string Kind, bool Default);

/// <summary>Antwort auf <c>GET /templates</c>.</summary>
internal sealed record PlaketteTemplates(IReadOnlyList<PlaketteTemplate> Templates)
{
    [JsonPropertyOrder(-1)]
    public bool Ok { get; } = true;
}

/// <summary>Druckbare Vorlage.</summary>
internal sealed record PlaketteTemplate(string Name, bool Approved, string Revision);

/// <summary>Antwort auf <c>GET /templates/{name}</c>.</summary>
internal sealed record PlaketteTemplateInfo(string Name, IReadOnlyList<PlaketteVariable> Variables)
{
    [JsonPropertyOrder(-1)]
    public bool Ok { get; } = true;
}

/// <summary>Variable einer Vorlage.</summary>
internal sealed record PlaketteVariable
{
    public required string Name { get; init; }

    public required string Type { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Prompt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Required { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Default { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Start { get; init; }
}

/// <summary>Antwort auf <c>POST /print</c>.</summary>
internal sealed record PlaketteResults(bool Ok, IReadOnlyList<PlaketteResult> Results);

/// <summary>Ergebnis eines Auftrags.</summary>
internal sealed record PlaketteResult
{
    public required bool Ok { get; init; }

    public required string Message { get; init; }

    public int Labels { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JobId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PrintJobState? State { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }
}
