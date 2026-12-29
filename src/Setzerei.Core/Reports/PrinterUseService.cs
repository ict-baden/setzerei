// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Computers;
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.Reports;

/// <summary>Letzter Auftrag eines Druckers.</summary>
public sealed record PrinterLastJob
{
    /// <summary>Auftrag im Druckverlauf.</summary>
    public required string Id { get; init; }

    /// <summary>Zeitpunkt.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Wer gedruckt hat, soweit der Betrachter Namen sieht.</summary>
    public PrincipalRef? Person { get; init; }

    /// <summary>Rechner.</summary>
    public string? Computer { get; init; }

    /// <summary>Herkunft.</summary>
    public required string Source { get; init; }

    /// <summary>Webanwendung oder Automatik.</summary>
    public string? Origin { get; init; }

    /// <summary>Vorlage.</summary>
    public string? Template { get; init; }
}

/// <summary>Nutzung eines Druckers.</summary>
public sealed record PrinterUseItem
{
    /// <summary>Kennung; <c>null</c> für Drucker, die nur Arbeitsplätze melden oder die es nicht mehr gibt.</summary>
    public string? Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Gruppe.</summary>
    public string? Group { get; init; }

    /// <summary>Computer mit Agent, an dem der Drucker hängt, soweit der Betrachter ihn sieht.</summary>
    public NamedRef? AtComputer { get; init; }

    /// <summary>Standort dieses Computers.</summary>
    public NamedRef? Site { get; init; }

    /// <summary>Eingeschaltet; <c>null</c> ohne Kennung.</summary>
    public bool? Enabled { get; init; }

    /// <summary>Letzter Tag mit einem Auftrag; bleibt auch, wenn der Druckverlauf schon gelöscht ist.</summary>
    public DateOnly? LastDay { get; init; }

    /// <summary>Letzter Auftrag, solange der Druckverlauf ihn kennt.</summary>
    public PrinterLastJob? Last { get; init; }

    /// <summary>Etiketten im Zeitraum.</summary>
    public required long Labels { get; init; }

    /// <summary>Aufträge im Zeitraum.</summary>
    public required long Jobs { get; init; }

    /// <summary>Im Zeitraum nicht benutzt.</summary>
    public required bool Unused { get; init; }
}

/// <summary>Zuletzt genutzte Drucker: wer wann von wo auf welchem Gerät gedruckt hat, und welche niemand mehr braucht.</summary>
internal sealed class PrinterUseService(Db db, HistoryRules rules, ISettings settings, IAuditLog audit, Clock clock, IEnumerable<IHierarchySource> hierarchies)
{
    private const int MaxDays = 3650;

    public async Task<IReadOnlyList<PrinterUseItem>> GetAsync(IAccess access, int days, CancellationToken ct = default)
    {
        access.Require(Permissions.ReportsView);
        if (days is < 1 or > MaxDays) throw new Validation().Add("days", "common.outOfRange", ("min", 1), ("max", MaxDays)).ToException();
        var view = await rules.PersonsAsync(access, ct);
        var zone = (await settings.GetAsync<GeneralSettings>(ct)).Zone();
        var from = DailyNumbers.DayOf(clock.Now, zone) - days + 1;
        var source = hierarchies.FirstOrDefault(h => h.Kind == HierarchyKind.PrinterGroup);
        return await db.ReadAsync(async r =>
        {
            var names = source is null ? [] : (await source.LoadAsync(r)).ToDictionary(n => n.Id, n => n.Name);
            var (scope, groups) = access.PrinterGroups(PrinterRight.See).Sql("group_id", "groups");
            var printers = await r.QueryAsync<PrinterLine>($"SELECT id, name, group_id, enabled, computer_id FROM printers WHERE {scope}", new Dictionary<string, object?> { ["groups"] = groups });
            (scope, groups) = access.PrinterGroups(PrinterRight.See).Sql("d.printer_group_id", "groups");
            var used = (await r.QueryAsync<UsedLine>(
                $"""
                SELECT d.printer, MAX(d.printer_name) AS name, MAX(d.printer_group_id) AS group_id, MAX(d.day) AS last_day,
                    CAST(SUM(CASE WHEN d.day >= @from THEN d.labels ELSE 0 END) AS BIGINT) AS labels, CAST(SUM(CASE WHEN d.day >= @from THEN d.jobs ELSE 0 END) AS BIGINT) AS jobs
                FROM report_daily d WHERE d.printer IS NOT NULL AND d.jobs > 0 AND {scope} GROUP BY d.printer
                """, new Dictionary<string, object?> { ["groups"] = groups, ["from"] = from })).ToDictionary(u => u.Printer, StringComparer.Ordinal);
            var last = access.Has(Permissions.HistoryViewAll) ? await LastAsync(r, access) : [];
            var places = await ComputerService.PlacesAsync(r, access, printers.Select(p => p.ComputerId).OfType<string>());
            var known = printers.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            var gone = (await r.QueryAsync<string>("SELECT id FROM printers")).ToHashSet(StringComparer.Ordinal);
            return (IReadOnlyList<PrinterUseItem>)
            [
                .. printers.Select(p => Item(p.Id, p.Id, p.Name, p.GroupId, p.Enabled, used.GetValueOrDefault(p.Id), p.ComputerId))
                    // Was es in der Verwaltung gibt, der Fragende aber nicht sieht, bleibt weg.
                    .Concat(used.Values.Where(u => !known.Contains(u.Printer) && !gone.Contains(u.Printer)).Select(u => Item(u.Printer, null, u.Name ?? u.Printer.TrimStart('~'), u.GroupId, null, u)))
                    .OrderByDescending(p => p.Last?.At.UtcDateTime ?? p.LastDay?.ToDateTime(TimeOnly.MinValue) ?? DateTime.MinValue).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            ];

            PrinterUseItem Item(string key, string? id, string name, string? group, bool? enabled, UsedLine? use, string? computerId = null)
            {
                var job = last.GetValueOrDefault(key);
                var person = job?.PersonId is null && job?.PersonName is null ? null : new PrincipalRef(job.PersonId, job.PersonName ?? "", EnumText.Parse<ActorKind>(job.PersonKind ?? "user"));
                var place = computerId is null ? default : places.GetValueOrDefault(computerId);
                return new PrinterUseItem
                {
                    AtComputer = place.Computer, Site = place.Site,
                    Id = id, Name = name, Group = group is null ? null : names.GetValueOrDefault(group), Enabled = enabled, LastDay = use is null ? null : DateOnly.FromDayNumber(use.LastDay), Labels = use?.Labels ?? 0, Jobs = use?.Jobs ?? 0, Unused = use is null || use.LastDay < from,
                    Last = job is null ? null : new PrinterLastJob { Id = job.Id, At = job.CreatedAt, Person = view.Shows(person) ? person : null, Computer = job.Computer, Source = job.Source, Origin = job.OriginName, Template = job.TemplateName is null ? null : HistoryRules.LabelName(job.TemplateName) },
                };
            }
        }, ct);
    }

    /// <summary>Wie <see cref="GetAsync"/>, mit Eintrag im Systemverlauf.</summary>
    public async Task<IReadOnlyList<PrinterUseItem>> ExportAsync(IAccess access, int days, string format, CancellationToken ct = default)
    {
        access.Require(Permissions.HistoryExport);
        var items = await GetAsync(access, days, ct);
        await audit.WriteAsync(access.Actor, new AuditEntry("reports", "reports.exported") { Details = new { report = "printerUse", format, days, count = items.Count } }, ct);
        return items;
    }

    /// <summary>Jüngster Auftrag je Drucker; Geräte ohne Kennung zählen nach ihrem Namen.</summary>
    private static async Task<Dictionary<string, JobRow>> LastAsync(DbSession session, IAccess access)
    {
        var (scope, groups) = access.PrinterGroups(PrinterRight.See).Sql("j.printer_group_id", "groups");
        var rows = await session.QueryAsync<JobRow>(
            $"""
            SELECT j.* FROM history_jobs j JOIN (SELECT printer_id, printer_name, MAX(created_at) AS at FROM history_jobs GROUP BY printer_id, printer_name) m
                ON m.printer_id = j.printer_id AND m.printer_name = j.printer_name AND m.at = j.created_at WHERE {scope}
            """, new Dictionary<string, object?> { ["groups"] = groups });
        return rows.GroupBy(j => DailyNumbers.KeyOf(j.PrinterId, j.PrinterName) ?? "", StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.OrderByDescending(j => j.CreatedAt).ThenByDescending(j => j.Id, StringComparer.Ordinal).First(), StringComparer.Ordinal);
    }

    private sealed class PrinterLine
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? GroupId { get; set; }
        public string? ComputerId { get; set; }
        public bool Enabled { get; set; }
    }

    private sealed class UsedLine
    {
        public string Printer { get; set; } = "";
        public string? Name { get; set; }
        public string? GroupId { get; set; }
        public int LastDay { get; set; }
        public long Labels { get; set; }
        public long Jobs { get; set; }
    }
}
