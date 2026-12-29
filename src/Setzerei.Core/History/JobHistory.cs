// SPDX-License-Identifier: MIT
using System.Text.Json;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Core.History;

/// <summary>Vorkommender Wert eines Filterfelds.</summary>
/// <param name="Value">Wert für den Filter.</param>
/// <param name="Label">Anzeigename; <c>null</c>, wenn der Wert selbst die Anzeige ist.</param>
/// <param name="Count">Zahl der Einträge.</param>
public sealed record HistoryFacet(string Value, string? Label, long Count);

/// <summary>Ergebnis einer Sichtprüfung, wie ein Prüfsystem es meldet.</summary>
public sealed record InspectionInput(int Label, bool Passed, string? Grade = null, string? Note = null);

/// <summary>Druckverlauf: Liste, Suche in gedruckten Werten, Einzelheiten, Export.</summary>
internal sealed class JobHistory(
    Db db, HistoryRules rules, IAuditLog audit, IEventHub events, Clock clock, ILibrary? library = null, IPreviewRenderer? renderer = null) : IPrintHistory
{
    /// <summary>Kennung der Person, soweit der Betrachter sie sehen darf; so verrät auch ein Filter keine Namen.</summary>
    private const string OwnPerson = "(CASE WHEN {0}.person_id = @own OR {0}.person_kind <> 'user' THEN {0}.{1} END)";

    private static readonly ListDefinition[] Definitions = [Define(false, false), Define(false, true), Define(true, false), Define(true, true)];

    private static readonly Dictionary<string, (string Value, string Label)> FacetFields = new(StringComparer.Ordinal)
    {
        ["printer"] = ("j.printer_id", "j.printer_name"),
        ["template"] = ("j.template_id", "j.template_name"),
        ["computer"] = ("j.computer", "j.computer"),
        ["origin"] = ("j.origin_id", "j.origin_name"),
        ["material"] = ("j.material_key", "j.material_key"),
        ["error"] = ("j.error_key", "j.error_key"),
        ["source"] = ("j.source", "j.source"),
    };

    private static ListDefinition Define(bool persons, bool values)
    {
        var personId = persons ? "j.person_id" : string.Format(System.Globalization.CultureInfo.InvariantCulture, OwnPerson, "j", "person_id");
        var personName = persons ? "j.person_name" : string.Format(System.Globalization.CultureInfo.InvariantCulture, OwnPerson, "j", "person_name");
        var list = new ListDefinition("j.*", "history_jobs j", "j.id")
            .Time("createdAt", "j.created_at").Time("changedAt", "j.changed_at").Time("finishedAt", "j.finished_at", nullable: true)
            .Token("state", "j.state", sortable: false).Token("group", "j.state_group", sortable: false)
            .Text("name", "j.name").Token("printer", "j.printer_id", sortable: false).Text("printerName", "j.printer_name").Token("printerGroup", "j.printer_group_id", sortable: false)
            .Token("template", "j.template_id", sortable: false).Text("templateName", "j.template_name").Token("revision", "j.revision", sortable: false)
            .Number("labels", "j.labels").Number("errors", "j.errors").Token("person", personId, sortable: false).Text("personName", personName)
            .Text("computer", "j.computer").Token("source", "j.source", sortable: false).Token("origin", "j.origin_id", sortable: false).Token("error", "j.error_key", sortable: false)
            .Token("material", "j.material_key").Token("reprintOf", "j.reprint_of", sortable: false).Token("archive", "j.archive_id", sortable: false)
            .Token("inspection", "(CASE WHEN j.inspected_failed > 0 THEN 'failed' WHEN j.inspected_passed > 0 THEN 'passed' ELSE 'none' END)", sortable: false)
            .Flag("reported", "(CASE WHEN j.external_key IS NULL THEN 0 ELSE 1 END)")
            .Related("metadata", "EXISTS (SELECT 1 FROM history_metadata m WHERE m.job_id = j.id AND m.pair {0})")
            .DefaultSort("-createdAt").CountUpTo(10_000);
        list.Search("COALESCE(j.name, '')", "COALESCE(j.template_name, '')", "j.printer_name", "COALESCE(j.computer, '')", "COALESCE(j.metadata, '')", $"COALESCE({personName}, '')", "j.id");
        if (values) list.SearchRelated("EXISTS (SELECT 1 FROM history_values v WHERE v.job_id = j.id AND {FOLD v.data} {0})");
        return list;
    }

    public async Task<Page<HistoryJob>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        var (list, rest, where, args, view) = await PrepareAsync(access, query, ct);
        return (await db.ReadAsync(r => list.PageAsync<JobRow>(r, rest, where, args), ct)).Select(row => row.ToItem(view));
    }

    /// <summary>Häufigste Werte eines Felds unter denselben Bedingungen, für die Auswahl im Filter.</summary>
    public async Task<IReadOnlyList<HistoryFacet>> FacetAsync(IAccess access, ListQuery query, string field, CancellationToken ct = default)
    {
        if (!FacetFields.TryGetValue(field, out var column)) throw CommonErrors.BadRequest.With(("part", "facet"), ("name", field));
        var (list, rest, where, args, _) = await PrepareAsync(access, query with { Filters = [.. query.Filters.Where(f => f.Field != field)], Text = null }, ct);
        return await db.ReadAsync(async r =>
        {
            var (condition, parameters) = list.Condition(rest, where, args);
            var search = "";
            if (!string.IsNullOrWhiteSpace(query.Text))
            {
                parameters.Add("facet", Like.Contains(query.Text.Trim()));
                search = $" AND {{FOLD {column.Label}}} LIKE @facet ESCAPE '\\'";
            }
            var rows = await r.QueryAsync<FacetRow>(
                $"SELECT {column.Value} AS value, MAX({column.Label}) AS label, COUNT(*) AS count FROM history_jobs j WHERE {condition} AND {column.Value} IS NOT NULL{search} GROUP BY {column.Value} ORDER BY COUNT(*) DESC, {column.Value} LIMIT 100",
                parameters);
            return rows.Select(f => new HistoryFacet(f.Value, f.Label == f.Value ? null : f.Label, f.Count)).ToList();
        }, ct);
    }

    public async Task<HistoryJobDetail> GetAsync(IAccess access, string jobId, CancellationToken ct = default)
    {
        var view = await rules.PersonsAsync(access, ct);
        var visible = HistoryRules.Jobs(access);
        var mayEvents = access.Has(Permissions.HistoryViewAlerts);
        return await db.ReadAsync(async r =>
        {
            var row = await FindAsync(r, visible, jobId);
            var steps = await r.QueryAsync<StepRow>("SELECT at, state, error FROM history_job_steps WHERE job_id = @jobId ORDER BY at, id", new { jobId });
            var reprints = await r.QueryAsync<JobRow>($"SELECT * FROM history_jobs j WHERE j.reprint_of = @job AND j.incomplete = 0 AND {visible.Condition} ORDER BY j.created_at DESC LIMIT 50", With(visible, ("job", jobId)));
            var original = row.ReprintOf is null ? null
                : await r.FirstAsync<JobRow>($"SELECT * FROM history_jobs j WHERE j.id = @job AND {visible.Condition}", With(visible, ("job", row.ReprintOf)));
            IReadOnlyList<EventRow> found = [];
            if (mayEvents)
            {
                var events = HistoryRules.Events(access);
                found = await r.QueryAsync<EventRow>($"SELECT * FROM history_events e WHERE e.job_id = @job AND {events.Condition} ORDER BY e.at DESC, e.id DESC LIMIT 100", With(events, ("job", jobId)));
            }
            var values = Visibility(access, row);
            var confirmed = PrincipalRef.FromColumn(row.ConfirmedBy);
            return new HistoryJobDetail
            {
                Job = row.ToItem(view), Steps = [.. steps.Select(s => new HistoryStep(s.At, EnumText.Parse<PrintJobState>(s.State), SetzereiJson.Read<ErrorInfo>(s.Error)))],
                ConfirmedBy = view.Shows(confirmed) ? confirmed : null, ReceivedAt = row.ReceivedAt, LabelRows = row.LabelRows, Values = values,
                Reprints = [.. reprints.Select(Link)], Original = original is null ? null : Link(original), Events = [.. found.Select(e => e.ToItem(view))],
                CanPreview = library is not null && renderer is not null && row is { TemplateId: not null, Revision: not null, LabelRows: > 0 }
                    && (values is HistoryValuesState.Stored or HistoryValuesState.None),
            };
        }, ct);
    }

    public async Task<HistoryLabels> LabelsAsync(IAccess access, string jobId, int first = 1, int count = 1, CancellationToken ct = default)
    {
        var visible = HistoryRules.Jobs(access);
        count = Math.Clamp(count, 1, JobRecorder.BlockSize);
        first = Math.Max(1, first);
        return await db.ReadAsync(async r =>
        {
            var row = await FindAsync(r, visible, jobId);
            var state = Visibility(access, row);
            var range = new { jobId, from = (first - 1) / JobRecorder.BlockSize, to = (first + count - 2) / JobRecorder.BlockSize, first, last = first + count - 1 };
            var labels = await r.QueryAsync<BlockRow>("SELECT block, data FROM history_labels WHERE job_id = @jobId AND block BETWEEN @from AND @to ORDER BY block", range);
            var values = state != HistoryValuesState.Stored ? []
                : (await r.QueryAsync<BlockRow>("SELECT block, names, data FROM history_values WHERE job_id = @jobId AND block BETWEEN @from AND @to", range)).ToDictionary(v => v.Block);
            var inspections = (await r.QueryAsync<InspectionRow>("SELECT * FROM history_inspections WHERE job_id = @jobId AND label BETWEEN @first AND @last", range)).ToDictionary(i => i.Label);
            var items = new List<HistoryLabel>();
            foreach (var block in labels)
            {
                var stored = SetzereiJson.Read<List<JobRecorder.StoredLabel>>(block.Data) ?? [];
                var names = values.TryGetValue(block.Block, out var found) ? SetzereiJson.Read<List<JobRecorder.StoredName>>(found.Names) ?? [] : null;
                var texts = found is null ? null : SetzereiJson.Read<List<List<string?>>>(found.Data);
                for (var i = 0; i < stored.Count; i++)
                {
                    var number = block.Block * JobRecorder.BlockSize + i + 1;
                    if (number < first || number >= first + count) continue;
                    var inspection = inspections.GetValueOrDefault(number);
                    items.Add(new HistoryLabel
                    {
                        Number = number, Quantity = stored[i].Quantity, Kind = stored[i].Kind, Record = stored[i].Record,
                        Values = names is null || texts is null ? null
                            : names.Select((n, at) => (n.Name, n.Hidden, Text: texts[i][at])).Where(v => v.Hidden || v.Text is not null).ToDictionary(v => v.Name, v => v.Text),
                        Inspection = inspection is null ? null : new LabelInspection(inspection.Passed, inspection.Grade, inspection.Note, inspection.At),
                    });
                }
            }
            return new HistoryLabels(items, row.LabelRows, state);
        }, ct);
    }

    /// <summary>Vorschau eines gedruckten Etiketts: aus der damaligen Revision und den aufgehobenen Werten neu gezeichnet, ohne etwas neu zu rechnen.</summary>
    public async Task<PreviewImage> PreviewAsync(IAccess access, string jobId, int number, int maxSize, CancellationToken ct = default)
    {
        var job = await GetAsync(access, jobId, ct);
        if (!job.CanPreview || library is null || renderer is null) throw HistoryErrors.NoPreview.Error();
        var label = (await LabelsAsync(access, jobId, number, 1, ct)).Items.FirstOrDefault() ?? throw CommonErrors.NotFound.Error();
        try
        {
            var template = await library.GetForPrintAsync(access, job.Job.Template!.Id, job.Job.Revision, TemplateUse.Preview, ct);
            var values = label.Values?.Where(v => v.Value is not null).ToDictionary(v => v.Key, v => v.Value!) ?? [];
            return await renderer.RenderAsync(access, new PreviewRequest { Template = template, Values = values, Printed = values, MaxSize = maxSize }, ct);
        }
        catch (ApiException ex) when (ex.Status is 403 or 404 or 409 or 422)
        {
            throw HistoryErrors.NoPreview.Error();
        }
    }

    /// <summary>Alle Treffer nacheinander; der Export steht danach im Systemverlauf.</summary>
    public async Task ExportAsync(IAccess access, ListQuery query, string format, Func<HistoryJob, Task> write, CancellationToken ct = default)
    {
        access.Require(Permissions.HistoryExport);
        var (list, rest, where, args, view) = await PrepareAsync(access, query, ct);
        var count = await db.SnapshotAsync(async r =>
        {
            long written = 0;
            await foreach (var row in list.StreamAsync<JobRow>(r, rest, where, args).WithCancellation(ct))
            {
                await write(row.ToItem(view));
                written++;
            }
            return written;
        }, ct);
        await audit.WriteAsync(access.Actor, new AuditEntry("history", "history.exported") { Details = new { list = "jobs", format, count, filters = query.Filters, text = query.Text } }, ct);
    }

    /// <summary>Trägt Ergebnisse einer Sichtprüfung nach; eine zweite Meldung für dasselbe Etikett ersetzt die erste.</summary>
    public async Task InspectAsync(IAccess access, string jobId, IReadOnlyList<InspectionInput> items, CancellationToken ct = default)
    {
        access.Require(Permissions.ClientConnect);
        var visible = HistoryRules.Jobs(access);
        await db.WriteAsync(async tx =>
        {
            await JobRecorder.LockAsync(tx, "id", jobId); // sonst zählen zwei gleichzeitige Meldungen je nur die eigenen Prüfungen
            var row = await FindAsync(tx, visible, jobId);
            var checks = new Validation();
            for (var i = 0; i < items.Count; i++)
            {
                checks.Range($"items[{i}].label", items[i].Label, 1, Math.Max(1, row.LabelRows));
                var item = new { jobId, label = items[i].Label, passed = items[i].Passed, grade = checks.Text($"items[{i}].grade", items[i].Grade, 50), note = checks.Text($"items[{i}].note", items[i].Note, 1000), at = clock.Now };
                if (!checks.Ok) continue;
                await tx.ExecuteAsync(
                    """
                    INSERT INTO history_inspections (job_id, label, passed, grade, note, at) VALUES (@jobId, @label, @passed, @grade, @note, @at)
                    ON CONFLICT (job_id, label) DO UPDATE SET passed = excluded.passed, grade = excluded.grade, note = excluded.note, at = excluded.at
                    """, item);
            }
            checks.ThrowIfInvalid();
            await tx.ExecuteAsync(
                """
                UPDATE history_jobs SET inspected_passed = (SELECT COUNT(*) FROM history_inspections i WHERE i.job_id = @jobId AND i.passed = 1),
                    inspected_failed = (SELECT COUNT(*) FROM history_inspections i WHERE i.job_id = @jobId AND i.passed = 0) WHERE id = @jobId
                """, new { jobId });
            events.PublishAfter(tx, "history", new { job = row.Id, state = row.State }, HistoryRules.Scope(row.PrinterGroupId) with { Permission = Permissions.HistoryViewAll });
        }, ct);
    }

    /// <summary>
    /// Zerlegt die Anfrage: Das Feld <c>value</c> („dieser Wert wurde gedruckt“, auch als Teil) sucht in allen Etiketten und braucht das Recht an
    /// den Werten; freie Angaben werden ohne Groß-/Kleinschreibung verglichen.
    /// </summary>
    private async Task<(ListDefinition List, ListQuery Query, string Where, Dictionary<string, object?> Args, PersonView View)> PrepareAsync(IAccess access, ListQuery query, CancellationToken ct)
    {
        var view = await rules.PersonsAsync(access, ct);
        var visible = HistoryRules.Jobs(access);
        var where = $"{visible.Condition} AND j.incomplete = 0";
        var args = new Dictionary<string, object?>(visible.Args);
        var filters = new List<ListFilter>();
        foreach (var filter in query.Filters)
        {
            if (filter.Field == "value")
            {
                access.Require(Permissions.HistoryViewValues);
                var name = $"value{args.Count}";
                args[name] = Like.Contains(Escaped(filter.Condition.TrimStart('~', '=')));
                where += $" AND EXISTS (SELECT 1 FROM history_values v WHERE v.job_id = j.id AND {{FOLD v.data}} LIKE @{name} ESCAPE '\\')";
            }
            else filters.Add(filter.Field == "metadata" && filter.Condition is not ("null" or "!null") ? new ListFilter("metadata", Folded(filter.Condition)) : filter);
        }
        return (Definitions[(view.All ? 2 : 0) + (access.Has(Permissions.HistoryViewValues) ? 1 : 0)], query with { Filters = filters }, where, args, view);
    }

    /// <summary>Text, wie er innerhalb der gespeicherten JSON-Werte steht.</summary>
    private static string Escaped(string text) => JsonSerializer.Serialize(text, SetzereiJson.Column)[1..^1];

    private static string Folded(string condition)
    {
        var negate = condition.StartsWith('!');
        var parts = (negate ? condition[1..] : condition).Split('=', 2);
        return (negate ? "!" : "") + "=" + (parts.Length == 2 ? JobRecorder.PairOf(parts[0], parts[1]) : NameKey.Of(parts[0]) + "=");
    }

    private static Dictionary<string, object?> With(Visible visible, params (string Name, object? Value)[] more)
    {
        var args = new Dictionary<string, object?>(visible.Args);
        foreach (var (name, value) in more) args[name] = value;
        return args;
    }

    private static async Task<JobRow> FindAsync(DbSession session, Visible visible, string id) =>
        await session.FirstAsync<JobRow>($"SELECT * FROM history_jobs j WHERE j.id = @job AND j.incomplete = 0 AND {visible.Condition}", With(visible, ("job", id))) ?? throw CommonErrors.NotFound.Error();

    private static HistoryValuesState Visibility(IAccess access, JobRow row)
    {
        var state = EnumText.Parse<HistoryValuesState>(row.ValuesState);
        var own = row.PersonId is { } person && person == access.Actor.Id; // wie bei offenen Aufträgen: Eigenes hat man selbst eingegeben
        return state == HistoryValuesState.Stored && !own && !access.Has(Permissions.HistoryViewValues) ? HistoryValuesState.Hidden : state;
    }

    private static HistoryJobLink Link(JobRow row) => new(row.Id, EnumText.Parse<PrintJobState>(row.State), row.CreatedAt, row.Labels);

    private sealed class StepRow
    {
        public DateTimeOffset At { get; set; }
        public string State { get; set; } = "";
        public string? Error { get; set; }
    }

    private sealed class BlockRow
    {
        public int Block { get; set; }
        public string Names { get; set; } = "[]";
        public string Data { get; set; } = "[]";
    }

    private sealed class InspectionRow
    {
        public int Label { get; set; }
        public bool Passed { get; set; }
        public string? Grade { get; set; }
        public string? Note { get; set; }
        public DateTimeOffset At { get; set; }
    }
}
