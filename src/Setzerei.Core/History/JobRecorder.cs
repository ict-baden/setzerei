// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Reports;

namespace Setzerei.Core.History;

/// <summary>Bekommt jede Änderung eines Auftrags im Verlauf und jeden Fehler, um Tageszahlen zu führen (Modul <c>reports</c>).</summary>
internal interface IHistoryNumbers
{
    /// <summary>Zieht den Beitrag des alten Stands ab und zählt den neuen. <see cref="JobRow.CountedDay"/> wird dabei gesetzt.</summary>
    Task JobChangedAsync(DbTx tx, JobRow? before, JobRow after);

    /// <summary>Zählt einen Fehler.</summary>
    Task ErrorAsync(DbTx tx, EventRow row);
}

/// <summary>
/// Schreibt den Druckverlauf mit: Jeder Zustandswechsel aktualisiert die Zeile des Auftrags. Die Zeile ist eine Kopie, kein Verweis – der
/// Verlauf bleibt lesbar, wenn Auftrag, Vorlage oder Drucker längst gelöscht sind.
/// </summary>
internal sealed class JobRecorder(ISettings settings, IEventHub events, IHistoryNumbers numbers, Clock clock) : IPrintJobObserver, IPrintJobRecorder
{
    /// <summary>Etiketten je Block.</summary>
    public const int BlockSize = 100;

    /// <summary>Längste gespeicherte Fassung eines Werts.</summary>
    public const int MaxValueLength = 4000;

    private const string InsertSql = """
        INSERT INTO history_jobs (id, state, state_group, name, printer_id, printer_name, printer_group_id, template_id, template_name, revision, labels, copies,
            person_kind, person_id, person_name, on_behalf_of, confirmed_by, computer, source, origin_kind, origin_id, origin_name, created_at, changed_at, received_at,
            sent_at, finished_at, error_key, error, reprint_of, metadata, material_key, material_width, material_height, material_stock, label_rows, values_state, errors,
            inspected_passed, inspected_failed, counted_day, external_key, incomplete, archive_id)
        VALUES (@Id, @State, @StateGroup, @Name, @PrinterId, @PrinterName, @PrinterGroupId, @TemplateId, @TemplateName, @Revision, @Labels, @Copies,
            @PersonKind, @PersonId, @PersonName, @OnBehalfOf, @ConfirmedBy, @Computer, @Source, @OriginKind, @OriginId, @OriginName, @CreatedAt, @ChangedAt, @ReceivedAt,
            @SentAt, @FinishedAt, @ErrorKey, @Error, @ReprintOf, @Metadata, @MaterialKey, @MaterialWidth, @MaterialHeight, @MaterialStock, @LabelRows, @ValuesState, @Errors,
            @InspectedPassed, @InspectedFailed, @CountedDay, @ExternalKey, @Incomplete, @ArchiveId)
        """;

    private const string UpdateSql = """
        UPDATE history_jobs SET state = @State, state_group = @StateGroup, name = @Name, printer_id = @PrinterId, printer_name = @PrinterName, printer_group_id = @PrinterGroupId,
            template_id = @TemplateId, template_name = @TemplateName, revision = @Revision, labels = @Labels, copies = @Copies, person_kind = @PersonKind, person_id = @PersonId,
            person_name = @PersonName, on_behalf_of = @OnBehalfOf, confirmed_by = @ConfirmedBy, computer = @Computer, source = @Source, origin_kind = @OriginKind,
            origin_id = @OriginId, origin_name = @OriginName, created_at = @CreatedAt, changed_at = @ChangedAt, sent_at = @SentAt, finished_at = @FinishedAt,
            error_key = @ErrorKey, error = @Error, reprint_of = @ReprintOf, metadata = @Metadata, material_key = @MaterialKey, material_width = @MaterialWidth,
            material_height = @MaterialHeight, material_stock = @MaterialStock, label_rows = @LabelRows, values_state = @ValuesState, counted_day = @CountedDay,
            incomplete = @Incomplete
        WHERE id = @Id
        """;

    public async Task ChangedAsync(DbTx tx, PrintJobChange change)
    {
        var info = change.Job;
        var before = await LockAsync(tx, "id", info.Id);
        var recording = await settings.GetAsync<HistoryRecordingSettings>(tx);
        // Entfernte Namen kommen nicht zurück, nur weil sich an einem alten Auftrag noch etwas ändert.
        var named = recording.RecordPersons && !await IsAnonymousAsync(tx, before, info.CreatedAt, recording);
        var creator = info.CreatedBy.Kind is not ActorKind.User || (named && before is not { PersonKind: null });
        var row = before?.Copy() ?? new JobRow { Id = info.Id, ReceivedAt = clock.Now };
        row.Name = HistoryRules.Cut(info.Name, 300);
        row.PrinterId = info.Printer.Id;
        row.PrinterName = info.Printer.Name;
        row.PrinterGroupId = info.PrinterGroupId;
        row.TemplateId = info.Template?.Id;
        row.TemplateName = info.Template is { } template ? HistoryRules.LabelName(template.Name) : null;
        row.Revision = info.Revision;
        row.Labels = info.Labels;
        row.Copies = info.Copies;
        row.PersonKind = creator ? EnumText.Of(info.CreatedBy.Kind) : null;
        row.PersonId = creator ? info.CreatedBy.Id : null;
        row.PersonName = creator ? info.CreatedBy.Name : null;
        row.OnBehalfOf = named && before is not { OnBehalfOf: null } ? HistoryRules.Cut(info.OnBehalfOf, 200) : null;
        row.ConfirmedBy = named || info.ConfirmedBy?.Kind is not ActorKind.User ? info.ConfirmedBy?.ToColumn() : null;
        row.Computer = HistoryRules.Cut(info.Computer, 200);
        row.Source = EnumText.Of(info.Source);
        row.OriginKind = info.Origin?.Kind;
        row.OriginId = info.Origin?.Id;
        row.OriginName = info.Origin?.Name;
        row.CreatedAt = info.CreatedAt;
        row.ReprintOf = info.ReprintOf;
        Enter(row, info.State, info.ChangedAt, info.Error);
        await SaveAsync(tx, before, row, change.From != info.State);
        if (before is not null && before.State != row.State && ClosedBy(before.State) is { } type) await ResolveAsync(tx, row, type, named || change.Actor?.Kind is not ActorKind.User ? change.Actor : null);
    }

    /// <summary>Störung, die mit dem Verlassen eines Zustands erledigt ist.</summary>
    private static string? ClosedBy(string state) => EnumText.Parse<PrintJobState>(state) switch
    {
        PrintJobState.Unclear => "job.unclear",
        PrintJobState.Held => "job.held",
        _ => null,
    };

    /// <summary>Erledigt die offene Störung eines Auftrags: Wer sein Ergebnis festhält, muss sie nicht noch einmal abhaken.</summary>
    private async Task ResolveAsync(DbTx tx, JobRow job, string type, PrincipalRef? actor)
    {
        var open = await tx.QueryAsync<EventRow>("SELECT * FROM history_events WHERE job_id = @Id AND type = @type AND status = 'open'", new { job.Id, type });
        foreach (var row in open)
        {
            await tx.ExecuteAsync("UPDATE history_events SET status = 'resolved', resolved_at = @now, resolved_by = @by WHERE id = @Id AND status = 'open'", new { now = clock.Now, by = actor?.ToColumn(), row.Id });
            events.PublishAfter(tx, "history", new { @event = row.Id, severity = row.Severity }, EventLog.ScopeOf(row));
        }
    }

    /// <summary>
    /// Sperrt eine Zeile und liest sie erst dann: Der Beitrag zu den Tageszahlen folgt aus altem und neuem Stand; läsen zwei Transaktionen denselben
    /// alten, zählte der Auftrag doppelt. <paramref name="column"/> ist ein fester Name aus dem Code.
    /// </summary>
    public static async Task<JobRow?> LockAsync(DbTx tx, string column, string value)
    {
        await tx.ExecuteAsync($"UPDATE history_jobs SET id = id WHERE {column} = @value", new { value });
        return await tx.FirstAsync<JobRow>($"SELECT * FROM history_jobs WHERE {column} = @value", new { value });
    }

    /// <summary>Die Frist für Namen ist abgelaufen; dieselbe Grenze wie in <see cref="Retention"/>.</summary>
    private async Task<bool> IsAnonymousAsync(DbTx tx, JobRow? before, DateTimeOffset createdAt, HistoryRecordingSettings recording)
    {
        if (recording.AnonymizeAfterDays <= 0) return false;
        var zone = (await settings.GetAsync<GeneralSettings>(tx)).Zone();
        return (before?.CountedDay ?? DailyNumbers.DayOf(createdAt, zone)) < DailyNumbers.DayOf(clock.Now.AddDays(-recording.AnonymizeAfterDays), zone);
    }

    /// <summary>Setzt Zustand, Fehler und die davon abhängigen Zeiten.</summary>
    public static void Enter(JobRow row, PrintJobState state, DateTimeOffset at, ErrorInfo? error)
    {
        row.State = EnumText.Of(state);
        row.StateGroup = EnumText.Of(HistoryRules.GroupOf(state));
        row.ChangedAt = at;
        row.ErrorKey = error?.Key;
        row.Error = error is null ? null : SetzereiJson.Write(error);
        if (state is PrintJobState.Sent or PrintJobState.Printed) row.SentAt ??= at;
        row.FinishedAt = HistoryRules.IsFinal(state) || state == PrintJobState.Unclear ? row.FinishedAt ?? at : null;
    }

    /// <summary>Speichert eine Zeile samt Zustandsschritt, Tageszahlen und Meldung an die Oberflächen.</summary>
    public async Task SaveAsync(DbTx tx, JobRow? before, JobRow row, bool step)
    {
        await numbers.JobChangedAsync(tx, before, row);
        await tx.ExecuteAsync(before is null ? InsertSql : UpdateSql, row);
        if (step)
        {
            await tx.ExecuteAsync("INSERT INTO history_job_steps (id, job_id, at, state, error) VALUES (@id, @Id2, @ChangedAt, @State, @Error)",
                new { id = Ids.New(row.ChangedAt), Id2 = row.Id, row.ChangedAt, row.State, row.Error });
        }
        Announce(tx, row);
    }

    public async Task RecordAsync(DbTx tx, string jobId, PrintJobRecord record)
    {
        var before = await LockAsync(tx, "id", jobId);
        if (before is null) return;
        var row = before.Copy();
        await DescribeAsync(tx, row, record, await settings.GetAsync<HistoryRecordingSettings>(tx));
        await SaveAsync(tx, before, row, step: false);
    }

    public async Task CopyAsync(DbTx tx, string fromJobId, string jobId, IReadOnlyList<int>? labels, int copies)
    {
        var source = await tx.FirstAsync<JobRow>("SELECT * FROM history_jobs WHERE id = @fromJobId", new { fromJobId });
        var before = await LockAsync(tx, "id", jobId);
        if (source is null || before is null) return;
        var row = before.Copy();
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var chosen = Chosen(await PrintedAsync(tx, source.Id, hidden), Math.Max(1, source.Copies), labels, copies);
        await DescribeAsync(tx, row, new PrintJobRecord
        {
            Labels = chosen,
            HiddenFields = hidden,
            Metadata = SetzereiJson.Read<Dictionary<string, string>>(source.Metadata) ?? [],
            Material = source.MaterialWidth is { } width ? new PrintMaterial(width / 1000.0, source.MaterialHeight / 1000.0, source.MaterialStock) : null,
        }, await settings.GetAsync<HistoryRecordingSettings>(tx));
        // Ohne Werte im früheren Auftrag gilt dessen Grund weiter (nicht aufgezeichnet, gelöscht).
        if (source.ValuesState != EnumText.Of(HistoryValuesState.Stored)) row.ValuesState = source.ValuesState;
        await SaveAsync(tx, before, row, step: false);
    }

    /// <summary>Etiketten und Werte eines Auftrags; <paramref name="hidden"/> nimmt Felder auf, deren Werte nicht aufgehoben wurden.</summary>
    private static async Task<List<PrintedLabel>> PrintedAsync(DbTx tx, string jobId, HashSet<string> hidden)
    {
        var labels = await tx.QueryAsync<BlockRow>("SELECT block, data FROM history_labels WHERE job_id = @jobId ORDER BY block", new { jobId });
        var values = (await tx.QueryAsync<BlockRow>("SELECT block, names, data FROM history_values WHERE job_id = @jobId", new { jobId })).ToDictionary(v => v.Block);
        var result = new List<PrintedLabel>();
        foreach (var block in labels)
        {
            var stored = SetzereiJson.Read<List<StoredLabel>>(block.Data) ?? [];
            var found = values.GetValueOrDefault(block.Block);
            var names = found is null ? [] : SetzereiJson.Read<List<StoredName>>(found.Names) ?? [];
            var texts = found is null ? null : SetzereiJson.Read<List<List<string?>>>(found.Data);
            hidden.UnionWith(names.Where(n => n.Hidden).Select(n => n.Name));
            for (var i = 0; i < stored.Count; i++)
            {
                result.Add(new PrintedLabel
                {
                    Quantity = stored[i].Quantity, Kind = stored[i].Kind, Record = stored[i].Record,
                    Values = texts is null ? new Dictionary<string, string>() : names.Select((n, at) => (n.Name, Text: n.Hidden ? "" : texts[i][at])).Where(v => v.Text is not null).ToDictionary(v => v.Name, v => v.Text!),
                });
            }
        }
        return result;
    }

    /// <summary>Etiketten eines Nachdrucks. Im Verlauf stehen gleiche zusammen; gewählt wird nach ihrer Nummer im Auftrag.</summary>
    internal static IReadOnlyList<PrintedLabel> Chosen(IReadOnlyList<PrintedLabel> old, int oldCopies, IReadOnlyList<int>? labels, int copies)
    {
        var result = new List<PrintedLabel>();
        var (number, next) = (1, 0);
        foreach (var label in old)
        {
            var count = Math.Max(1, label.Quantity / oldCopies);
            var wanted = count;
            if (labels is not null)
            {
                for (wanted = 0; next < labels.Count && labels[next] < number + count; next++) wanted++;
            }
            number += count;
            if (wanted > 0) result.Add(label with { Quantity = wanted * copies });
        }
        return result;
    }

    /// <summary>Speichert Etiketten, Werte und freie Angaben und trägt das Übrige in die Zeile ein (die der Aufrufer danach sichert).</summary>
    public static async Task DescribeAsync(DbTx tx, JobRow row, PrintJobRecord record, HistoryRecordingSettings recording, bool keepLabels = false)
    {
        if (record.Material is { } material)
        {
            var stock = HistoryRules.Cut(material.StockNumber?.Trim(), 100);
            material = material with { StockNumber = string.IsNullOrEmpty(stock) ? null : stock };
            row.MaterialKey = Materials.KeyOf(material);
            row.MaterialWidth = Materials.Micrometers(material.WidthMm);
            row.MaterialHeight = material.HeightMm is { } height ? Materials.Micrometers(height) : null;
            row.MaterialStock = material.StockNumber;
        }

        await tx.ExecuteAsync("DELETE FROM history_metadata WHERE job_id = @Id", new { row.Id });
        var metadata = record.Metadata.Where(m => m.Key.Length > 0).Take(100).ToDictionary(m => HistoryRules.Cut(m.Key, 100)!, m => HistoryRules.Cut(m.Value, 1000)!);
        row.Metadata = metadata.Count == 0 ? null : SetzereiJson.Write(metadata);
        foreach (var pair in metadata.Select(m => PairOf(m.Key, m.Value)).Distinct(StringComparer.Ordinal))
        {
            await tx.ExecuteAsync("INSERT INTO history_metadata (job_id, pair) VALUES (@Id, @pair)", new { row.Id, pair });
        }

        if (keepLabels) return;
        await tx.ExecuteAsync("DELETE FROM history_labels WHERE job_id = @Id", new { row.Id });
        await tx.ExecuteAsync("DELETE FROM history_values WHERE job_id = @Id", new { row.Id });
        row.LabelRows = record.Labels.Count;
        var recordValues = recording.RecordValues && !record.OmitValues;
        var anyValues = record.Labels.Any(l => l.Values.Count > 0);
        row.ValuesState = EnumText.Of(!anyValues ? HistoryValuesState.None : recordValues ? HistoryValuesState.Stored : HistoryValuesState.NotRecorded);
        for (var start = 0; start < record.Labels.Count; start += BlockSize)
        {
            var part = record.Labels.Skip(start).Take(BlockSize).ToList();
            var block = start / BlockSize;
            await tx.ExecuteAsync("INSERT INTO history_labels (job_id, block, data) VALUES (@Id, @block, @data)",
                new { row.Id, block, data = SetzereiJson.Write(part.Select(l => new StoredLabel(l.Quantity, l.Kind, l.Record))) });
            if (!anyValues || !recordValues) continue;
            var names = part.SelectMany(l => l.Values.Keys).Distinct(StringComparer.Ordinal).ToList();
            var hidden = names.Where(n => record.HiddenFields.Contains(n, StringComparer.OrdinalIgnoreCase) || HistoryRules.IsHidden(n, recording.HiddenFields)).ToHashSet(StringComparer.Ordinal);
            var values = part.Select(l => names.Select(n => hidden.Contains(n) || !l.Values.TryGetValue(n, out var value) ? null : HistoryRules.Cut(value, MaxValueLength)));
            await tx.ExecuteAsync("INSERT INTO history_values (job_id, block, names, data) VALUES (@Id, @block, @names, @data)",
                new { row.Id, block, names = SetzereiJson.Write(names.Select(n => new StoredName(n, hidden.Contains(n)))), data = SetzereiJson.Write(values) });
        }
    }

    /// <summary>Freie Angabe in der Schreibweise des Filters.</summary>
    public static string PairOf(string name, string value) => $"{NameKey.Of(name)}={NameKey.Of(value)}";

    /// <summary>Meldet eine Änderung an alle, die den Auftrag sehen.</summary>
    public void Announce(DbTx tx, JobRow row)
    {
        var data = new { job = row.Id, state = row.State };
        events.PublishAfter(tx, "history", data, HistoryRules.Scope(row.PrinterGroupId) with { Permission = Security.Permissions.HistoryViewAll });
        if (row.PersonId is { } person) events.PublishAfter(tx, "history", data, new EventScope { PrincipalId = person });
    }

    private sealed class BlockRow
    {
        public int Block { get; set; }
        public string Names { get; set; } = "[]";
        public string Data { get; set; } = "[]";
    }

    /// <summary>Etikett in <c>history_labels.data</c>.</summary>
    internal sealed record StoredLabel(int Quantity, PrintedLabelKind Kind, int? Record);

    /// <summary>Feld in <c>history_values.names</c>; bei <paramref name="Hidden"/> wurden die Werte bewusst nicht aufgehoben.</summary>
    internal sealed record StoredName(string Name, bool Hidden);
}
