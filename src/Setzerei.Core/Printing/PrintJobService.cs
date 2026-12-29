// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Plakette.Core.Data;
using Plakette.Core.Model;
using Plakette.Core.Printing;
using Plakette.Core.Printing.Languages;
using Plakette.Core.Zpl;
using Setzerei.Core.Approval;
using Setzerei.Core.Audit;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printing;

/// <summary>Ergebnis einer Prüfung ohne Druck.</summary>
/// <param name="Quantity">Verschiedene Etiketten.</param>
/// <param name="Labels">Etiketten mit Kopien.</param>
/// <param name="Values">Werte des ersten Etiketts.</param>
/// <param name="Warnings">Hinweise aus Plakette.</param>
internal sealed record PrintCheck(int Quantity, int Labels, IReadOnlyDictionary<string, string> Values, IReadOnlyList<string> Warnings)
{
    /// <summary>Passt das Etikett auf das Material, das im Drucker liegt? Null ohne Drucker oder ohne Angabe an ihm.</summary>
    public bool? Fits { get; init; }

    /// <summary>Material, das im Drucker liegt.</summary>
    public PrinterMedia? LoadedMedia { get; init; }
}

/// <summary>Wunsch nach Etiketten als Datei statt zum Drucker.</summary>
internal sealed record PrintFileRequest
{
    /// <summary>Vorlage, Werte und Mengen; ein Drucker ist nicht nötig.</summary>
    public required PrintRequest Print { get; init; }

    /// <summary>PDF oder PNG.</summary>
    public required PrintFileKind Kind { get; init; }

    /// <summary>Auflösung der Bilder; ohne Angabe die der Vorlage.</summary>
    public int? Dpi { get; init; }
}

/// <summary>Etiketten als Datei.</summary>
/// <param name="Bytes">Inhalt.</param>
/// <param name="MediaType">Medientyp.</param>
/// <param name="FileName">Vorgeschlagener Name.</param>
internal sealed record PrintFile(byte[] Bytes, string MediaType, string FileName);

/// <summary>Annahme, Nachdruck und Steuerung von Druckaufträgen.</summary>
internal sealed class PrintJobService(
    Db db, WriteBatcher batcher, PrintJobStore store, PrintDataBuilder builder, PrinterChooser printers, IContentStore content, IAuditLog audit, IEventHub events, ISettings settings, HistoryRules rules, ITexts texts, Clock clock,
    ILibrary? library = null, ITemplateGuard? guard = null, IApprovalGate? gate = null, IPrintJobRecorder? recorder = null) : IPrintService
{
    private const int MaxRecords = 100_000;
    private readonly KeyedLock _keys = new();

    public async Task<PrintJobInfo> SubmitAsync(IAccess access, PrintRequest request, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintSubmit);
        if (request.Priority > 0) access.Require(Permissions.PrintPriority);
        request = Checked(request);
        var key = KeyOf(access, request.IdempotencyKey, request with { IdempotencyKey = null });
        using var single = key is null ? null : await _keys.EnterAsync($"{key.Actor}\n{key.Key}", ct);
        if (await RepeatedAsync(key, ct) is { } repeated) return repeated;

        var template = await TemplateAsync(access, request, ct);
        await RequirePrintableAsync(access, template.RevisionId, ct);
        using var guarded = await Guard.OpenAsync(access, template, TemplateUse.Print, ct);
        var name = request.Printer ?? await printers.StoredAsync(access, guarded.Document.PrimaryLabel.Setup, ct)
            ?? throw new Validation().Add("printer", "printing.printerRequired").ToException();
        var choice = await printers.ChooseAsync(access, name, request.Source, null, ct);
        var data = await builder.BuildAsync(BuildFor(access, request, guarded, choice.Device, reserve: true), ct);
        var row = NewRow(access, choice, data, template);
        row.Name = request.JobName ?? NameOf(template);
        row.Source = EnumText.Of(request.Source);
        row.OnBehalfOf = request.OnBehalfOf;
        row.Computer = request.Computer;
        SetOrigin(row, request.Origin);
        row.Priority = request.Priority;
        row.QueueOrder = store.NewOrder(request.Priority);
        if (request.HoldUntil is { } until && until > clock.Now)
        {
            row.State = EnumText.Of(PrintJobState.Held);
            row.HoldUntil = until.ToUnixTimeMilliseconds();
        }
        return await AcceptAsync(access, row, data.Bytes, request.OmitValues ? null : data.Input, key, new JobEvent("accepted"), Recording(row, data, request.OmitValues), ct);
    }

    public async Task<PrintJobInfo> SubmitRawAsync(IAccess access, RawPrintRequest request, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintRaw);
        var v = new Validation();
        var printer = v.Required("printer", request.Printer);
        if (request.Data is not { Length: > 0 }) v.Add("data", "common.required");
        v.Range("labels", request.Labels, 0, MaxRecords);
        request = request with
        {
            Printer = printer,
            JobName = v.Text("jobName", request.JobName),
            OnBehalfOf = v.Text("onBehalfOf", request.OnBehalfOf),
            Computer = v.Text("computer", request.Computer, 100),
            IdempotencyKey = v.Text("idempotencyKey", request.IdempotencyKey),
        };
        CheckMetadata(v, request.Metadata);
        v.ThrowIfInvalid();
        var key = KeyOf(access, request.IdempotencyKey, request with { IdempotencyKey = null });
        using var single = key is null ? null : await _keys.EnterAsync($"{key.Actor}\n{key.Key}", ct);
        if (await RepeatedAsync(key, ct) is { } repeated) return repeated;

        var choice = await printers.ChooseAsync(access, request.Printer, request.Source, null, ct);
        if (PrinterLanguages.SendRefusal(choice.Device.Definition) is { } refusal) throw PrintDataBuilder.Invalid("printer", refusal);
        var now = clock.Now;
        var row = NewRow(access, choice, now);
        row.State = EnumText.Of(PrintJobState.Queued);
        row.Name = request.JobName;
        row.Language = EnumText.Of(choice.Device.Language);
        row.Quantity = row.Labels = request.Labels;
        row.Copies = 1;
        row.Source = EnumText.Of(request.Source);
        row.OnBehalfOf = request.OnBehalfOf;
        row.Computer = request.Computer;
        SetOrigin(row, request.Origin);
        row.QueueOrder = store.NewOrder(0);
        return await AcceptAsync(access, row, request.Data!, null, key, new JobEvent("accepted"),
            recorder is null || request.Metadata.Count == 0 ? null : tx => recorder.RecordAsync(tx, row.Id, new PrintJobRecord { Metadata = request.Metadata }), ct);
    }

    /// <summary>
    /// Druckt ein Testetikett über die gewöhnliche Warteschlange. Es braucht keine Vorlage, deshalb genügt neben dem Druckrecht am Drucker auch das
    /// Verwalten von Druckern statt des Druckens von Vorlagen.
    /// </summary>
    public async Task<PrintJobInfo> TestAsync(IAccess access, TestLabelRequest request, CancellationToken ct = default)
    {
        if (!access.Has(Permissions.PrintersManage)) access.Require(Permissions.PrintSubmit);
        var v = new Validation();
        request = request with { Printer = v.Required("printer", request.Printer), IdempotencyKey = v.Text("idempotencyKey", request.IdempotencyKey) };
        foreach (var (field, mm) in new[] { ("widthMm", request.WidthMm), ("heightMm", request.HeightMm) })
        {
            if (mm is { } size && !(size >= TestLabel.MinMm && size <= TestLabel.MaxMm)) v.Add(field, "common.outOfRange", ("min", TestLabel.MinMm), ("max", TestLabel.MaxMm));
        }
        v.ThrowIfInvalid();
        var key = KeyOf(access, request.IdempotencyKey, request with { IdempotencyKey = null });
        using var single = key is null ? null : await _keys.EnterAsync($"{key.Actor}\n{key.Key}", ct);
        if (await RepeatedAsync(key, ct) is { } repeated) return repeated;

        var choice = await printers.ChooseAsync(access, request.Printer!, request.Source, null, ct);
        var media = choice.Device.Definition.LoadedMedia;
        var width = request.WidthMm ?? Math.Clamp(media?.WidthMm ?? TestLabel.DefaultWidthMm, TestLabel.MinMm, TestLabel.MaxMm);
        var height = request.HeightMm ?? Math.Clamp(media?.LengthMm ?? TestLabel.DefaultHeightMm, TestLabel.MinMm, TestLabel.MaxMm);
        var general = await settings.GetAsync<GeneralSettings>(ct);
        var title = texts.Get(general.DefaultLanguage, "printing.test.label");
        // Druckerschriften kennen keine chinesischen Zeichen; ein leeres Feld sähe wie ein Fehler des Druckers aus.
        var printed = title.All(c => c < 0x250) ? title : texts.Get("en", "printing.test.label");
        using var label = TestLabel.Open(choice.Device, width, height, printed, TimeZoneInfo.ConvertTime(clock.Now, general.Zone()), general.LabelCulture());
        var data = await builder.BuildAsync(new BuildRequest { Actor = access.Actor, Template = label, Printer = choice.Device, Input = new PrintInput(), User = access.Actor.DisplayName }, ct);
        var row = NewRow(access, choice, clock.Now);
        row.State = EnumText.Of(PrintJobState.Queued);
        row.Name = title;
        (row.Language, row.Dpi) = (EnumText.Of(data.Language), choice.Device.Dpi);
        row.Quantity = row.Copies = row.Labels = 1;
        row.Source = EnumText.Of(PrintSource.Test);
        row.Warnings = data.Warnings.Count == 0 ? null : SetzereiJson.Write(data.Warnings);
        row.QueueOrder = store.NewOrder(0);
        return await AcceptAsync(access, row, data.Bytes, null, key, new JobEvent("accepted"), Recording(row, data), ct);
    }

    public async Task<PrintData> RenderAsync(IAccess access, PrintRequest request, CancellationToken ct = default)
    {
        var (data, _, _) = await PrepareAsync(access, request, checkOnly: false, ct);
        return new PrintData(data.Bytes, EnumText.Of(data.Language), data.Labels, data.Warnings);
    }

    /// <summary>Prüft Vorlage, Werte und Drucker wie beim Drucken, ohne etwas zu erzeugen oder zu verbrauchen.</summary>
    public async Task<PrintCheck> CheckAsync(IAccess access, PrintRequest request, CancellationToken ct = default)
    {
        var (data, printer, paper) = await PrepareAsync(access, request, checkOnly: true, ct);
        // Umgeleitet kann der Auftrag auf einem Drucker landen, den der Handelnde nicht sehen darf
        var media = access.HasPrinterGroup(printer.GroupId, PrinterRight.See) ? PrinterMedia.Of(printer.Definition.LoadedMedia) : null;
        return new PrintCheck(data.Quantity, data.Labels, data.Input.First ?? new Dictionary<string, string>(), data.Warnings) { Fits = MediaFit.Check(paper, media), LoadedMedia = media };
    }

    public async Task<PrintJobInfo> ReprintAsync(IAccess access, string jobId, ReprintRequest request, CancellationToken ct = default)
    {
        access.Require(Permissions.HistoryReprint);
        request = await CheckedAsync(request, ct);
        var key = KeyOf(access, request.IdempotencyKey, new { jobId, request = request with { IdempotencyKey = null } });
        using var single = key is null ? null : await _keys.EnterAsync($"{key.Actor}\n{key.Key}", ct);
        if (await RepeatedAsync(key, ct) is { } repeated) return repeated;

        var (old, input) = await db.ReadAsync(async r =>
        {
            var job = await VisibleAsync(r, access, jobId);
            return (job, SetzereiJson.Read<PrintInput>(await r.ScalarAsync<string>("SELECT input FROM print_job_inputs WHERE job_id = @jobId", new { jobId })));
        }, ct);
        if (PrintJobStates.IsOpen(old.JobState)) throw PrintingErrors.WrongState.With(("state", old.State));
        if (old.FileId is null) access.Require(Permissions.PrintRaw);
        var labels = request.Labels is null ? null : request.Labels.Distinct().Order().ToList();
        if (labels is [] || labels?.Any(l => l < 1 || l > Math.Max(1, old.Quantity)) == true) throw new Validation().Add("labels", "printing.labelRange", ("max", Math.Max(1, old.Quantity))).ToException();
        var name = request.Printer ?? old.RequestedPrinterId;

        // Die Vorlage muss heute noch druckbar sein, auch wenn die alten Druckdaten unverändert hinausgehen.
        var template = old.FileId is null ? null : await Library.GetForPrintAsync(access, old.FileId, old.Revision, TemplateUse.Print, ct);
        if (template is not null) await RequirePrintableAsync(access, old.RevisionId ?? template.RevisionId, ct, old.Published);

        JobRow row;
        byte[] bytes;
        PrintInput? newInput;
        Func<DbTx, Task>? record;
        if (request.Regenerate)
        {
            if (template is null) throw PrintingErrors.RawNotRegenerable.Error();
            if (input is null) throw PrintingErrors.ValuesExpired.Error();
            if (labels is not null && input.DrivenByData) throw PrintingErrors.LabelsInseparable.Error();
            using var guarded = await Guard.OpenAsync(access, template, TemplateUse.Print, ct);
            var choice = await printers.ChooseAsync(access, name, PrintSource.Reprint, null, ct);
            var data = await builder.BuildAsync(new BuildRequest
            {
                Actor = access.Actor,
                Template = guarded,
                Printer = choice.Device,
                Input = CountingOn(Chosen(input, labels), guarded.Document) with { Copies = request.Copies ?? input.Copies, First = null },
                User = request.OnBehalfOf ?? access.Actor.DisplayName,
                Computer = request.Computer,
                Reserve = true,
                Record = recorder is not null,
            }, ct);
            row = NewRow(access, choice, data, template);
            (bytes, newInput, record) = (data.Bytes, data.Input, Recording(row, data));
        }
        else
        {
            bytes = old.DataSha256 is null ? throw PrintingErrors.DataExpired.Error() : await content.GetAsync(old.DataSha256, ct) ?? throw PrintingErrors.DataExpired.Error();
            var choice = await printers.ChooseAsync(access, name, PrintSource.Reprint, DataShape.Of(old), ct);
            row = NewRow(access, choice, clock.Now);
            (row.FileId, row.FileName, row.RevisionId, row.Revision, row.TemplateHash) = (old.FileId, old.FileName, old.RevisionId, old.Revision, old.TemplateHash);
            (row.Published, row.Language, row.LabelLanguage, row.Dpi, row.Warnings) = (template?.Published ?? false, old.Language, old.LabelLanguage, old.Dpi, old.Warnings);
            (row.Quantity, row.Copies, row.Labels) = (old.Quantity, old.Copies, old.Labels);
            row.State = EnumText.Of(PrintJobState.Queued);
            newInput = input;
            if (labels is not null || (request.Copies ?? old.Copies) != old.Copies)
            {
                var chosen = labels ?? [.. Enumerable.Range(1, Math.Max(1, old.Quantity))];
                var copies = request.Copies ?? old.Copies;
                bytes = (old.DataLanguage == PrinterLanguage.Zpl ? ZplFormats.Select(bytes, chosen, old.Quantity, old.Copies, copies) : null) ?? throw PrintingErrors.LabelsInseparable.Error();
                (row.Quantity, row.Copies, row.Labels) = (chosen.Count, copies, chosen.Count * copies);
                newInput = input is null || input.DrivenByData ? input : Chosen(input, labels) with { Copies = copies, First = labels is null or [1, ..] ? input.First : null };
            }
            record = recorder is null ? null : tx => recorder.CopyAsync(tx, old.Id, row.Id, labels, row.Copies);
        }
        row.Name = old.Name;
        row.Source = EnumText.Of(PrintSource.Reprint);
        row.ReprintOf = old.Id;
        SetOrigin(row, request.Origin);
        row.Reason = request.Reason;
        row.OnBehalfOf = request.OnBehalfOf;
        row.Computer = request.Computer;
        row.QueueOrder = store.NewOrder(0);
        return await AcceptAsync(access, row, bytes, newInput, key, new JobEvent("accepted") { Comment = request.Reason }, async tx =>
        {
            if (record is not null) await record(tx);
            await store.RecordAsync(tx, old, new JobEvent("reprinted")
            {
                Actor = access.Actor.ToRef(),
                Comment = request.Reason,
                Details = new Dictionary<string, object?> { ["job"] = row.Id, ["printer"] = row.PrinterName, ["labels"] = row.Labels },
            });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("printing", "job.reprinted")
            {
                Target = TargetOf(old),
                Details = new { printer = row.PrinterName, labels = row.Labels, reason = row.Reason, regenerated = request.Regenerate },
            });
        }, ct);
    }

    public async Task<PrintJobInfo> GetAsync(IAccess access, string jobId, CancellationToken ct = default)
    {
        var persons = await PersonsAsync(access, ct);
        return persons.Show((await db.ReadAsync(r => VisibleAsync(r, access, jobId), ct)).ToInfo());
    }

    /// <summary>Welche Namen der Handelnde bei Aufträgen sieht.</summary>
    internal Task<JobPersons> PersonsAsync(IAccess access, CancellationToken ct) => JobPersons.ForAsync(access, rules, settings, ct);

    public async Task<PrintJobInfo> WaitAsync(IAccess access, string jobId, TimeSpan timeout, CancellationToken ct = default)
    {
        using var signal = new SemaphoreSlim(0, 1);
        using var listening = events.Listen("jobs", message =>
        {
            if (message.Data.TryGetProperty("id", out var id) && id.GetString() != jobId) return;
            try
            {
                signal.Release();
            }
            catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException)
            {
                // schon geweckt bzw. fertig
            }
        });
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var job = await GetAsync(access, jobId, ct);
            var left = timeout - Stopwatch.GetElapsedTime(started);
            if (PrintJobStates.IsSettled(job.State) || left <= TimeSpan.Zero) return job;
            // Meldungen können verloren gehen, deshalb spätestens nach einer Sekunde nachsehen.
            await signal.WaitAsync(left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1), ct);
        }
    }

    public async Task<PrintJobInfo> ControlAsync(IAccess access, string jobId, PrintJobAction action, string? comment = null, CancellationToken ct = default)
    {
        var v = new Validation();
        comment = v.Text("comment", comment, 500, multiline: true);
        v.ThrowIfInvalid();
        var persons = await PersonsAsync(access, ct);
        return persons.Show(await db.WriteAsync(async tx =>
        {
            var job = await LockAsync(tx, access, jobId);
            var from = job.State;
            var to = Target(job.JobState, action) ?? throw PrintingErrors.WrongState.With(("state", from));
            var me = access.Actor.ToRef();
            switch (action)
            {
                case PrintJobAction.Hold:
                    job.HoldUntil = null;
                    job.Error = null;
                    break;
                case PrintJobAction.Release or PrintJobAction.Retry:
                    (job.HoldUntil, job.Error, job.NextAttemptAt, job.Attempts, job.TriedIds) = (null, null, 0, 0, null);
                    break;
                case PrintJobAction.Cancel:
                    job.HoldUntil = null;
                    job.Error = null;
                    break;
                case PrintJobAction.ConfirmPrinted:
                    job.ConfirmedBy = me.ToColumn();
                    job.Error = null;
                    break;
                case PrintJobAction.ConfirmNotPrinted:
                    job.ConfirmedBy = me.ToColumn();
                    job.Error = SetzereiJson.Write(PrintingErrors.ConfirmedNotPrinted.Info());
                    break;
            }
            await store.ChangeAsync(tx, job, to, new JobEvent(EnumText.Of(action)) { Actor = me, Comment = comment });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("printing", $"job.{EnumText.Of(action)}")
            {
                Target = TargetOf(job),
                Changes = new AuditChanges().Add("state", from, job.State).Items,
                Details = new { printer = job.PrinterName, comment },
            });
            return job.ToInfo();
        }, ct));
    }

    /// <summary>Zustand nach einer Aktion; <c>null</c>, wenn sie jetzt nicht geht.</summary>
    internal static PrintJobState? Target(PrintJobState from, PrintJobAction action) => (action, from) switch
    {
        (PrintJobAction.Hold, PrintJobState.Queued or PrintJobState.Waiting) => PrintJobState.Held,
        (PrintJobAction.Release, PrintJobState.Held) => PrintJobState.Queued,
        (PrintJobAction.Retry, PrintJobState.Waiting) => PrintJobState.Queued,
        (PrintJobAction.Cancel, PrintJobState.Queued or PrintJobState.Waiting or PrintJobState.Held) => PrintJobState.Canceled,
        (PrintJobAction.ConfirmPrinted, PrintJobState.Unclear) => PrintJobState.Printed,
        (PrintJobAction.ConfirmNotPrinted, PrintJobState.Unclear) => PrintJobState.Failed,
        _ => null,
    };

    /// <summary>Der Handelnde hat den Auftrag selbst gegeben.</summary>
    internal static bool IsOwn(IAccess access, JobRow job) => access.Actor.Id is { } id && id == job.CreatedById;

    /// <summary>Der Handelnde darf den Auftrag sehen.</summary>
    internal static bool CanSee(IAccess access, JobRow job) =>
        CanControl(access, job) || (access.Has(Permissions.HistoryViewAll) && access.HasPrinterGroup(job.PrinterGroupId, PrinterRight.See));

    /// <summary>Der Handelnde darf den Auftrag steuern.</summary>
    internal static bool CanControl(IAccess access, JobRow job) => access.IsAdministrator || IsOwn(access, job) || access.HasPrinterGroup(job.PrinterGroupId, PrinterRight.Jobs);

    /// <summary>Der Handelnde darf eingegebene Werte sehen.</summary>
    internal static bool CanSeeValues(IAccess access, JobRow job) => IsOwn(access, job) || access.Has(Permissions.HistoryViewValues);

    /// <summary>Sichtbarer Auftrag, sonst 404.</summary>
    internal static async Task<JobRow> VisibleAsync(DbSession session, IAccess access, string jobId) =>
        Ids.IsValid(jobId) && await PrintJobStore.FindAsync(session, jobId) is { } job && CanSee(access, job) ? job : throw CommonErrors.NotFound.Error();

    /// <summary>Sperrt einen Auftrag für eine Änderung und prüft, ob der Handelnde ihn steuern darf.</summary>
    internal static async Task<JobRow> LockAsync(DbTx tx, IAccess access, string jobId)
    {
        await tx.ExecuteAsync("UPDATE print_jobs SET version = version WHERE id = @jobId", new { jobId }); // hält die Zeile bis zum Commit
        var job = await VisibleAsync(tx, access, jobId);
        return CanControl(access, job) ? job : throw CommonErrors.Forbidden.With(("permission", "printer.jobs"));
    }

    internal static AuditTarget TargetOf(JobRow job) => new("printJob", job.Id, job.Name ?? job.FileName);

    private ILibrary Library => library ?? throw CommonErrors.NotFound.Error();

    private ITemplateGuard Guard => guard ?? throw CommonErrors.NotFound.Error();

    /// <summary>Was auf den Etiketten steht, für den Verlauf; läuft in der Transaktion der Annahme.</summary>
    private Func<DbTx, Task>? Recording(JobRow row, BuiltData data, bool omitValues = false) =>
        recorder is null ? null : tx => recorder.RecordAsync(tx, row.Id, new PrintJobRecord { Labels = data.Printed, Material = data.Material, Metadata = data.Input.Metadata ?? new Dictionary<string, string>(), OmitValues = omitValues });

    /// <summary>Alle Etiketten als PDF oder PNG statt zum Drucker. Zählt nicht als Druck: Keine Nummer wird verbraucht.</summary>
    public async Task<PrintFile> FileAsync(IAccess access, PrintFileRequest file, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintSubmit);
        var request = Checked(file.Print);
        if (file.Dpi is { } dpi && !Units.SupportedDpi.Contains(dpi)) throw new Validation().Add("dpi", "printing.dpiNotOffered", ("dpis", string.Join(", ", Units.SupportedDpi))).ToException();
        var template = await TemplateAsync(access, request, ct);
        await RequirePrintableAsync(access, template.RevisionId, ct);
        using var guarded = await Guard.OpenAsync(access, template, TemplateUse.Print, ct);
        var kind = EnumText.Of(file.Kind);
        var target = Generic(guarded.Document.PrimaryLabel.Setup?.Dpi ?? 203) with { Name = kind.ToUpperInvariant() };
        var name = ServerFolders.SafeName(request.JobName ?? NameOf(template));
        var built = await builder.BuildFileAsync(BuildFor(access, request, guarded, target, reserve: false), file.Kind, file.Dpi, name, ct);
        await audit.WriteAsync(access.Actor, new AuditEntry("printing", $"{kind}.created")
        {
            Target = new AuditTarget("file", template.File.Id, template.File.Path),
            Details = new { revision = template.Revision, labels = built.Labels },
        }, ct);
        return file.Kind == PrintFileKind.Pdf ? new PrintFile(built.Bytes, "application/pdf", $"{name}.pdf")
            : built.Labels == 1 ? new PrintFile(built.Bytes, "image/png", $"{name}.png") : new PrintFile(built.Bytes, "application/zip", $"{name}.zip");
    }

    /// <summary>Die Vorlage eines Auftrags; nie eine andere Fassung als die, die der Aufrufer gesehen hat (<see cref="PrintRequest.ExpectedRevisionId"/>).</summary>
    private async Task<TemplateFile> TemplateAsync(IAccess access, PrintRequest request, CancellationToken ct)
    {
        var template = await Library.GetForPrintAsync(access, request.Template, request.Revision, TemplateUse.Print, ct);
        if (request.ExpectedRevisionId is { } expected && !string.Equals(expected, template.RevisionId, StringComparison.Ordinal))
            throw PrintingErrors.RevisionChanged.With(("revision", template.Revision));
        return template;
    }

    /// <summary>Gemeinsamer Weg von Prüfen und Erzeugen ohne Auftrag.</summary>
    private async Task<(BuiltData Data, PrinterInfo Printer, PrintPaper Paper)> PrepareAsync(IAccess access, PrintRequest request, bool checkOnly, CancellationToken ct)
    {
        access.Require(Permissions.PrintSubmit);
        request = Checked(request);
        var template = await TemplateAsync(access, request, ct);
        await RequirePrintableAsync(access, template.RevisionId, ct);
        using var guarded = await Guard.OpenAsync(access, template, TemplateUse.Print, ct);
        var setup = guarded.Document.PrimaryLabel.Setup;
        var name = request.Printer ?? await printers.StoredAsync(access, setup, ct);
        var printer = name is null ? Generic(setup?.Dpi ?? 203) : (await printers.ChooseAsync(access, name, request.Source, null, ct)).Device;
        var data = await builder.BuildAsync(BuildFor(access, request, guarded, printer, reserve: false) with { CheckOnly = checkOnly }, ct);
        return (data, printer, PrintPaper.Of(setup ?? new LabelSetup()));
    }

    /// <summary>Allgemeiner ZPL-Drucker für Druckdaten ohne bestimmtes Gerät.</summary>
    private static PrinterInfo Generic(int dpi) => new()
    {
        Id = "zpl",
        Name = "ZPL",
        Connection = PrinterConnection.Network,
        Address = "",
        Language = PrinterLanguage.Zpl,
        Dpi = dpi,
        Enabled = true,
        Held = false,
        Definition = new PrinterDefinition("zpl", "ZPL", PrinterKind.Network, "", dpi),
        Version = 0,
    };

    private BuildRequest BuildFor(IAccess access, PrintRequest request, GuardedTemplate guarded, PrinterInfo printer, bool reserve) => new()
    {
        Actor = access.Actor,
        Template = guarded,
        Printer = printer,
        Input = new PrintInput { Values = request.Values, CounterStarts = request.CounterStarts, Records = request.Records, Quantity = request.Quantity, Copies = request.Copies, Metadata = request.Metadata.Count == 0 ? null : request.Metadata },
        User = request.OnBehalfOf ?? access.Actor.DisplayName,
        Source = request.Source,
        Computer = request.Computer,
        Origin = request.Origin,
        Reserve = reserve,
        Record = reserve && recorder is not null,
    };

    private static void CheckMetadata(Validation v, IReadOnlyDictionary<string, string> metadata)
    {
        if (metadata.Count > PrintRequest.MaxMetadata) v.Add("metadata", "common.tooMany", ("max", PrintRequest.MaxMetadata));
        foreach (var (name, value) in metadata)
        {
            if (string.IsNullOrWhiteSpace(name)) v.Add("metadata", "common.required");
            else if (name.Length > 100) v.Add("metadata", "common.tooLong", ("max", 100));
            else if (value is null) v.Add($"metadata.{name}", "common.required");
            else if (value.Length > 1000) v.Add($"metadata.{name}", "common.tooLong", ("max", 1000));
        }
    }

    private static PrintRequest Checked(PrintRequest request)
    {
        var v = new Validation();
        v.Range("quantity", request.Quantity, 1, ZplWriter.MaxQuantity);
        v.Range("copies", request.Copies, 1, ZplWriter.MaxCopies);
        v.Range("priority", request.Priority, 0, 9);
        if (request.Records is { Count: 0 }) v.Add("records", "common.required");
        else if (request.Records is { Count: > MaxRecords }) v.Add("records", "common.tooMany", ("max", MaxRecords));
        if (request.HoldUntil is { } until && until > DateTimeOffset.UtcNow.AddYears(2)) v.Add("holdUntil", "printing.holdTooLong");
        CheckMetadata(v, request.Metadata);
        var copy = request with
        {
            Template = v.Required("template", request.Template, 1000),
            Revision = v.Text("revision", request.Revision, 50),
            ExpectedRevisionId = v.Text("expectedRevisionId", request.ExpectedRevisionId, 50),
            Printer = v.Text("printer", request.Printer),
            JobName = v.Text("jobName", request.JobName),
            OnBehalfOf = v.Text("onBehalfOf", request.OnBehalfOf),
            Computer = v.Text("computer", request.Computer, 100),
            IdempotencyKey = v.Text("idempotencyKey", request.IdempotencyKey),
        };
        v.ThrowIfInvalid();
        return copy;
    }

    private async Task<ReprintRequest> CheckedAsync(ReprintRequest request, CancellationToken ct)
    {
        var v = new Validation();
        if (request.Copies is { } copies) v.Range("copies", copies, 1, ZplWriter.MaxCopies);
        if (request.Labels is { Count: > MaxRecords }) v.Add("labels", "common.tooMany", ("max", MaxRecords));
        var copy = request with
        {
            Printer = v.Text("printer", request.Printer),
            Reason = v.Text("reason", request.Reason, 500, multiline: true),
            OnBehalfOf = v.Text("onBehalfOf", request.OnBehalfOf),
            Computer = v.Text("computer", request.Computer, 100),
            IdempotencyKey = v.Text("idempotencyKey", request.IdempotencyKey),
        };
        if (copy.Reason is null && (await settings.GetAsync<ReprintSettings>(ct)).ReasonRequired) v.Add("reason", "common.required");
        v.ThrowIfInvalid();
        return copy;
    }

    /// <summary>Prüft die Freigabe. Beim Nachdruck zusätzlich, ob sie seit dem früheren Auftrag zurückgezogen wurde.</summary>
    private Task RequirePrintableAsync(IAccess access, string revisionId, CancellationToken ct, bool acceptedAsPublished = false) => db.ReadAsync(async r =>
    {
        var revision = await Library.RevisionAsync(r, revisionId) ?? throw PrintingErrors.TemplateGone.Error();
        if (gate is null) return true;
        await gate.RequirePrintableAsync(r, access, revision);
        if (acceptedAsPublished && await gate.WithdrawnAsync(r, revision, true) is { } reason) throw new ApiException(409, reason.Code, reason.Key, reason.Args);
        return true;
    }, ct);

    /// <summary>
    /// Neu erzeugt laufen Zähler weiter: Die Nummer, die beim ersten Mal jemand eingegeben hat, gilt für Zähler, die sich ihren Stand merken,
    /// nicht noch einmal. Sonst gäbe es diese Nummern zweimal, und der Zähler stünde wieder dahinter. Andere beginnen mit derselben Nummer.
    /// </summary>
    private static PrintInput CountingOn(PrintInput input, LabelDocument document)
    {
        var counters = document.Variables.OfType<CounterVariable>().Where(c => c.RememberLastValue).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return counters.Count == 0 ? input : input with { Values = Without(input.Values), CounterStarts = Without(input.CounterStarts), Records = input.Records is { } records ? [.. records.Select(Without)] : null };

        IReadOnlyDictionary<string, T> Without<T>(IReadOnlyDictionary<string, T> values) => values.Where(v => !counters.Contains(v.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Eingaben für ausgewählte Etiketten: bei Datensätzen genau deren Sätze, sonst nur eine kleinere Menge.</summary>
    private static PrintInput Chosen(PrintInput input, IReadOnlyList<int>? labels)
    {
        if (labels is null) return input;
        if (input.Records is not { } records) return input with { Quantity = labels.Count };
        return input with { Records = [.. labels.Select(l => records[(l - 1) / input.Quantity])], Quantity = 1 };
    }

    private JobRow NewRow(IAccess access, PrinterChoice choice, DateTimeOffset now)
    {
        var row = new JobRow { Id = Ids.New(now), CreatedAt = now, ChangedAt = now, CreatedBy = access.Actor.ToRef().ToColumn(), CreatedById = access.Actor.Id };
        choice.ApplyTo(row);
        return row;
    }

    private JobRow NewRow(IAccess access, PrinterChoice choice, BuiltData data, TemplateFile template)
    {
        var row = NewRow(access, choice, clock.Now);
        row.State = EnumText.Of(PrintJobState.Queued);
        (row.FileId, row.FileName, row.RevisionId, row.Revision, row.Published, row.TemplateHash) =
            (template.File.Id, template.File.Name, template.RevisionId, template.Revision, template.Published, template.TemplateHash);
        (row.Language, row.LabelLanguage, row.Dpi) = (EnumText.Of(data.Language), EnumText.Of(data.LabelLanguage), choice.Device.Dpi);
        (row.Quantity, row.Copies, row.Labels) = (data.Quantity, data.Input.Copies, data.Labels);
        row.Warnings = data.Warnings.Count == 0 ? null : SetzereiJson.Write(data.Warnings);
        return row;
    }

    private static void SetOrigin(JobRow row, PrintOriginRef? origin) => (row.OriginKind, row.OriginId, row.OriginName) = (origin?.Kind, origin?.Id, origin?.Name);

    private static string NameOf(TemplateFile template) => Path.GetFileNameWithoutExtension(template.File.Name);

    /// <summary>Speichert Auftrag, Druckdaten und Schlüssel in einer Transaktion; erst danach gibt es ihn.</summary>
    private async Task<PrintJobInfo> AcceptAsync(IAccess access, JobRow row, byte[] bytes, PrintInput? input, JobKey? key, JobEvent entry, Func<DbTx, Task>? also, CancellationToken ct)
    {
        var data = content.Prepare(bytes);
        (row.DataSha256, row.DataSize) = (data.Sha256, data.Size);
        entry = entry with { Actor = access.Actor.ToRef() };
        try
        {
            await batcher.WriteAsync(async tx =>
            {
                await content.PutAsync(tx, data);
                await store.InsertAsync(tx, row, input, key, entry);
                if (also is not null) await also(tx);
            }, ct);
        }
        catch (ApiException ex) when (key is not null && ex.Code == CommonErrors.Changed.Code)
        {
            // Derselbe Schlüssel kam zugleich auf einem anderen Knoten an.
            if (await RepeatedAsync(key, ct) is { } repeated) return repeated;
            throw;
        }
        return row.ToInfo();
    }

    /// <summary>Vorhandener Auftrag zu einem Schlüssel; 409, wenn er mit anderem Inhalt benutzt wurde.</summary>
    private async Task<PrintJobInfo?> RepeatedAsync(JobKey? key, CancellationToken ct)
    {
        if (key is null) return null;
        var since = clock.UnixMs - (long)PrintingCleanupTask.KeyAge.TotalMilliseconds;
        return await db.ReadAsync(async r =>
        {
            var found = await r.FirstAsync<KeyRow>("SELECT job_id, request_hash, created_at FROM print_job_keys WHERE actor_key = @Actor AND idem_key = @Key", new { key.Actor, key.Key });
            if (found is null || found.CreatedAt < since) return null;
            if (found.RequestHash != key.Hash) throw PrintingErrors.KeyReused.Error();
            return (await PrintJobStore.FindAsync(r, found.JobId))?.ToInfo(repeated: true);
        }, ct);
    }

    /// <summary>Auftrag, den dieser Handelnde unter einem Schlüssel eingereicht hat, gleich mit welchem Inhalt; <c>null</c>, wenn es ihn nicht (mehr) gibt.</summary>
    internal async Task<PrintJobInfo?> FindByKeyAsync(IAccess access, string key, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintSubmit);
        return await db.ReadAsync(async r => await r.FirstAsync<string>("SELECT job_id FROM print_job_keys WHERE actor_key = @actor AND idem_key = @key", new { actor = KeyActor(access.Actor), key }) is { } id
            ? (await PrintJobStore.FindAsync(r, id))?.ToInfo(repeated: true) : null, ct);
    }

    private static JobKey? KeyOf(IAccess access, string? key, object request)
    {
        if (key is null) return null;
        // Wörterbücher vergleichen ohne Rücksicht auf die Reihenfolge ihrer Einträge.
        var text = System.Text.Json.JsonSerializer.SerializeToNode(request, SetzereiJson.Column);
        return new JobKey(KeyActor(access.Actor), key, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(text)))));
    }

    /// <summary>Wem ein Wiederholschlüssel gehört: Zwei Personen dürfen denselben wählen.</summary>
    internal static string KeyActor(Actor actor) => $"{EnumText.Of(actor.Kind)}:{actor.Id ?? actor.DisplayName}";

    private static string Canonical(System.Text.Json.Nodes.JsonNode? node) => node switch
    {
        System.Text.Json.Nodes.JsonObject fields => "{" + string.Join(",", fields.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => $"{f.Key.Length}:{f.Key}={Canonical(f.Value)}")) + "}",
        System.Text.Json.Nodes.JsonArray items => "[" + string.Join(",", items.Select(Canonical)) + "]",
        null => "null",
        _ => node.ToJsonString(),
    };

    private sealed class KeyRow
    {
        public string JobId { get; set; } = "";
        public string RequestHash { get; set; } = "";
        public long CreatedAt { get; set; }
    }
}

/// <summary>Ein Vorgang je Schlüssel innerhalb des Knotens; ungenutzte Schlüssel verschwinden.</summary>
internal sealed class KeyedLock
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>Wartet, bis der Schlüssel frei ist; das Ergebnis gibt ihn frei.</summary>
    public async Task<IDisposable> EnterAsync(string key, CancellationToken ct)
    {
        Entry? entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry)) _entries[key] = entry = new Entry();
            entry.Users++;
        }
        try
        {
            await entry.Gate.WaitAsync(ct);
        }
        catch
        {
            Leave(key, entry, release: false);
            throw;
        }
        return new Holder(this, key, entry);
    }

    private void Leave(string key, Entry entry, bool release)
    {
        lock (_entries)
        {
            if (release) entry.Gate.Release();
            if (--entry.Users > 0) return;
            _entries.Remove(key);
            entry.Gate.Dispose();
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users { get; set; }
    }

    private sealed class Holder(KeyedLock owner, string key, Entry entry) : IDisposable
    {
        private bool _left;

        public void Dispose()
        {
            if (_left) return;
            _left = true;
            owner.Leave(key, entry, release: true);
        }
    }
}
