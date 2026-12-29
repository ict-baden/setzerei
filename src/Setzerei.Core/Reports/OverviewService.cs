// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.Reports;

/// <summary>Zahlen des Tages.</summary>
/// <param name="Today">Heute.</param>
/// <param name="Yesterday">Gestern, ganzer Tag.</param>
/// <param name="OpenEvents">Offene Warnungen und Fehler; <c>null</c> ohne das Recht, sie zu sehen.</param>
public sealed record OverviewToday(ReportNumbers Today, ReportNumbers Yesterday, long? OpenEvents);

/// <summary>Drucker der Übersicht.</summary>
/// <param name="Available">Dieser Server verwaltet Drucker.</param>
/// <param name="Total">Sichtbare Drucker.</param>
/// <param name="Stopped">Drucker, die nicht drucken.</param>
public sealed record OverviewPrinters(bool Available, int Total, IReadOnlyList<StoppedPrinter> Stopped);

/// <summary>Stehender Drucker.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name.</param>
/// <param name="Reason"><c>offline</c>, <c>error</c>, <c>held</c> (Warteschlange angehalten) oder <c>disabled</c>.</param>
/// <param name="Reasons">Textschlüssel der gemeldeten Gründe.</param>
/// <param name="Since">Seit wann.</param>
public sealed record StoppedPrinter(string Id, string Name, string Reason, IReadOnlyList<string> Reasons, DateTimeOffset? Since);

/// <summary>Warteschlange eines Druckers.</summary>
/// <param name="Printer">Drucker.</param>
/// <param name="Waiting">Wartende Aufträge.</param>
/// <param name="Held">Davon angehalten.</param>
/// <param name="Sending">Werden gerade übertragen.</param>
/// <param name="Oldest">Annahme des ältesten wartenden, nicht angehaltenen Auftrags.</param>
public sealed record OverviewQueue(NamedRef Printer, long Waiting, long Held, long Sending, DateTimeOffset? Oldest);

/// <summary>Druckaktivität eines Rechners in den letzten 24 Stunden.</summary>
public sealed record OverviewComputer(string? Computer, long Jobs, long Labels, long Errors, DateTimeOffset LastAt, string? LastJobId);

/// <summary>Angaben für die Kacheln der Übersicht; jede Kachel fragt für sich.</summary>
internal sealed class OverviewService(Db db, ISettings settings, ReportService reports, Clock clock, IPrinterDirectory? printers = null, IPrinterStatusSource? status = null)
{
    public async Task<OverviewToday> TodayAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OverviewView);
        var today = await TodayAsync(ct);
        var days = await reports.DailyAsync(access, today.AddDays(-1), today, ct);
        long? open = null;
        if (access.Has(Permissions.HistoryViewAlerts))
        {
            var visible = History.HistoryRules.Events(access);
            open = await db.ReadAsync(r => r.ScalarAsync<long>($"SELECT COUNT(*) FROM history_events e WHERE e.status = 'open' AND {visible.Condition}", visible.Args), ct);
        }
        return new OverviewToday(days[1].Numbers, days[0].Numbers, open);
    }

    /// <summary>Tageszahlen der letzten <paramref name="count"/> Tage, heute eingerechnet.</summary>
    public async Task<IReadOnlyList<ReportSlice>> DaysAsync(IAccess access, int count, CancellationToken ct = default)
    {
        access.Require(Permissions.OverviewView);
        var today = await TodayAsync(ct);
        return await reports.DailyAsync(access, today.AddDays(1 - Math.Clamp(count, 1, 92)), today, ct);
    }

    public async Task<OverviewPrinters> PrintersAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OverviewView);
        if (printers is null) return new OverviewPrinters(false, 0, []);
        var all = await printers.ListAsync(access, PrinterRight.See, ct);
        var states = status is null ? new Dictionary<string, PrinterStatusInfo>() : await status.GetAsync([.. all.Select(p => p.Id)], ct);
        var stopped = new List<StoppedPrinter>();
        foreach (var printer in all)
        {
            var state = states.GetValueOrDefault(printer.Id);
            var reason = !printer.Enabled ? "disabled" : state?.Health == PrinterHealth.Offline ? "offline" : state?.Health == PrinterHealth.Error ? "error" : printer.Held ? "held" : null;
            if (reason is not null) stopped.Add(new StoppedPrinter(printer.Id, printer.Name, reason, state?.Reasons ?? [], reason is "offline" or "error" ? state?.Since : null));
        }
        // Störungen vor dem, was jemand mit Absicht abgeschaltet hat
        return new OverviewPrinters(true, all.Count, [.. stopped.OrderBy(p => p.Reason switch { "error" => 0, "offline" => 1, "held" => 2, _ => 3 }).ThenBy(p => NameKey.Of(p.Name), StringComparer.Ordinal)]);
    }

    public async Task<IReadOnlyList<OverviewQueue>> QueuesAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OverviewView);
        var (scope, groups) = access.PrinterGroups(PrinterRight.See).Sql("j.printer_group_id", "groups");
        var rows = await db.ReadAsync(r => r.QueryAsync<QueueRow>(
            $"""
            SELECT j.printer_id, MAX(j.printer_name) AS printer_name, CAST(SUM(CASE WHEN j.state_group = 'open' THEN 1 ELSE 0 END) AS BIGINT) AS waiting,
                CAST(SUM(CASE WHEN j.state = 'held' THEN 1 ELSE 0 END) AS BIGINT) AS held, CAST(SUM(CASE WHEN j.state_group = 'running' THEN 1 ELSE 0 END) AS BIGINT) AS sending,
                MIN(CASE WHEN j.state IN ('queued', 'waiting') THEN j.created_at END) AS oldest
            FROM history_jobs j WHERE j.state_group IN ('open', 'running') AND j.incomplete = 0 AND j.external_key IS NULL AND {scope}
            GROUP BY j.printer_id ORDER BY waiting DESC, j.printer_id LIMIT 200
            """, new { groups }), ct);
        return [.. rows.Select(q => new OverviewQueue(new NamedRef(q.PrinterId, q.PrinterName), q.Waiting, q.Held, q.Sending, q.Oldest))];
    }

    public async Task<IReadOnlyList<OverviewComputer>> ComputersAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OverviewView);
        var (scope, groups) = access.PrinterGroups(PrinterRight.See).Sql("j.printer_group_id", "groups");
        return await db.ReadAsync(async r =>
        {
            var rows = await r.QueryAsync<ComputerRow>(
                $"""
                SELECT j.computer, COUNT(*) AS jobs, CAST(SUM(CASE WHEN j.state_group = 'good' THEN j.labels ELSE 0 END) AS BIGINT) AS labels,
                    CAST(SUM(CASE WHEN j.state_group = 'bad' THEN 1 ELSE 0 END) AS BIGINT) AS errors, MAX(j.created_at) AS last_at, MAX(j.id) AS last_id
                FROM history_jobs j WHERE j.created_at >= @since AND j.incomplete = 0 AND {scope}
                GROUP BY j.computer ORDER BY jobs DESC, j.computer LIMIT 50
                """, new { since = clock.Now.AddDays(-1), groups });
            // Die Kennung verrät nichts, der Verweis soll aber nicht ins Leere führen.
            return rows.Select(c => new OverviewComputer(c.Computer, c.Jobs, c.Labels, c.Errors, c.LastAt, access.Has(Permissions.HistoryViewAll) ? c.LastId : null)).ToList();
        }, ct);
    }

    private async Task<DateOnly> TodayAsync(CancellationToken ct) => DateOnly.FromDayNumber(DailyNumbers.DayOf(clock.Now, (await settings.GetAsync<GeneralSettings>(ct)).Zone()));

    private sealed class QueueRow
    {
        public string PrinterId { get; set; } = "";
        public string PrinterName { get; set; } = "";
        public long Waiting { get; set; }
        public long Held { get; set; }
        public long Sending { get; set; }
        public DateTimeOffset? Oldest { get; set; }
    }

    private sealed class ComputerRow
    {
        public string? Computer { get; set; }
        public long Jobs { get; set; }
        public long Labels { get; set; }
        public long Errors { get; set; }
        public DateTimeOffset LastAt { get; set; }
        public string? LastId { get; set; }
    }
}
