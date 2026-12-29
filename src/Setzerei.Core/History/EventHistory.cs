// SPDX-License-Identifier: MIT
using System.Globalization;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.History;

/// <summary>Ereignis mit seiner Vorgeschichte.</summary>
public sealed record HistoryEventDetail
{
    /// <summary>Das Ereignis.</summary>
    public required HistoryEvent Event { get; init; }

    /// <summary>Ereignisse, aus denen es folgt, das ursprüngliche zuerst.</summary>
    public required IReadOnlyList<HistoryEvent> Parents { get; init; }

    /// <summary>Ereignisse, die aus ihm folgten.</summary>
    public required IReadOnlyList<HistoryEvent> Children { get; init; }

    /// <summary>Druckauftrag, wenn der Aufrufer ihn sehen darf.</summary>
    public HistoryJob? Job { get; init; }

    /// <summary>Der Aufrufer darf es als erledigt kennzeichnen.</summary>
    public required bool CanResolve { get; init; }
}

/// <summary>Ereignisse und Fehler: Liste, Einzelheiten, erledigen, Export.</summary>
internal sealed class EventHistory(Db db, HistoryRules rules, IAuditLog audit, IEventHub events, Clock clock)
{
    private const string OwnPerson = "(CASE WHEN {0}.person_id = @own OR {0}.person_kind <> 'user' THEN {0}.{1} END)";
    private static readonly ListDefinition[] Definitions = [Define(false), Define(true)];

    private static readonly Dictionary<string, (string Value, string Label)> FacetFields = new(StringComparer.Ordinal)
    {
        ["type"] = ("e.type", "e.type"),
        ["source"] = ("e.source", "e.source"),
        ["printer"] = ("e.printer_id", "e.printer_name"),
        ["file"] = ("e.file_id", "e.file_name"),
        ["error"] = ("e.error_key", "e.error_key"),
        ["computer"] = ("e.computer", "e.computer"),
        ["origin"] = ("e.origin_id", "e.origin_name"),
    };

    private static ListDefinition Define(bool persons)
    {
        var personId = persons ? "e.person_id" : string.Format(CultureInfo.InvariantCulture, OwnPerson, "e", "person_id");
        var personName = persons ? "e.person_name" : string.Format(CultureInfo.InvariantCulture, OwnPerson, "e", "person_name");
        return new ListDefinition("e.*", "history_events e", "e.id")
            .Time("at", "e.at").Token("severity", "e.severity", sortable: false).Token("status", "e.status", sortable: false).Token("type", "e.type").Token("source", "e.source")
            .Token("error", "e.error_key", sortable: false).Token("printer", "e.printer_id", sortable: false).Text("printerName", "e.printer_name").Token("printerGroup", "e.printer_group_id", sortable: false)
            .Token("file", "e.file_id", sortable: false).Text("fileName", "e.file_name").Token("job", "e.job_id", sortable: false).Token("parent", "e.parent_id", sortable: false)
            .Token("person", personId, sortable: false).Text("personName", personName).Text("computer", "e.computer").Token("origin", "e.origin_id", sortable: false)
            .Text("message", "e.message", sortable: false).Text("detail", "e.detail", sortable: false).Token("archive", "e.archive_id", sortable: false)
            .Search("COALESCE(e.message, '')", "COALESCE(e.detail, '')", "COALESCE(e.printer_name, '')", "COALESCE(e.file_name, '')", "COALESCE(e.computer, '')", "COALESCE(e.origin_name, '')",
                "COALESCE(e.error, '')", "e.args", $"COALESCE({personName}, '')", "e.type", "e.id")
            .DefaultSort("-at").CountUpTo(10_000);
    }

    public async Task<Page<HistoryEvent>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        var (list, visible, view) = await PrepareAsync(access, ct);
        return (await db.ReadAsync(r => list.PageAsync<EventRow>(r, query, visible.Condition, visible.Args), ct)).Select(row => row.ToItem(view));
    }

    public async Task<IReadOnlyList<HistoryFacet>> FacetAsync(IAccess access, ListQuery query, string field, CancellationToken ct = default)
    {
        if (!FacetFields.TryGetValue(field, out var column)) throw CommonErrors.BadRequest.With(("part", "facet"), ("name", field));
        var (list, visible, _) = await PrepareAsync(access, ct);
        return await db.ReadAsync(async r =>
        {
            var (condition, parameters) = list.Condition(query with { Text = null, Filters = [.. query.Filters.Where(f => f.Field != field)] }, visible.Condition, visible.Args);
            var search = "";
            if (!string.IsNullOrWhiteSpace(query.Text))
            {
                parameters.Add("facet", Like.Contains(query.Text.Trim()));
                search = $" AND {{FOLD {column.Label}}} LIKE @facet ESCAPE '\\'";
            }
            var rows = await r.QueryAsync<FacetRow>(
                $"SELECT {column.Value} AS value, MAX({column.Label}) AS label, COUNT(*) AS count FROM history_events e WHERE {condition} AND {column.Value} IS NOT NULL{search} GROUP BY {column.Value} ORDER BY COUNT(*) DESC, {column.Value} LIMIT 100",
                parameters);
            return rows.Select(f => new HistoryFacet(f.Value, f.Label == f.Value ? null : f.Label, f.Count)).ToList();
        }, ct);
    }

    public async Task<HistoryEventDetail> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        var (_, visible, view) = await PrepareAsync(access, ct);
        return await db.ReadAsync(async r =>
        {
            var row = await FindAsync(r, visible, id);
            var parents = new List<EventRow>();
            var seen = new HashSet<string>(StringComparer.Ordinal) { row.Id };
            for (var parent = row.ParentId; parent is not null && seen.Add(parent) && parents.Count < 20;)
            {
                var found = await r.FirstAsync<EventRow>($"SELECT * FROM history_events e WHERE e.id = @event AND {visible.Condition}", With(visible, parent));
                if (found is null) break;
                parents.Insert(0, found);
                parent = found.ParentId;
            }
            var children = await r.QueryAsync<EventRow>($"SELECT * FROM history_events e WHERE e.parent_id = @event AND {visible.Condition} ORDER BY e.at, e.id LIMIT 100", With(visible, id));
            JobRow? job = null;
            if (row.JobId is not null && access.Has(Permissions.HistoryViewOwn))
            {
                var jobs = HistoryRules.Jobs(access);
                job = await r.FirstAsync<JobRow>($"SELECT * FROM history_jobs j WHERE j.id = @event AND j.incomplete = 0 AND {jobs.Condition}", With(jobs, row.JobId));
            }
            return new HistoryEventDetail
            {
                Event = row.ToItem(view), Parents = [.. parents.Select(p => p.ToItem(view))], Children = [.. children.Select(c => c.ToItem(view))], Job = job?.ToItem(view),
                CanResolve = row.Status == "open" && CanResolve(access, row),
            };
        }, ct);
    }

    /// <summary>Worum es ging, in keiner Sprache des Servers: Auftrag, Drucker oder Datei, sonst der gemeldete Text oder die Art.</summary>
    private static string SubjectOf(EventRow row)
    {
        var args = SetzereiJson.Read<Dictionary<string, object?>>(row.Args);
        return args?.GetValueOrDefault("job")?.ToString() ?? row.PrinterName ?? row.FileName ?? row.Message ?? row.Type;
    }

    /// <summary>Kennzeichnet ein offenes Ereignis als erledigt; schon erledigte bleiben, wie sie sind.</summary>
    public async Task ResolveAsync(IAccess access, string id, string? comment, CancellationToken ct = default)
    {
        var (_, visible, _) = await PrepareAsync(access, ct);
        var checks = new Validation();
        comment = checks.Text("comment", comment, 1000, multiline: true);
        checks.ThrowIfInvalid();
        await db.WriteAsync(async tx =>
        {
            var row = await FindAsync(tx, visible, id);
            if (!CanResolve(access, row)) throw CommonErrors.Forbidden.Error();
            if (row.Status != "open") return;
            await tx.ExecuteAsync("UPDATE history_events SET status = 'resolved', resolved_at = @now, resolved_by = @by, resolved_comment = @comment WHERE id = @id AND status = 'open'",
                new { now = clock.Now, by = access.Actor.ToRef().ToColumn(), comment, id });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("history", "history.eventResolved") { Target = new AuditTarget("event", id, SubjectOf(row)), Details = new { comment } });
            events.PublishAfter(tx, "history", new { @event = id, severity = row.Severity }, EventLog.ScopeOf(row));
        }, ct);
    }

    public async Task ExportAsync(IAccess access, ListQuery query, string format, Func<HistoryEvent, Task> write, CancellationToken ct = default)
    {
        access.Require(Permissions.HistoryExport);
        var (list, visible, view) = await PrepareAsync(access, ct);
        var count = await db.SnapshotAsync(async r =>
        {
            long written = 0;
            await foreach (var row in list.StreamAsync<EventRow>(r, query, visible.Condition, visible.Args).WithCancellation(ct))
            {
                await write(row.ToItem(view));
                written++;
            }
            return written;
        }, ct);
        await audit.WriteAsync(access.Actor, new AuditEntry("history", "history.exported") { Details = new { list = "events", format, count, filters = query.Filters, text = query.Text } }, ct);
    }

    private async Task<(ListDefinition List, Visible Visible, PersonView View)> PrepareAsync(IAccess access, CancellationToken ct)
    {
        var visible = HistoryRules.Events(access);
        var view = await rules.PersonsAsync(access, ct);
        return (Definitions[view.All ? 1 : 0], visible with { Args = new Dictionary<string, object?>(visible.Args) { ["own"] = access.Actor.Id ?? "" } }, view);
    }

    /// <summary>Um eine Störung am Drucker kümmert sich, wer ihn bedient, um alles andere, wer die Alarme betreut.</summary>
    private static bool CanResolve(IAccess access, EventRow row) =>
        access.Has(Permissions.OperationsAlerts) || (row.PrinterId is not null && access.HasPrinterGroup(row.PrinterGroupId, PrinterRight.Control));

    private static Dictionary<string, object?> With(Visible visible, string id) => new(visible.Args) { ["event"] = id };

    private static async Task<EventRow> FindAsync(DbSession session, Visible visible, string id) =>
        await session.FirstAsync<EventRow>($"SELECT * FROM history_events e WHERE e.id = @event AND {visible.Condition}", With(visible, id)) ?? throw CommonErrors.NotFound.Error();
}

/// <summary>Zeile einer Werteliste.</summary>
internal sealed class FacetRow
{
    public string Value { get; set; } = "";
    public string? Label { get; set; }
    public long Count { get; set; }
}
