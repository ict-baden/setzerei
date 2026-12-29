// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.Reports;

/// <summary>Wonach eine Auswertung aufteilt.</summary>
public enum ReportDimension
{
    /// <summary>Vorlagen.</summary>
    Template,

    /// <summary>Drucker.</summary>
    Printer,

    /// <summary>Druckergruppen.</summary>
    PrinterGroup,

    /// <summary>Benutzer und Zugänge; nur wenn eingeschaltet.</summary>
    Person,

    /// <summary>Herkunft (Oberfläche, Druck-API, Automatik …).</summary>
    Source,

    /// <summary>Webanwendung oder Auslöser.</summary>
    Origin,

    /// <summary>Rechner.</summary>
    Computer,

    /// <summary>Material.</summary>
    Material,

    /// <summary>Fehler nach Ursache.</summary>
    Error,
}

/// <summary>Zeitraum zum Vergleichen.</summary>
public enum ReportComparison
{
    /// <summary>Kein Vergleich.</summary>
    None,

    /// <summary>Gleich langer Zeitraum davor; bei ganzen Monaten der Vormonat.</summary>
    Previous,

    /// <summary>Derselbe Zeitraum im Vorjahr.</summary>
    LastYear,
}

/// <summary>Anfrage an eine Auswertung.</summary>
public sealed record ReportQuery
{
    /// <summary>Hauptzeilen.</summary>
    public ReportDimension By { get; init; }

    /// <summary>Erster Tag.</summary>
    public required DateOnly From { get; init; }

    /// <summary>Letzter Tag.</summary>
    public required DateOnly To { get; init; }

    /// <summary>Vergleich.</summary>
    public ReportComparison Compare { get; init; }

    /// <summary>Aufteilung der Hauptzeilen; nur für den Export.</summary>
    public ReportDimension? Detail { get; init; }

    /// <summary>Weitere Bedingungen: <c>template</c>, <c>printer</c>, <c>printerGroup</c>, <c>person</c>, <c>source</c>, <c>origin</c>, <c>computer</c>, <c>material</c>, <c>error</c>.</summary>
    public IReadOnlyList<ListFilter> Filters { get; init; } = [];
}

/// <summary>Kennzahlen.</summary>
/// <param name="Labels">Gedruckte Etiketten.</param>
/// <param name="Jobs">Abgeschlossene Aufträge, gescheiterte eingerechnet.</param>
/// <param name="Errors">Gescheiterte Aufträge; bei der Auswertung nach Fehlern die Zahl der Fehler.</param>
public sealed record ReportNumbers(long Labels, long Jobs, long Errors);

/// <summary>Zeile einer Auswertung.</summary>
/// <param name="Key">Wert der Aufteilung für Filter; <c>null</c> = ohne Angabe.</param>
/// <param name="Label">Anzeigename; <c>null</c>, wenn die Oberfläche ihn aus dem Schlüssel bildet.</param>
/// <param name="Numbers">Zahlen des Zeitraums.</param>
/// <param name="Previous">Zahlen des Vergleichszeitraums.</param>
/// <param name="Details">Unterzeilen (nur Export).</param>
public sealed record ReportRow(string? Key, string? Label, ReportNumbers Numbers, ReportNumbers? Previous, IReadOnlyList<ReportRow>? Details = null);

/// <summary>Abschnitt des zeitlichen Verlaufs.</summary>
/// <param name="From">Erster Tag.</param>
/// <param name="To">Letzter Tag.</param>
/// <param name="Numbers">Zahlen.</param>
public sealed record ReportSlice(DateOnly From, DateOnly To, ReportNumbers Numbers);

/// <summary>Ergebnis einer Auswertung.</summary>
public sealed record ReportResult
{
    /// <summary>Aufteilung.</summary>
    public required ReportDimension By { get; init; }

    /// <summary>Erster Tag.</summary>
    public required DateOnly From { get; init; }

    /// <summary>Letzter Tag.</summary>
    public required DateOnly To { get; init; }

    /// <summary>Erster Tag des Vergleichszeitraums.</summary>
    public DateOnly? PreviousFrom { get; init; }

    /// <summary>Letzter Tag des Vergleichszeitraums.</summary>
    public DateOnly? PreviousTo { get; init; }

    /// <summary>Summe über alles, auch über nicht gezeigte Zeilen.</summary>
    public required ReportNumbers Total { get; init; }

    /// <summary>Summe des Vergleichszeitraums.</summary>
    public ReportNumbers? PreviousTotal { get; init; }

    /// <summary>Zeilen, die mit den meisten Etiketten zuerst.</summary>
    public required IReadOnlyList<ReportRow> Rows { get; init; }

    /// <summary>Es gibt mehr Zeilen, als geliefert werden.</summary>
    public required bool Truncated { get; init; }

    /// <summary><c>day</c>, <c>week</c> oder <c>month</c>.</summary>
    public required string Interval { get; init; }

    /// <summary>Verlauf über die Zeit, lückenlos.</summary>
    public required IReadOnlyList<ReportSlice> Timeline { get; init; }

    /// <summary>Zeitzone, in der die Tage gelten.</summary>
    public required string TimeZone { get; init; }
}

/// <summary>Auswertungen über die Tageszahlen. Eine Auswertung ist eine Aufteilung; alle übrigen Teile sind gemeinsam.</summary>
internal sealed class ReportService(
    Db db, ISettings settings, HistoryRules rules, IAuditLog audit, IEnumerable<IHierarchySource> hierarchies, IPrinterDirectory? printers = null)
{
    private const int MaxRows = 1000;
    private const int MaxDays = 3700;

    private static readonly ListDefinition Daily = new ListDefinition("d.*", "report_daily d", "d.id")
        .Token("template", "d.template").Token("printer", "d.printer").Token("printerGroup", "d.printer_group_id").Token("person", "d.person").Token("source", "d.source")
        .Token("origin", "d.origin").Token("computer", "d.computer").Token("material", "d.material").DefaultSort("template");

    private static readonly ListDefinition Errors = new ListDefinition("d.*", "report_errors d", "d.id")
        .Token("template", "d.template").Token("printer", "d.printer").Token("printerGroup", "d.printer_group_id").Token("source", "d.source").Token("computer", "d.computer")
        .Token("error", "COALESCE(d.error, d.type)").DefaultSort("template");

    /// <summary>Wert und Name je Aufteilung.</summary>
    private static (string Key, string Label) Columns(ReportDimension by) => by switch
    {
        ReportDimension.Template => ("d.template", "d.template_name"),
        ReportDimension.Printer => ("d.printer", "d.printer_name"),
        ReportDimension.PrinterGroup => ("d.printer_group_id", "d.printer_group_id"),
        ReportDimension.Person => ("d.person", "d.person_name"),
        ReportDimension.Source => ("d.source", "d.source"),
        ReportDimension.Origin => ("d.origin", "d.origin_name"),
        ReportDimension.Computer => ("d.computer", "d.computer"),
        ReportDimension.Material => ("d.material", "d.material"),
        ReportDimension.Error => ("COALESCE(d.error, d.type)", "COALESCE(d.error, d.type)"),
        _ => throw new ArgumentOutOfRangeException(nameof(by)),
    };

    public async Task<ReportResult> GetAsync(IAccess access, ReportQuery query, CancellationToken ct = default)
    {
        await CheckAsync(access, query, ct);
        var zone = await settings.GetAsync<GeneralSettings>(ct);
        var previous = PreviousOf(query);
        var groups = await GroupNamesAsync(ct);
        var result = await db.ReadAsync(async r =>
        {
            var rows = await RowsAsync(r, access, query, query.By, query.From, query.To, null);
            var before = previous is { } p ? await RowsAsync(r, access, query, query.By, p.From, p.To, null) : null;
            var days = await DaysAsync(r, access, query);
            var keys = rows.Keys.Concat(before is null ? [] : before.Keys).Distinct().ToList();
            var all = keys.Select(k => new ReportRow(k.Value, Label(query.By, k.Value, rows.GetValueOrDefault(k)?.Label ?? before?.GetValueOrDefault(k)?.Label, groups),
                rows.GetValueOrDefault(k)?.Numbers ?? new ReportNumbers(0, 0, 0), before is null ? null : before.GetValueOrDefault(k)?.Numbers ?? new ReportNumbers(0, 0, 0))).ToList();
            var (interval, timeline) = Slices(query.From, query.To, days);
            return new ReportResult
            {
                By = query.By, From = query.From, To = query.To, PreviousFrom = previous?.From, PreviousTo = previous?.To, Total = Sum(rows.Values.Select(v => v.Numbers)),
                PreviousTotal = before is null ? null : Sum(before.Values.Select(v => v.Numbers)), Rows = all, Truncated = false, Interval = interval, Timeline = timeline, TimeZone = zone.TimeZone,
            };
        }, ct);
        var sorted = Sort(query.By == ReportDimension.Printer && query.Filters.Count == 0 ? await WithUnusedAsync(access, result.Rows, previous is not null, ct) : result.Rows);
        return result with { Rows = [.. sorted.Take(MaxRows)], Truncated = sorted.Count > MaxRows };
    }

    /// <summary>Wie <see cref="GetAsync"/>, mit Unterzeilen und Eintrag im Systemverlauf.</summary>
    public async Task<ReportResult> ExportAsync(IAccess access, ReportQuery query, string format, CancellationToken ct = default)
    {
        access.Require(Permissions.HistoryExport);
        if (query.Detail is { } wanted) await CheckAsync(access, query with { By = wanted }, ct);
        if (query.Detail is { } other && (other == query.By || (other == ReportDimension.Error) != (query.By == ReportDimension.Error) && query.By != ReportDimension.Error)) throw CommonErrors.BadRequest.With(("part", "query"), ("name", "detail"));
        var result = await GetAsync(access, query, ct);
        if (query.Detail is { } detail)
        {
            var groups = await GroupNamesAsync(ct);
            var parts = await db.ReadAsync(r => RowsAsync(r, access, query, detail, query.From, query.To, query.By), ct);
            var byParent = parts.ToLookup(p => p.Key.Parent, p => new ReportRow(p.Key.Value, Label(detail, p.Key.Value, p.Value.Label, groups), p.Value.Numbers, null));
            result = result with { Rows = [.. result.Rows.Select(r => r with { Details = [.. Sort([.. byParent[r.Key]])] })] };
        }
        await audit.WriteAsync(access.Actor, new AuditEntry("reports", "reports.exported") { Details = new { report = query.By, format, from = query.From.ToString("O"), to = query.To.ToString("O"), count = result.Rows.Count } }, ct);
        return result;
    }

    /// <summary>Tägliche Zahlen für die Übersicht, ohne Aufteilung.</summary>
    public async Task<IReadOnlyList<ReportSlice>> DailyAsync(IAccess access, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var query = new ReportQuery { From = from, To = to };
        var days = await db.ReadAsync(r => DaysAsync(r, access, query), ct);
        return [.. Enumerable.Range(from.DayNumber, to.DayNumber - from.DayNumber + 1).Select(d => new ReportSlice(DateOnly.FromDayNumber(d), DateOnly.FromDayNumber(d), days.GetValueOrDefault(d) ?? new ReportNumbers(0, 0, 0)))];
    }

    /// <summary>Vergleichszeitraum: bei ganzen Monaten ganze Monate, sonst gleich viele Tage unmittelbar davor.</summary>
    internal static (DateOnly From, DateOnly To)? PreviousOf(ReportQuery query)
    {
        switch (query.Compare)
        {
            case ReportComparison.LastYear:
                return (query.From.AddYears(-1), query.To.AddYears(-1));
            case ReportComparison.Previous when query.From.Day == 1 && query.To.AddDays(1).Day == 1:
                var months = (query.To.Year - query.From.Year) * 12 + query.To.Month - query.From.Month + 1;
                return (query.From.AddMonths(-months), query.From.AddDays(-1));
            case ReportComparison.Previous:
                var days = query.To.DayNumber - query.From.DayNumber + 1;
                return (query.From.AddDays(-days), query.From.AddDays(-1));
            default:
                return null;
        }
    }

    private async Task CheckAsync(IAccess access, ReportQuery query, CancellationToken ct)
    {
        access.Require(Permissions.ReportsView);
        if (query.To < query.From) throw new Validation().Add("to", "reports.periodReversed").ToException();
        if (query.To.DayNumber - query.From.DayNumber >= MaxDays || query.From.Year < 1000) throw new Validation().Add("from", "reports.periodTooLong").ToException();
        if (query.By != ReportDimension.Person && query.Filters.All(f => f.Field != "person")) return;
        if (!(await settings.GetAsync<HistoryRecordingSettings>(ct)).UserReport) throw HistoryErrors.UserReportOff.Error();
        if (!(await rules.PersonsAsync(access, ct)).All) throw CommonErrors.Forbidden.Error();
    }

    private static (string Table, string Condition, Dapper.DynamicParameters Parameters) Source(IAccess access, ReportQuery query)
    {
        var (scope, groups) = access.PrinterGroups(PrinterRight.See).Sql("d.printer_group_id", "groups");
        var errors = query.By == ReportDimension.Error || query.Filters.Any(f => f.Field == "error");
        // Fehler ohne Drucker gehören keiner Gruppe und verraten nichts über eine; Aufträge haben immer einen Drucker.
        var where = errors ? $"(d.printer IS NULL OR {scope})" : scope;
        var (condition, parameters) = (errors ? Errors : Daily).Condition(new ListQuery { Filters = query.Filters }, where, new Dictionary<string, object?> { ["groups"] = groups });
        return (errors ? "report_errors" : "report_daily", condition, parameters);
    }

    private static async Task<Dictionary<RowKey, RowValue>> RowsAsync(DbSession session, IAccess access, ReportQuery query, ReportDimension by, DateOnly from, DateOnly to, ReportDimension? parent)
    {
        var (table, condition, parameters) = Source(access, query);
        parameters.Add("from", from.DayNumber);
        parameters.Add("to", to.DayNumber);
        var (key, label) = Columns(by);
        var above = parent is { } p ? Columns(p).Key : "NULL";
        var numbers = table == "report_errors" ? "0 AS labels, 0 AS jobs" : "CAST(SUM(d.labels) AS BIGINT) AS labels, CAST(SUM(d.jobs) AS BIGINT) AS jobs";
        var rows = await session.QueryAsync<SumRow>(
            $"""
            SELECT CAST({above} AS TEXT) AS parent, {key} AS value, {label} AS label, MAX(d.day) AS last, {numbers}, CAST(SUM(d.errors) AS BIGINT) AS errors
            FROM {table} d WHERE d.day BETWEEN @from AND @to AND {condition}
            GROUP BY {(parent is null ? "" : above + ", ")}{key}{(label == key ? "" : ", " + label)}
            HAVING SUM(d.errors) <> 0{(table == "report_errors" ? "" : " OR SUM(d.jobs) <> 0")}
            """, parameters);
        // Umbenannte Dinge stehen mit mehreren Namen in den Zahlen; es gilt der jüngste.
        return rows.GroupBy(r => new RowKey(r.Parent, r.Value)).ToDictionary(g => g.Key, g => new RowValue(g.MaxBy(r => r.Last)!.Label, Sum(g.Select(r => new ReportNumbers(r.Labels, r.Jobs, r.Errors)))));
    }

    private static async Task<Dictionary<int, ReportNumbers>> DaysAsync(DbSession session, IAccess access, ReportQuery query)
    {
        var (table, condition, parameters) = Source(access, query);
        parameters.Add("from", query.From.DayNumber);
        parameters.Add("to", query.To.DayNumber);
        var numbers = table == "report_errors" ? "0 AS labels, 0 AS jobs" : "CAST(SUM(d.labels) AS BIGINT) AS labels, CAST(SUM(d.jobs) AS BIGINT) AS jobs";
        var rows = await session.QueryAsync<SumRow>($"SELECT d.day AS last, {numbers}, CAST(SUM(d.errors) AS BIGINT) AS errors FROM {table} d WHERE d.day BETWEEN @from AND @to AND {condition} GROUP BY d.day", parameters);
        return rows.ToDictionary(r => r.Last, r => new ReportNumbers(r.Labels, r.Jobs, r.Errors));
    }

    /// <summary>Tage zu Tagen, Wochen (ab Montag) oder Monaten zusammengefasst, je nach Länge des Zeitraums.</summary>
    internal static (string Interval, IReadOnlyList<ReportSlice> Slices) Slices(DateOnly from, DateOnly to, IReadOnlyDictionary<int, ReportNumbers> days)
    {
        var length = to.DayNumber - from.DayNumber + 1;
        var interval = length <= 45 ? "day" : length <= 270 ? "week" : "month";
        var slices = new List<ReportSlice>();
        for (var start = from; start <= to;)
        {
            var end = interval switch
            {
                "day" => start,
                "week" => start.AddDays(6 - ((int)start.DayOfWeek + 6) % 7),
                _ => new DateOnly(start.Year, start.Month, 1).AddMonths(1).AddDays(-1),
            };
            if (end > to) end = to;
            slices.Add(new ReportSlice(start, end, Sum(Enumerable.Range(start.DayNumber, end.DayNumber - start.DayNumber + 1).Select(d => days.GetValueOrDefault(d)).OfType<ReportNumbers>())));
            start = end.AddDays(1);
        }
        return (interval, slices);
    }

    /// <summary>Ergänzt Drucker ohne einen einzigen Auftrag: Gerade die ungenutzten sind beim Vergleich der Auslastung interessant.</summary>
    private async Task<IReadOnlyList<ReportRow>> WithUnusedAsync(IAccess access, IReadOnlyList<ReportRow> rows, bool compare, CancellationToken ct)
    {
        if (printers is null) return rows;
        var known = rows.Select(r => r.Key).ToHashSet();
        var none = new ReportNumbers(0, 0, 0);
        return [.. rows, .. (await printers.ListAsync(access, PrinterRight.See, ct)).Where(p => !known.Contains(p.Id)).Select(p => new ReportRow(p.Id, p.Name, none, compare ? none : null))];
    }

    private async Task<IReadOnlyDictionary<string, string>> GroupNamesAsync(CancellationToken ct)
    {
        var source = hierarchies.FirstOrDefault(h => h.Kind == HierarchyKind.PrinterGroup);
        return source is null ? new Dictionary<string, string>() : (await db.ReadAsync(source.LoadAsync, ct)).ToDictionary(n => n.Id, n => n.Name);
    }

    private static string? Label(ReportDimension by, string? key, string? label, IReadOnlyDictionary<string, string> groups) => by switch
    {
        ReportDimension.PrinterGroup => key is null ? null : groups.GetValueOrDefault(key),
        ReportDimension.Source or ReportDimension.Error or ReportDimension.Material => null,
        _ => key is null ? null : label,
    };

    private static List<ReportRow> Sort(IReadOnlyList<ReportRow> rows) =>
        [.. rows.OrderByDescending(r => r.Numbers.Labels).ThenByDescending(r => r.Numbers.Errors).ThenByDescending(r => r.Previous?.Labels ?? 0).ThenBy(r => r.Label ?? r.Key, StringComparer.Ordinal)];

    private static ReportNumbers Sum(IEnumerable<ReportNumbers> numbers) =>
        numbers.Aggregate(new ReportNumbers(0, 0, 0), (sum, n) => new ReportNumbers(sum.Labels + n.Labels, sum.Jobs + n.Jobs, sum.Errors + n.Errors));

    private readonly record struct RowKey(string? Parent, string? Value);

    private sealed record RowValue(string? Label, ReportNumbers Numbers);

    private sealed class SumRow
    {
        public string? Parent { get; set; }
        public string? Value { get; set; }
        public string? Label { get; set; }
        public int Last { get; set; }
        public long Labels { get; set; }
        public long Jobs { get; set; }
        public long Errors { get; set; }
    }
}
