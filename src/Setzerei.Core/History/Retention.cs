// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Reports;
using Setzerei.Core.Security;

namespace Setzerei.Core.History;

/// <summary>Bestand einer Art und was die Fristen davon betreffen.</summary>
/// <param name="Total">Einträge.</param>
/// <param name="Oldest">Ältester Eintrag.</param>
/// <param name="Affected">Davon beim nächsten Lauf betroffen.</param>
public sealed record RetentionCount(long Total, DateTimeOffset? Oldest, long Affected);

/// <summary>Bestand des Verlaufs unter gegebenen Fristen.</summary>
public sealed record RetentionPreview(RetentionCount Jobs, RetentionCount Values, RetentionCount Events, RetentionCount Alerts, RetentionCount Numbers);

/// <summary>
/// Setzt die Fristen durch: Personen entfernen, Werte löschen, Aufträge und Ereignisse auslagern oder löschen. Kleine Transaktionen, damit der
/// Druck nicht wartet. Offene Aufträge und aus einem Archiv Zurückgeholtes bleiben immer.
/// </summary>
internal sealed class Retention(Db db, ISettings settings, ArchiveService archives, IAuditLog audit, Clock clock)
{
    /// <summary>Wird nicht aufgezeichnet, wer druckt, bleibt der Name so lange am fertigen Auftrag: Eigene Aufträge lassen sich bis dahin wiederfinden und nachdrucken.</summary>
    private static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(1);

    private const int Batch = 500;

    /// <summary>Abgeschlossen, oder von einem Programm gemeldet und nie zu Ende gemeldet.</summary>
    private const string OldJobs = "archive_id IS NULL AND created_at < @jobs AND (state IN ('sent', 'printed', 'failed', 'canceled') OR external_key IS NOT NULL)";

    private const string OldEvents = "archive_id IS NULL AND at < @events";

    private const string OldValues = "archive_id IS NULL AND created_at < @values AND values_state = 'stored'";

    /// <summary>Bestand und Wirkung der Fristen, bevor sie gespeichert werden.</summary>
    public async Task<RetentionPreview> PreviewAsync(IAccess access, HistoryRetentionSettings? proposed, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsArchive);
        var retention = proposed ?? await settings.GetAsync<HistoryRetentionSettings>(ct);
        var args = await CutoffsAsync(retention, ct);
        return await db.ReadAsync(async r =>
        {
            async Task<RetentionCount> CountAsync(string table, string column, string condition, bool on, string total = "1 = 1")
            {
                var all = await r.FirstAsync<CountRow>($"SELECT COUNT(*) AS total, MIN({column}) AS oldest FROM {table} WHERE {total}");
                return new RetentionCount(all!.Total, all.Oldest is { } oldest ? DateTimeOffset.FromUnixTimeMilliseconds(oldest) : null, on ? await r.ScalarAsync<long>($"SELECT COUNT(*) FROM {table} WHERE {condition}", args) : 0);
            }
            var numbers = await r.FirstAsync<CountRow>("SELECT COUNT(*) AS total, MIN(day) AS oldest FROM report_daily");
            return new RetentionPreview(
                await CountAsync("history_jobs", "created_at", OldJobs, retention.JobsDays > 0), await CountAsync("history_jobs", "created_at", OldValues, retention.ValuesDays > 0, "values_state = 'stored'"),
                await CountAsync("history_events", "at", OldEvents, retention.EventsDays > 0), await CountAsync("alerts", "at", "at < @alerts", retention.AlertsDays > 0),
                new RetentionCount(numbers!.Total, numbers.Oldest is { } day ? new DateTimeOffset(DateOnly.FromDayNumber((int)day).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null,
                    retention.NumbersDays > 0 ? await r.ScalarAsync<long>("SELECT COUNT(*) FROM report_daily WHERE day < @numbers", args) : 0));
        }, ct);
    }

    /// <summary>Wendet alle Fristen an.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var retention = await settings.GetAsync<HistoryRetentionSettings>(ct);
        var recording = await settings.GetAsync<HistoryRecordingSettings>(ct);
        var args = await CutoffsAsync(retention, ct);
        if (recording.AnonymizeAfterDays > 0) await AnonymizeAsync(recording.AnonymizeAfterDays, ct);
        if (!recording.RecordPersons) await AnonymizePrintJobsAsync("j.changed_at < @before", clock.Now - ForgetAfter, ct);
        long values = 0, jobs = 0, events = 0, numbers = 0;
        if (retention.ValuesDays > 0)
        {
            values = await RepeatAsync(async tx =>
            {
                var ids = await tx.QueryAsync<string>($"SELECT id FROM history_jobs WHERE {OldValues} LIMIT {Batch}", args);
                if (ids.Count == 0) return 0;
                var batch = new { ids = JsonList.Of(ids) };
                await tx.ExecuteAsync("DELETE FROM history_values WHERE job_id {IN ids}", batch);
                return await tx.ExecuteAsync("UPDATE history_jobs SET values_state = 'removed' WHERE id {IN ids}", batch);
            }, ct);
        }
        if (retention.Action == RetentionAction.Archive)
        {
            if (retention.JobsDays > 0 || retention.EventsDays > 0) await archives.ArchiveAsync(retention.JobsDays > 0 ? OldJobs : null, retention.EventsDays > 0 ? OldEvents : null, args, Actor.System(), ct);
        }
        else
        {
            if (retention.JobsDays > 0) jobs = await RepeatAsync(tx => tx.ExecuteAsync($"DELETE FROM history_jobs WHERE id IN (SELECT id FROM history_jobs WHERE {OldJobs} LIMIT {Batch})", args), ct);
            if (retention.EventsDays > 0) events = await RepeatAsync(tx => tx.ExecuteAsync($"DELETE FROM history_events WHERE id IN (SELECT id FROM history_events WHERE {OldEvents} LIMIT {Batch})", args), ct);
        }
        if (retention.NumbersDays > 0)
        {
            numbers = await RepeatAsync(tx => tx.ExecuteAsync($"DELETE FROM report_daily WHERE id IN (SELECT id FROM report_daily WHERE day < @numbers LIMIT {Batch})", args), ct);
            await RepeatAsync(tx => tx.ExecuteAsync($"DELETE FROM report_errors WHERE id IN (SELECT id FROM report_errors WHERE day < @numbers LIMIT {Batch})", args), ct);
        }
        if (values + jobs + events + numbers > 0) await audit.WriteAsync(Actor.System(), new AuditEntry("history", "history.cleaned") { Details = new { jobs, values, events, numbers } }, ct);
        if (retention.Action != RetentionAction.Archive || (retention.JobsDays <= 0 && retention.EventsDays <= 0))
        {
            await archives.ArchiveAsync(null, null, args, Actor.System(), ct); // nichts Neues, aber ein unterbrochener Lauf bekommt noch seinen Abschluss
        }
    }

    private async Task AnonymizeAsync(int days, CancellationToken ct)
    {
        var before = clock.Now.AddDays(-days);
        // Aufträge und Tageszahlen an derselben Grenze: Wer einen Auftrag später noch ändert, zieht genau die Zahl ab, die er gezählt hat. Programme bleiben.
        var day = DailyNumbers.DayOf(before, (await settings.GetAsync<GeneralSettings>(ct)).Zone());
        await RepeatAsync(tx => tx.ExecuteAsync(
            $"""
            UPDATE history_jobs SET person_id = CASE WHEN person_kind = 'user' THEN NULL ELSE person_id END, person_name = CASE WHEN person_kind = 'user' THEN NULL ELSE person_name END,
                person_kind = CASE WHEN person_kind = 'user' THEN NULL ELSE person_kind END, on_behalf_of = NULL, confirmed_by = NULL
            WHERE id IN (SELECT id FROM history_jobs WHERE (counted_day < @day OR (counted_day IS NULL AND created_at < @before))
                AND (person_kind = 'user' OR on_behalf_of IS NOT NULL OR confirmed_by IS NOT NULL) LIMIT {Batch})
            """, new { before, day }), ct);
        await RepeatAsync(tx => tx.ExecuteAsync(
            $"""
            UPDATE history_events SET person_kind = NULL, person_id = NULL, person_name = NULL, resolved_by = NULL
            WHERE id IN (SELECT id FROM history_events WHERE at < @before AND (person_kind = 'user' OR resolved_by IS NOT NULL) LIMIT {Batch})
            """, new { before }), ct);
        await RepeatAsync(tx => DailyNumbers.AnonymizeAsync(tx, day, Batch), ct);
        await AnonymizePrintJobsAsync("j.created_at < @before", before, ct);
    }

    /// <summary>Dasselbe für die Druckaufträge selbst, die es für den Nachdruck noch gibt. Offene und unklare behalten ihre Namen: Dort muss jemand nachfragen können.</summary>
    private async Task AnonymizePrintJobsAsync(string old, DateTimeOffset before, CancellationToken ct)
    {
        const string person = "LIKE 'user|%'";
        const string nobody = "'user||'"; // eine Person, aber niemand Bestimmtes (PrincipalRef.ToColumn)
        var done = $"j.is_open = 0 AND j.state <> 'unclear' AND {old}";
        await RepeatAsync(tx => tx.ExecuteAsync(
            $"""
            UPDATE print_jobs SET created_by_id = CASE WHEN created_by {person} THEN NULL ELSE created_by_id END, created_by = CASE WHEN created_by {person} THEN {nobody} ELSE created_by END,
                on_behalf_of = NULL, confirmed_by = CASE WHEN confirmed_by {person} THEN {nobody} ELSE confirmed_by END
            WHERE id IN (SELECT j.id FROM print_jobs j WHERE {done}
                AND ((j.created_by {person} AND j.created_by <> {nobody}) OR j.on_behalf_of IS NOT NULL OR (j.confirmed_by {person} AND j.confirmed_by <> {nobody})) LIMIT {Batch})
            """, new { before }), ct);
        await RepeatAsync(tx => tx.ExecuteAsync(
            $"""
            UPDATE print_job_events SET actor = {nobody}
            WHERE id IN (SELECT e.id FROM print_job_events e JOIN print_jobs j ON j.id = e.job_id WHERE {done} AND e.actor {person} AND e.actor <> {nobody} LIMIT {Batch})
            """, new { before }), ct);
    }

    private async Task<long> RepeatAsync(Func<DbTx, Task<int>> step, CancellationToken ct)
    {
        long sum = 0;
        for (int count; (count = await db.WriteAsync(step, ct)) > 0;) sum += count;
        return sum;
    }

    private async Task<object> CutoffsAsync(HistoryRetentionSettings retention, CancellationToken ct)
    {
        var now = clock.Now;
        var zone = (await settings.GetAsync<GeneralSettings>(ct)).Zone();
        return new
        {
            jobs = now.AddDays(-retention.JobsDays), values = now.AddDays(-retention.ValuesDays), events = now.AddDays(-retention.EventsDays), alerts = now.AddDays(-retention.AlertsDays),
            numbers = DailyNumbers.DayOf(now, zone) - retention.NumbersDays,
        };
    }

    private sealed class CountRow
    {
        public long Total { get; set; }
        public long? Oldest { get; set; }
    }
}

/// <summary>Täglicher Lauf zur eingestellten Stunde.</summary>
internal sealed class RetentionTask(Retention retention, ISettings settings) : IScheduledTask
{
    public const string TaskName = "history.retention";
    private (int Hour, TimeZoneInfo Zone) _at = (2, TimeZoneInfo.Utc);

    public string Name => TaskName;

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public async Task RunAsync(CancellationToken ct)
    {
        _at = ((await settings.GetAsync<HistoryRetentionSettings>(ct)).Hour, (await settings.GetAsync<GeneralSettings>(ct)).Zone());
        await retention.RunAsync(ct);
    }

    public DateTimeOffset NextRun(DateTimeOffset lastStart) => DailyTime.Next(lastStart, _at.Hour, _at.Zone);
}
