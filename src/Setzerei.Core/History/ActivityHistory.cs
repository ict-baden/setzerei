// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.History;

/// <summary>Art eines Eintrags in der Gesamtansicht.</summary>
public enum ActivityKind
{
    /// <summary>Druckauftrag.</summary>
    Job,

    /// <summary>Ereignis oder Fehler.</summary>
    Event,

    /// <summary>Eintrag des Systemverlaufs.</summary>
    Audit,
}

/// <summary>Eintrag der Gesamtansicht; genau eine der drei Angaben ist gesetzt.</summary>
public sealed record ActivityItem
{
    /// <summary>Art und Kennung, z. B. <c>job:0192…</c>.</summary>
    public required string Id { get; init; }

    /// <summary>Art.</summary>
    public required ActivityKind Kind { get; init; }

    /// <summary>Zeitpunkt.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Druckauftrag.</summary>
    public HistoryJob? Job { get; init; }

    /// <summary>Ereignis.</summary>
    public HistoryEvent? Event { get; init; }

    /// <summary>Eintrag des Systemverlaufs.</summary>
    public AuditItem? Audit { get; init; }
}

/// <summary>
/// Druckaufträge, Ereignisse und Systemverlauf in einer zeitlichen Folge. Jede Art erscheint nur, wenn der Aufrufer auch ihre eigene Liste sehen darf.
/// </summary>
internal sealed class ActivityHistory(Db db, HistoryRules rules)
{
    public async Task<Page<ActivityItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        var view = await rules.PersonsAsync(access, ct);
        var args = new Dictionary<string, object?> { ["own"] = access.Actor.Id ?? "" };
        var parts = new List<string>();
        var name = view.All ? "COALESCE({0}.person_name, '')" : "(CASE WHEN {0}.person_id = @own OR {0}.person_kind <> 'user' THEN {0}.person_name ELSE '' END)";
        var person = view.All ? "{0}.person_id" : "(CASE WHEN {0}.person_id = @own OR {0}.person_kind <> 'user' THEN {0}.person_id END)";
        if (access.Has(Permissions.HistoryViewOwn))
        {
            var jobs = HistoryRules.Jobs(access);
            foreach (var (key, value) in jobs.Args) args[key] = value;
            parts.Add($"""
                SELECT 'job:' || j.id AS id, 'job' AS kind, j.created_at AS at, (CASE WHEN j.state_group = 'bad' THEN 'error' ELSE 'info' END) AS severity, {Of(person, "j")} AS person,
                    j.printer_id AS printer, j.computer AS computer,
                    COALESCE(j.name, '') || ' ' || COALESCE(j.template_name, '') || ' ' || j.printer_name || ' ' || COALESCE(j.computer, '') || ' ' || {Of(name, "j")} AS text
                FROM history_jobs j WHERE j.incomplete = 0 AND {jobs.Condition}
                """);
        }
        if (access.Has(Permissions.HistoryViewAlerts))
        {
            var events = HistoryRules.Events(access);
            foreach (var (key, value) in events.Args) args[key] = value;
            parts.Add($"""
                SELECT 'event:' || e.id AS id, 'event' AS kind, e.at AS at, e.severity AS severity, {Of(person, "e")} AS person, e.printer_id AS printer, e.computer AS computer,
                    e.type || ' ' || COALESCE(e.message, '') || ' ' || COALESCE(e.detail, '') || ' ' || COALESCE(e.printer_name, '') || ' ' || COALESCE(e.file_name, '') || ' ' || COALESCE(e.origin_name, '')
                        || ' ' || COALESCE(e.computer, '') || ' ' || {Of(name, "e")} AS text
                FROM history_events e WHERE {events.Condition}
                """);
        }
        if (access.Has(Permissions.AuditView))
        {
            parts.Add("""
                SELECT 'audit:' || CAST(a.number AS TEXT) AS id, 'audit' AS kind, a.at AS at, (CASE WHEN a.success = 1 THEN 'info' ELSE 'warning' END) AS severity, a.actor_id AS person,
                    CAST(NULL AS TEXT) AS printer, CAST(NULL AS TEXT) AS computer, a.action || ' ' || a.actor_name || ' ' || COALESCE(a.target_name, '') || ' ' || COALESCE(a.address, '') AS text
                FROM audit_log a
                """);
        }
        if (parts.Count == 0) throw CommonErrors.Forbidden.Error();

        var list = new ListDefinition("x.id, x.kind, x.at", $"({string.Join(" UNION ALL ", parts)}) x", "x.id")
            .Time("at", "x.at").Token("kind", "x.kind", sortable: false).Token("severity", "x.severity", sortable: false).Token("person", "x.person", sortable: false)
            .Token("printer", "x.printer", sortable: false).Text("computer", "x.computer", sortable: false).Search("x.text").DefaultSort("-at").CountUpTo(10_000);
        return await db.ReadAsync(async r =>
        {
            var page = await list.PageAsync<Row>(r, query, null, args);
            var jobRows = await LoadAsync<JobRow>(r, page, "job", "SELECT * FROM history_jobs WHERE id {IN ids}");
            var eventRows = await LoadAsync<EventRow>(r, page, "event", "SELECT * FROM history_events WHERE id {IN ids}");
            var auditRows = await LoadAsync<AuditRow>(r, page, "audit", "SELECT * FROM audit_log WHERE CAST(number AS TEXT) {IN ids}");
            var jobs = jobRows.ToDictionary(j => "job:" + j.Id, j => j.ToItem(view));
            var events = eventRows.ToDictionary(e => "event:" + e.Id, e => e.ToItem(view));
            var audits = auditRows.Select(AuditService.Map).ToDictionary(a => "audit:" + a.Number);
            return page.Select(row => new ActivityItem
            {
                Id = row.Id, Kind = EnumText.Parse<ActivityKind>(row.Kind), At = row.At, Job = jobs.GetValueOrDefault(row.Id), Event = events.GetValueOrDefault(row.Id), Audit = audits.GetValueOrDefault(row.Id),
            });
        }, ct);
    }

    private static string Of(string expression, string alias) => expression.Replace("{0}", alias, StringComparison.Ordinal);

    private static async Task<IReadOnlyList<T>> LoadAsync<T>(DbSession session, Page<Row> page, string kind, string sql)
    {
        var ids = page.Items.Where(i => i.Kind == kind).Select(i => i.Id[(kind.Length + 1)..]).ToList();
        return ids.Count == 0 ? [] : await session.QueryAsync<T>(sql, new { ids = JsonList.Of(ids) });
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "";
        public DateTimeOffset At { get; set; }
    }
}
