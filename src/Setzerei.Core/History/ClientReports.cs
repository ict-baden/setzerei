// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Core.History;

/// <summary>Eine Meldung eines Programms, das selbst druckt oder etwas ins Protokoll schreiben will: genau eine der beiden Angaben.</summary>
public sealed record ClientReport
{
    /// <summary>Druckauftrag oder neuer Stand eines schon gemeldeten.</summary>
    public ClientJobReport? Job { get; init; }

    /// <summary>Ereignis, Fehler oder freier Protokolleintrag.</summary>
    public ClientEventReport? Event { get; init; }
}

/// <summary>Druckauftrag, den ein Programm selbst gedruckt hat. Fehlende Angaben lassen den gespeicherten Stand unverändert.</summary>
public sealed record ClientJobReport
{
    /// <summary>Vom Programm vergebene Kennung; dieselbe Kennung meint denselben Auftrag.</summary>
    public required string Id { get; init; }

    /// <summary>Zustand.</summary>
    public required PrintJobState State { get; init; }

    /// <summary>Zeitpunkt des Zustands; ältere Meldungen als die gespeicherte ändern den Zustand nicht.</summary>
    public DateTimeOffset? At { get; init; }

    /// <summary>Beginn des Drucks.</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>Bezeichnung.</summary>
    public string? Name { get; init; }

    /// <summary>Drucker: Name oder Kennung auf diesem Server, sonst der Name am Arbeitsplatz.</summary>
    public string? Printer { get; init; }

    /// <summary>Name oder Pfad der Vorlage.</summary>
    public string? Template { get; init; }

    /// <summary>Kennung der Vorlage auf diesem Server.</summary>
    public string? TemplateId { get; init; }

    /// <summary>Revision.</summary>
    public string? Revision { get; init; }

    /// <summary>Etiketten, Kopien eingerechnet; ohne Angabe die Summe aus <see cref="Items"/>.</summary>
    public int? Labels { get; init; }

    /// <summary>Kopien je Etikett.</summary>
    public int? Copies { get; init; }

    /// <summary>Rechner.</summary>
    public string? Computer { get; init; }

    /// <summary>Benutzer am Rechner, wenn er vom Anmeldenden abweicht.</summary>
    public string? OnBehalfOf { get; init; }

    /// <summary>Fehlermeldung.</summary>
    public string? Error { get; init; }

    /// <summary>Freie Angaben.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    /// <summary>Material.</summary>
    public PrintMaterial? Material { get; init; }

    /// <summary>Verschiedene Etiketten.</summary>
    public IReadOnlyList<PrintedLabel>? Items { get; init; }

    /// <summary>Felder, deren Werte nicht aufgehoben werden sollen.</summary>
    public IReadOnlyList<string>? HiddenFields { get; init; }
}

/// <summary>Ereignis oder freier Protokolleintrag.</summary>
public sealed record ClientEventReport
{
    /// <summary>Vom Programm vergebene Kennung; eine Wiederholung legt nichts doppelt an.</summary>
    public string? Id { get; init; }

    /// <summary>Schweregrad.</summary>
    public EventSeverity Severity { get; init; }

    /// <summary>Kurzer Text, höchstens 255 Zeichen.</summary>
    public required string Message { get; init; }

    /// <summary>Langer Text, höchstens 2000 Zeichen.</summary>
    public string? Detail { get; init; }

    /// <summary>Zeitpunkt.</summary>
    public DateTimeOffset? At { get; init; }

    /// <summary>Programm.</summary>
    public string? Program { get; init; }

    /// <summary>Rechner.</summary>
    public string? Computer { get; init; }

    /// <summary>Drucker: Name oder Kennung.</summary>
    public string? Printer { get; init; }

    /// <summary>Vorlage: Name oder Pfad.</summary>
    public string? Template { get; init; }

    /// <summary>Druckauftrag: Kennung aus dem Verlauf oder die eigene aus <see cref="ClientJobReport.Id"/>.</summary>
    public string? Job { get; init; }

    /// <summary>Vorangehendes Ereignis: Kennung aus dem Verlauf oder die eigene.</summary>
    public string? Parent { get; init; }
}

/// <summary>Ergebnis je Meldung, in der Reihenfolge der Anfrage.</summary>
/// <param name="Ok">Übernommen oder schon vorhanden.</param>
/// <param name="Id">Kennung im Verlauf.</param>
/// <param name="Error">Grund der Ablehnung.</param>
/// <param name="Fields">Eingabefehler je Feld.</param>
public sealed record ClientReportResult(bool Ok, string? Id, ErrorInfo? Error = null, IReadOnlyDictionary<string, IReadOnlyList<FieldError>>? Fields = null);

/// <summary>
/// Nimmt Meldungen von Programmen an, die selbst drucken. Das Programm vergibt die Kennungen und darf alles wiederholen; Zustände dürfen vor den
/// übrigen Angaben eintreffen – der Auftrag erscheint, sobald der Drucker bekannt ist. Gespeichert wird immer unter dem angemeldeten Zugang.
/// </summary>
internal sealed class ClientReports(Db db, ISettings settings, JobRecorder recorder, EventLog log, Clock clock, IPrinterDirectory? printers = null)
{
    /// <summary>Meldungen je Anfrage.</summary>
    public const int MaxItems = 200;

    private const int MaxLabels = 10_000;

    public async Task<IReadOnlyList<ClientReportResult>> AcceptAsync(IAccess access, IReadOnlyList<ClientReport> reports, CancellationToken ct = default)
    {
        access.Require(Permissions.ClientConnect);
        var results = new List<ClientReportResult>();
        foreach (var report in reports)
        {
            try
            {
                results.Add(new ClientReportResult(true, report switch
                {
                    { Job: { } job, Event: null } => await OnceAsync(() => JobAsync(access, job, ct)),
                    { Event: { } entry, Job: null } => await OnceAsync(() => EventAsync(access, entry, ct)),
                    _ => throw CommonErrors.BadRequest.Error(),
                }));
            }
            catch (ApiException ex)
            {
                results.Add(new ClientReportResult(false, null, ex.ToInfo(), ex.Fields));
            }
        }
        return results;
    }

    /// <summary>
    /// Dieselbe neue Meldung kommt zweimal zugleich: Eine legt den Eintrag an, die andere scheitert an der Kennung und findet ihn beim zweiten Mal vor.
    /// </summary>
    private static async Task<string> OnceAsync(Func<Task<string>> write)
    {
        try
        {
            return await write();
        }
        catch (ApiException ex) when (ex.Code == CommonErrors.Changed.Code)
        {
            return await write();
        }
    }

    private async Task<string> JobAsync(IAccess access, ClientJobReport input, CancellationToken ct)
    {
        access.Require(Permissions.ClientPrint);
        var now = clock.Now;
        var checks = new Validation();
        var key = KeyOf(access, checks.Required("id", input.Id, 100));
        var name = checks.Text("name", input.Name, 300);
        var printer = checks.Text("printer", input.Printer, 300);
        var template = checks.Text("template", input.Template, 500);
        var templateId = checks.Text("templateId", input.TemplateId, 100);
        var revision = checks.Text("revision", input.Revision, 50);
        var computer = checks.Text("computer", input.Computer, 200);
        var behalf = checks.Text("onBehalfOf", input.OnBehalfOf, 200);
        var error = checks.Text("error", input.Error, 2000, multiline: true);
        if (input.Labels is { } labels) checks.Range("labels", labels, 0, 10_000_000);
        if (input.Copies is { } copies) checks.Range("copies", copies, 1, 1_000_000);
        if (input.Items is { } items)
        {
            if (items.Count > MaxLabels) checks.Add("items", "common.outOfRange", ("min", 0), ("max", MaxLabels));
            if (items.Any(i => i.Quantity is < 0 or > 10_000_000)) checks.Add("items", "common.outOfRange", ("min", 0), ("max", 10_000_000));
        }
        if (input.Material is { } material && (material.WidthMm is not (> 0 and < 10_000) || material.HeightMm is <= 0 or >= 10_000)) checks.Add("material", "common.outOfRange", ("min", 0), ("max", 10_000));
        checks.ThrowIfInvalid();

        var found = printer is null ? null : await FindPrinterAsync(access, printer, ct);
        var at = Earlier(input.At, now);
        return await db.WriteAsync(async tx =>
        {
            var recording = await settings.GetAsync<HistoryRecordingSettings>(tx);
            var before = await JobRecorder.LockAsync(tx, "external_key", key);
            var row = before?.Copy() ?? new JobRow
            {
                Id = Ids.New(input.CreatedAt is { } start ? Earlier(start, now) : at), ExternalKey = key, Incomplete = true, Copies = 1, Source = EnumText.Of(PrintSource.Client), ReceivedAt = now,
                CreatedAt = input.CreatedAt is { } begin ? Earlier(begin, now) : at, ChangedAt = at,
            };
            if (before is null && (recording.RecordPersons || access.Actor.Kind != ActorKind.User)) (row.PersonKind, row.PersonId, row.PersonName) = (EnumText.Of(access.Actor.Kind), access.Actor.Id, access.Actor.DisplayName);
            if (input.CreatedAt is { } created) row.CreatedAt = Earlier(created, now);
            if (printer is not null)
            {
                row.PrinterId = found?.Id ?? "";
                row.PrinterName = found?.Name ?? printer;
                row.PrinterGroupId = found?.GroupId;
                row.Incomplete = false;
            }
            row.Name = name ?? row.Name;
            row.TemplateId = templateId ?? row.TemplateId;
            row.TemplateName = template ?? row.TemplateName;
            row.Revision = revision ?? row.Revision;
            row.Computer = computer ?? row.Computer;
            if (recording.RecordPersons) row.OnBehalfOf = behalf ?? row.OnBehalfOf;
            row.Copies = input.Copies ?? row.Copies;
            row.Labels = input.Labels ?? (input.Items is { } sum ? sum.Sum(i => i.Quantity) : row.Labels);

            var step = before is null || (at >= before.ChangedAt && before.State != EnumText.Of(input.State) && (HistoryRules.IsFinal(input.State) || !HistoryRules.IsFinal(EnumText.Parse<PrintJobState>(before.State))));
            if (step) JobRecorder.Enter(row, input.State, at, error is null ? null : new ErrorInfo("", "history.reportedError", new Dictionary<string, object?> { ["message"] = error }));

            var describe = input.Items is not null || input.Metadata is not null || input.Material is not null;
            if (before is null) await recorder.SaveAsync(tx, null, row, step); // die Zeile muss bestehen, bevor Etiketten auf sie verweisen
            if (describe)
            {
                var stored = row.Copy();
                await JobRecorder.DescribeAsync(tx, row, new PrintJobRecord
                {
                    Labels = input.Items ?? [], Metadata = input.Metadata ?? SetzereiJson.Read<Dictionary<string, string>>(row.Metadata) ?? [], Material = input.Material, HiddenFields = input.HiddenFields ?? [],
                }, recording, keepLabels: input.Items is null);
                before ??= stored;
                await recorder.SaveAsync(tx, before, row, step: step && !ReferenceEquals(before, stored));
            }
            else if (before is not null) await recorder.SaveAsync(tx, before, row, step);
            return row.Id;
        }, ct);
    }

    private async Task<string> EventAsync(IAccess access, ClientEventReport input, CancellationToken ct)
    {
        var checks = new Validation();
        var message = checks.Required("message", input.Message, 255);
        var detail = checks.Text("detail", input.Detail, 2000, multiline: true);
        var id = checks.Text("id", input.Id, 100);
        var program = checks.Text("program", input.Program, 200);
        var computer = checks.Text("computer", input.Computer, 200);
        var printer = checks.Text("printer", input.Printer, 300);
        var template = checks.Text("template", input.Template, 500);
        var job = checks.Text("job", input.Job, 100);
        var parent = checks.Text("parent", input.Parent, 100);
        checks.ThrowIfInvalid();
        var found = printer is null ? null : await FindPrinterAsync(access, printer, ct);
        var key = id is null ? null : KeyOf(access, id);
        return await db.WriteAsync(async tx =>
        {
            if (key is not null && await tx.ScalarAsync<string>("SELECT id FROM history_events WHERE external_key = @key", new { key }) is { } known) return known;
            // Nur eigene Aufträge und Ereignisse verknüpfen: Sonst verriete die Meldung, dass es fremde gibt.
            var jobId = job is null ? null : await tx.ScalarAsync<string>("SELECT id FROM history_jobs WHERE external_key = @key OR (id = @job AND person_id = @me)", new { key = KeyOf(access, job), job, me = access.Actor.Id });
            var parentId = parent is null ? null : await tx.ScalarAsync<string>("SELECT id FROM history_events WHERE external_key = @key OR (id = @parent AND person_id = @me)", new { key = KeyOf(access, parent), parent, me = access.Actor.Id });
            var row = await log.AppendAsync(tx, new OperationalEvent("client", "log.entry", input.Severity)
            {
                Detail = detail, Actor = access.Actor.ToRef(), Computer = computer, JobId = jobId, ParentId = parentId, OccurredAt = input.At,
                Printer = printer is null ? null : new NamedRef(found?.Id ?? "", found?.Name ?? printer), PrinterGroupId = found?.GroupId,
                File = template is null ? null : new NamedRef("", template), Origin = program is null ? null : new NamedRef("", program),
            }, message, key);
            return row.Id;
        }, ct);
    }

    private static string KeyOf(IAccess access, string id) => $"{access.Actor.Id}:{id}";

    private static DateTimeOffset Earlier(DateTimeOffset? time, DateTimeOffset now) => time is { } t && t < now ? t : now;

    private async Task<PrinterInfo?> FindPrinterAsync(IAccess access, string idOrName, CancellationToken ct)
    {
        if (printers is null) return null;
        try
        {
            return await printers.FindAsync(access, idOrName, PrinterRight.See, ct);
        }
        catch (ApiException)
        {
            return null; // Drucker nur am Arbeitsplatz bekannt
        }
    }
}
