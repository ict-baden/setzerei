// SPDX-License-Identifier: MIT
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Core.Automation;

/// <summary>Anfrage einer Vorschau: ein Entwurf und Beispieldaten.</summary>
public sealed record AutomationPreviewRequest
{
    /// <summary>Entwurf, auch ungespeichert.</summary>
    public AutomationDefinition? Definition { get; init; }

    /// <summary>Automatik, zu der er gehört.</summary>
    public string? AutomationId { get; init; }

    /// <summary>Beispiel als Text.</summary>
    public string? Text { get; init; }

    /// <summary>Beispiel als Bytes; geht vor <see cref="Text"/>.</summary>
    public byte[]? Data { get; init; }

    /// <summary>Name der Beispieldatei.</summary>
    public string? FileName { get; init; }

    /// <summary>Statt eines Beispiels die Eingabe dieser Ausführung.</summary>
    public string? RunId { get; init; }

    /// <summary>Druckauftrag, dessen Etikett gezeigt wird (ab 0).</summary>
    public int Job { get; init; }

    /// <summary>Etikett darin (ab 0).</summary>
    public int Record { get; init; }
}

/// <summary>Fehler in der Vorschau.</summary>
/// <param name="Record">Datensatz ab 1; <c>null</c>, wenn die ganze Eingabe gemeint ist.</param>
/// <param name="Step">Druck ab 0.</param>
/// <param name="Error">Fehler.</param>
/// <param name="Fields">Einzelheiten nach Feld der Vorlage.</param>
public sealed record PreviewProblem(int? Record, int? Step, ErrorInfo Error, IReadOnlyDictionary<string, IReadOnlyList<FieldError>>? Fields);

/// <summary>Druckauftrag in der Vorschau.</summary>
public sealed record PreviewJob
{
    /// <summary>Druck ab 0.</summary>
    public required int Step { get; init; }

    /// <summary>Erster Datensatz ab 1.</summary>
    public required int FirstRecord { get; init; }

    /// <summary>Vorlage.</summary>
    public required NamedRef Template { get; init; }

    /// <summary>Drucker, wie ihn die Automatik nennt; <c>null</c> = der in der Vorlage hinterlegte.</summary>
    public string? Printer { get; init; }

    /// <summary>Etiketten je Datensatz.</summary>
    public required int Quantity { get; init; }

    /// <summary>Kopien.</summary>
    public required int Copies { get; init; }

    /// <summary>Etiketten insgesamt.</summary>
    public required int Labels { get; init; }

    /// <summary>Werte der ersten Etiketten.</summary>
    public required IReadOnlyList<IReadOnlyDictionary<string, string>> Values { get; init; }
}

/// <summary>Vorschau: gelesene Werte und was daraus gedruckt würde.</summary>
public sealed record AutomationPreview
{
    /// <summary>Felder in der Reihenfolge der Eingabe.</summary>
    public required IReadOnlyList<string> Fields { get; init; }

    /// <summary>Erste Datensätze.</summary>
    public required IReadOnlyList<IReadOnlyDictionary<string, string>> Records { get; init; }

    /// <summary>Datensätze insgesamt.</summary>
    public required int RecordCount { get; init; }

    /// <summary>Datensätze ohne Druck.</summary>
    public required int Skipped { get; init; }

    /// <summary>Erste Druckaufträge.</summary>
    public required IReadOnlyList<PreviewJob> Jobs { get; init; }

    /// <summary>Druckaufträge insgesamt.</summary>
    public required int JobCount { get; init; }

    /// <summary>Etiketten insgesamt.</summary>
    public required long Labels { get; init; }

    /// <summary>Fehler.</summary>
    public required IReadOnlyList<PreviewProblem> Errors { get; init; }

    /// <summary>Wege, an denen JSON oder XML in Datensätze geteilt werden kann.</summary>
    public required IReadOnlyList<string> RecordPaths { get; init; }

    /// <summary>Anfang des Beispiels als Text.</summary>
    public required string Text { get; init; }

    /// <summary>Dauer von Lesen und Planen.</summary>
    public required long Milliseconds { get; init; }
}

/// <summary>Ergebnis einer Quellenprobe.</summary>
/// <param name="Ok">Erreichbar.</param>
/// <param name="Error">Fehler.</param>
/// <param name="Sample">Erste Eingabe als Beispiel: jüngste Datei, erste Zeile oder jüngste passende Mail.</param>
/// <param name="SampleName">Name dazu.</param>
/// <param name="Count">Was gerade wartet, wenn die Quelle es sagen kann.</param>
public sealed record SourceTestResult(bool Ok, ErrorInfo? Error, byte[]? Sample = null, string? SampleName = null, int? Count = null);

/// <summary>
/// Zeigt vor dem ersten Druck, was eine Automatik aus einem Beispiel macht: gelesene Werte, Druckaufträge, fertiges Etikett. Druckt nichts, zählt
/// nichts und verändert die Quelle nicht.
/// </summary>
internal sealed class PreviewService(
    Runner runner, AutomationService automations, RunService runs, ISettings settings, ISecretProtector secrets, Db db, PrintDataBuilder builder, Clock clock, PrintJobService prints, EngineTimes times, ILogger<PreviewService> log, IDataConnections? connections = null, ILibrary? library = null, IPreviewRenderer? renderer = null)
{
    private const int MaxRecords = 50;
    private const int MaxJobs = 50;

    /// <summary>So viele Datensätze plant die Vorschau; mehr sieht sich niemand an.</summary>
    private const int MaxPlanned = 2000;

    /// <summary>So viele Druckaufträge prüft die Vorschau wie vor dem Druck: Pflichtfelder, Zeichen, Drucker, Rechte.</summary>
    private const int MaxChecked = 20;

    /// <summary>Vorschau zu einem Beispiel.</summary>
    public async Task<AutomationPreview> PreviewAsync(IAccess access, AutomationPreviewRequest request, CancellationToken ct = default)
    {
        var (definition, bytes, name, facts) = await PrepareAsync(access, request, ct);
        var started = clock.Time.GetTimestamp();
        var errors = new List<RecordError>();
        InputData? input = null;
        PrintPlan? plan = null;
        PreviewProblem? whole = null;
        try
        {
            plan = await runner.PlanAsync(access, definition, bytes, facts, ct, errors, i => input = i, MaxPlanned);
            foreach (var job in plan.Jobs.Take(MaxChecked))
            {
                try
                {
                    await prints.CheckAsync(access, job.ToRequest(facts.Automation, "", null) with { IdempotencyKey = null }, ct);
                }
                catch (ApiException ex)
                {
                    errors.AddRange(job.Locate(ex).Take(100));
                }
            }
        }
        catch (ApiException ex)
        {
            whole = new PreviewProblem(null, null, ex.ToInfo(), ex.Fields);
        }
        var format = Runner.FormatOf(definition);
        IReadOnlyList<string> paths = [];
        if (format.Kind is InputFormat.Json or InputFormat.Xml)
        {
            try
            {
                paths = InputReader.RecordPaths(format, bytes, ct);
            }
            catch (ApiException)
            {
                // Der Fehler steht schon in whole.
            }
        }
        return new AutomationPreview
        {
            Fields = input?.Fields ?? [], Records = [.. (input?.Records ?? []).Take(MaxRecords)], RecordCount = input?.Records.Count ?? 0, Skipped = plan?.Skipped ?? 0, JobCount = plan?.Jobs.Count ?? 0, Labels = plan?.Jobs.Sum(j => (long)j.Labels * j.Copies) ?? 0,
            Jobs = [.. (plan?.Jobs ?? []).Take(MaxJobs).Select(j => new PreviewJob { Step = j.Step, FirstRecord = j.FirstRecord, Template = j.Template, Printer = j.Printer, Quantity = j.Quantity, Copies = j.Copies, Labels = j.Labels * j.Copies, Values = [.. j.Records.Take(MaxRecords)] })],
            Errors = whole is null ? [.. errors.OrderBy(e => e.Record).Take(100).Select(e => new PreviewProblem(e.Record, e.Step, e.Error.ToInfo(), e.Error.Fields))] : [whole, .. errors.Select(e => new PreviewProblem(e.Record, e.Step, e.Error.ToInfo(), e.Error.Fields))],
            RecordPaths = paths, Text = RunService.Text(bytes), Milliseconds = (long)clock.Time.GetElapsedTime(started).TotalMilliseconds,
        };
    }

    /// <summary>Fertiges Etikett zu einem Beispiel.</summary>
    public async Task<PreviewImage> LabelAsync(IAccess access, AutomationPreviewRequest request, int maxSize, CancellationToken ct = default)
    {
        if (library is null || renderer is null) throw CommonErrors.NotFound.Error();
        var (definition, bytes, _, facts) = await PrepareAsync(access, request, ct);
        var plan = await runner.PlanAsync(access, definition, bytes, facts, ct, [], limit: MaxPlanned);
        var job = plan.Jobs.ElementAtOrDefault(request.Job) ?? throw CommonErrors.NotFound.Error();
        var record = Math.Clamp(request.Record, 0, job.Records.Count - 1);
        var template = await library.GetForPrintAsync(access, job.Template.Id, null, TemplateUse.Print, ct);
        return await renderer.RenderAsync(access, new PreviewRequest
        {
            Template = template, Values = job.Records[record], Copy = record * job.Quantity, Quantity = job.Labels, Remembered = await builder.RememberedValuesAsync(template.File.Id, ct, follows: true), MaxSize = Math.Clamp(maxSize, 64, 4000),
        }, ct);
    }

    /// <summary>Vorschlag für den Aufbau eines Beispiels.</summary>
    public async Task<FormatDefinition> SuggestAsync(IAccess access, AutomationPreviewRequest request, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationManage);
        var (bytes, name) = await SampleAsync(access, request, ct);
        return await Task.Run(() => InputReader.Suggest(bytes, name, ct), ct);
    }

    private async Task<(AutomationDefinition, byte[], string?, InputFacts)> PrepareAsync(IAccess access, AutomationPreviewRequest request, CancellationToken ct)
    {
        access.Require(Permissions.AutomationManage);
        if (request.Definition is not { } definition) throw new Validation().Add("definition", "common.required").ToException();
        DefinitionRules.RequireSane(definition);
        var (bytes, name) = await SampleAsync(access, request, ct);
        return (definition, bytes, name, new InputFacts { FileName = name, ReceivedAt = clock.Now, RunId = Ids.New(), Automation = new NamedRef(request.AutomationId ?? "", request.AutomationId is { } id ? (await automations.GetAsync(access, id, ct)).Name : "") });
    }

    private async Task<(byte[] Bytes, string? Name)> SampleAsync(IAccess access, AutomationPreviewRequest request, CancellationToken ct)
    {
        if (request.RunId is { } run)
        {
            var (name, input) = await runs.InputAsync(access, run, ct);
            return (input, name);
        }
        var bytes = request.Data ?? (request.Text is { } text ? System.Text.Encoding.UTF8.GetBytes(text) : null);
        if (bytes is not null) return bytes.Length <= AutomationService.MaxSampleBytes ? (bytes, request.FileName) : throw AutomationErrors.InputTooLarge.With(("megabytes", bytes.Length / 1048576), ("max", AutomationService.MaxSampleBytes / 1048576));
        if (request.AutomationId is not { } id) return ([], null);
        try
        {
            var (name, sample) = await automations.SampleAsync(access, id, ct);
            return (sample, name);
        }
        catch (ApiException ex) when (ex.Code == CommonErrors.NotFound.Code)
        {
            return ([], null);
        }
    }

    /// <summary>
    /// Sieht nach, ob die Quelle erreichbar ist, und holt ein Beispiel, ohne etwas zu verschieben, zu kennzeichnen oder als gelesen zu markieren.
    /// </summary>
    /// <param name="access">Handelnder.</param>
    /// <param name="request">Entwurf.</param>
    /// <param name="password">Kennwort des Postfachs aus dem Formular; ohne gilt das gespeicherte, wenn das Ziel dasselbe ist.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<SourceTestResult> TestSourceAsync(IAccess access, AutomationPreviewRequest request, string? password, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationManage);
        if (request.Definition is not { } definition) throw new Validation().Add("definition", "common.required").ToException();
        DefinitionRules.RequireSane(definition);
        var stored = request.AutomationId is { } id ? await automations.GetAsync(access, id, ct) : null;
        AutomationService.RequireConnections(access, definition, [stored?.Definition, stored?.Active]);
        var places = await settings.GetAsync<AutomationAccessSettings>(ct);
        var v = new Validation();
        DefinitionRules.CheckSource(definition.Source, places, v);
        v.ThrowIfInvalid();
        try
        {
            return definition.Source.Kind switch
            {
                SourceKind.Folder => await FolderAsync(places, definition.Source.Folder!, stored?.Id, ct),
                SourceKind.Tcp => Port(places, definition.Source.Tcp!, stored),
                SourceKind.Database => await TableAsync(definition.Source.Database!, ct),
                SourceKind.Schedule when definition.Source.Schedule is { ConnectionId: { } connection } schedule => await RowsAsync(connection, new DataQuery { Unattended = true, Table = schedule.Table ?? "", Limit = 20 }, schedule.Table, ct),
                SourceKind.Mail => await MailAsync(access, places, definition.Source.Mail!, request.AutomationId, password, ct),
                _ => new SourceTestResult(true, null),
            };
        }
        catch (ApiException ex) when (ex.Status != 403)
        {
            return new SourceTestResult(false, ex.ToInfo());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SourceTestResult(false, AutomationErrors.FolderUnavailable.With(("path", definition.Source.Folder?.Path), ("detail", InputFiles.Reason(ex))).ToInfo());
        }
    }

    private static async Task<SourceTestResult> FolderAsync(AutomationAccessSettings places, FolderSource source, string? automationId, CancellationToken ct)
    {
        var (folder, _) = InputFiles.Locate(places, source, automationId ?? Ids.New());
        // Schreiben muss gehen, sonst ließe sich keine Datei wegräumen.
        var probe = Path.Combine(folder, $".{Ids.New()}.tmp");
        await File.WriteAllBytesAsync(probe, [], ct);
        File.Delete(probe);
        var files = new DirectoryInfo(folder).EnumerateFiles().Where(f => !f.Name.StartsWith('.') && f.LinkTarget is null && ServerFolders.Matches(source.Pattern, f.Name)).OrderByDescending(f => f.LastWriteTimeUtc).Take(1000).ToList();
        foreach (var sample in files.Where(f => f.Length is > 0 and <= AutomationService.MaxSampleBytes).Take(20))
        {
            try
            {
                return new SourceTestResult(true, null, await File.ReadAllBytesAsync(sample.FullName, ct), sample.Name, files.Count);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Eine Datei, die sich nicht lesen lässt, sagt nichts über den Ordner.
            }
        }
        return new SourceTestResult(true, null, Count: files.Count);
    }

    private static SourceTestResult Port(AutomationAccessSettings places, TcpSource source, AutomationDetail? stored)
    {
        // Läuft die Automatik schon auf diesem Port, ist er zu Recht belegt.
        if (stored is { State: AutomationState.Running, Active.Source: { Kind: SourceKind.Tcp, Tcp: { } tcp } } && tcp.Port == source.Port) return new SourceTestResult(true, null);
        TcpReader.Listen(places, source.Port).Dispose();
        return new SourceTestResult(true, null);
    }

    private async Task<SourceTestResult> TableAsync(DatabaseTableSource source, CancellationToken ct)
    {
        if (connections is null) throw VariablesErrors.ConnectionUnknown.With(("name", source.ConnectionId));
        var query = new DataQuery
        {
            Unattended = true, Table = source.Table, OrderBy = source.KeyColumn, KeyColumn = source.KeyColumn, Descending = source.Selection == RowSelection.Key, Limit = 1,
            Where = source.Selection == RowSelection.Flag ? [new DataCondition(source.FlagColumn, source.FlagNew)] : [],
        };
        var rows = await connections.ReadAsync(source.ConnectionId, query, ct);
        int? count = null;
        if (rows.Rows.Count == 0 && source.Selection == RowSelection.Flag)
        {
            // Ist gerade keine Zeile offen, zeigt irgendeine wenigstens die Spalten.
            rows = await connections.ReadAsync(source.ConnectionId, query with { Where = [] }, ct);
            count = 0;
        }
        // Was sich nicht wiederfinden lässt, ließe sich nach dem Druck nicht kennzeichnen.
        if (source.Selection != RowSelection.Key && rows.Rows.Count > 0 && DatabaseReader.KeysOf(rows, source)[0] is { Length: > 0 } key) await DatabaseReader.RequireFoundAsync(connections, source, key, ct);
        return new SourceTestResult(true, null, rows.Rows.Count == 0 ? null : DatabaseReader.RowsToJson(rows, rows.Rows), source.Table, count);
    }

    private async Task<SourceTestResult> RowsAsync(string connection, DataQuery query, string? name, CancellationToken ct)
    {
        if (connections is null) throw VariablesErrors.ConnectionUnknown.With(("name", connection));
        var rows = await connections.ReadAsync(connection, query, ct);
        return new SourceTestResult(true, null, rows.Rows.Count == 0 ? null : DatabaseReader.RowsToJson(rows, rows.Rows), name, null);
    }

    private async Task<SourceTestResult> MailAsync(IAccess access, AutomationAccessSettings places, MailSource source, string? automationId, string? password, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(password) && automationId is not null)
        {
            var row = await db.ReadAsync(r => r.FirstAsync<PasswordRow>("SELECT draft, draft_password FROM automation_automations WHERE id = @automationId", new { automationId }), ct);
            if (row?.DraftPassword is { } cipher)
            {
                if (!AutomationService.Keeps(row.Draft, source)) throw new Validation().Add("password", "mail.passwordAgain").ToException();
                password = secrets.Unprotect(ActiveStore.PasswordPurpose, cipher);
            }
        }
        access.Require(Permissions.AutomationManage);
        await using var session = await Mailbox.OpenAsync(places, source, password, write: false, times.Mail, log, ct);
        try
        {
            var unseen = await session.UnseenAsync(ct);
            foreach (var uid in unseen.OrderByDescending(u => u.Id).Take(20))
            {
                using var message = await session.Folder.GetMessageAsync(uid, ct);
                if (!Mailbox.IsAllowed(source.Senders, message.From.Mailboxes.FirstOrDefault()?.Address ?? "")) continue;
                if (Mailbox.Contents(message, source).FirstOrDefault(c => c.Bytes.Length is > 0 and <= AutomationService.MaxSampleBytes) is { Bytes: { } bytes } content) return new SourceTestResult(true, null, bytes, content.Name ?? message.Subject, unseen.Count);
            }
            return new SourceTestResult(true, null, Count: unseen.Count);
        }
        catch (Exception ex) when (Mailbox.IsFailure(ex, ct))
        {
            throw Mailbox.Translate(ex, source, source.Folder, times.Mail, log);
        }
    }

    private sealed class PasswordRow
    {
        public string Draft { get; set; } = "";
        public string? DraftPassword { get; set; }
    }
}
