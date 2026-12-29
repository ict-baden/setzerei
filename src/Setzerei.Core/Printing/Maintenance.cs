// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printing;

/// <summary>
/// Gibt nach einem Absturz die Alleinrechte an Warteschlangen frei, statt ihren Ablauf abzuwarten. Nur bei SQLite: Dort hält die Sperre des
/// Datenordners fest, dass kein anderer Server mehr läuft. Bei PostgreSQL könnte ein anderer Knoten gerade senden.
/// </summary>
internal sealed class ReleaseOldLeases(Db db) : IStartupStep
{
    public async Task RunAsync(CancellationToken ct)
    {
        if (db.Kind != DatabaseKind.Sqlite) return;
        await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE leases SET expires_at = 0 WHERE name LIKE @prefix", new { prefix = PrinterLease.NameOf("") + "%" }), ct);
    }
}

/// <summary>
/// Nach dem Zurückspielen einer Sicherung druckt nichts von selbst: Was damals wartete, kann längst gedruckt sein. Offene Aufträge werden
/// angehalten, gerade übertragene sind unklar.
/// </summary>
internal sealed class PrintingRestoreCleanup(PrintJobStore store) : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        var ids = await tx.QueryAsync<string>("SELECT id FROM print_jobs WHERE is_open = 1 AND (state <> 'held' OR hold_until IS NOT NULL) ORDER BY id");
        var error = PrintingErrors.Restored.Info();
        foreach (var id in ids)
        {
            if (await PrintJobStore.FindAsync(tx, id) is not { } job) continue;
            job.Error = SetzereiJson.Write(error);
            job.HoldUntil = null;
            var entry = new JobEvent("restored") { Error = error };
            if (job.JobState == PrintJobState.Held) await store.UpdateAsync(tx, job, entry);
            else await store.ChangeAsync(tx, job, job.JobState == PrintJobState.Sending ? PrintJobState.Unclear : PrintJobState.Held, entry);
        }
        await tx.ExecuteAsync("UPDATE print_jobs SET confirm_at = NULL WHERE confirm_at IS NOT NULL");
    }
}

/// <summary>Löscht Druckdaten, Werte, Aufträge und Wiederholschlüssel nach ihrer Aufbewahrung.</summary>
internal sealed class PrintingCleanupTask(Db db, ISettings settings, Clock clock) : IScheduledTask
{
    /// <summary>So lange gilt ein Wiederholschlüssel.</summary>
    public static readonly TimeSpan KeyAge = TimeSpan.FromHours(24);

    private const int Batch = 1000;

    public string Name => "printing.cleanup";

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public async Task RunAsync(CancellationToken ct)
    {
        var keep = await settings.GetAsync<PrintRetentionSettings>(ct);
        await RepeatAsync("DELETE FROM print_job_keys WHERE job_id IN (SELECT job_id FROM print_job_keys WHERE created_at < @before LIMIT @Batch) AND created_at < @before", KeyAge, ct);
        // Offene und unklare Aufträge behalten alles: Sie werden noch gebraucht.
        await RepeatAsync(
            "UPDATE print_jobs SET data_sha256 = NULL WHERE id IN (SELECT id FROM print_jobs WHERE data_sha256 IS NOT NULL AND is_open = 0 AND state <> 'unclear' AND created_at < @before LIMIT @Batch)",
            TimeSpan.FromDays(keep.DataDays), ct);
        await RepeatAsync(
            """
            DELETE FROM print_job_inputs WHERE job_id IN (
                SELECT i.job_id FROM print_job_inputs i JOIN print_jobs j ON j.id = i.job_id WHERE i.created_at < @before AND j.is_open = 0 AND j.state <> 'unclear' LIMIT @Batch)
            """, TimeSpan.FromDays(keep.ValueDays), ct);
        await RepeatAsync("DELETE FROM print_jobs WHERE id IN (SELECT id FROM print_jobs WHERE is_open = 0 AND state <> 'unclear' AND created_at < @before LIMIT @Batch)", TimeSpan.FromDays(keep.JobDays), ct);
    }

    /// <summary>Kleine Schritte: Zwischen ihnen kommen Annahme und Sender an die Datenbank.</summary>
    private async Task RepeatAsync(string sql, TimeSpan age, CancellationToken ct)
    {
        var before = clock.UnixMs - (long)age.TotalMilliseconds;
        while (await db.WriteAsync(tx => tx.ExecuteAsync(sql, new { before, Batch }), ct) >= Batch)
        {
        }
    }
}

/// <summary>Hinweis auf unklare Aufträge: Sie warten auf einen Menschen.</summary>
internal sealed class PrintingNotices(Db db) : INoticeSource
{
    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        var (condition, args) = PrintQueueService.Visible(context.Access);
        var found = await db.ReadAsync(r => r.FirstAsync<Row>($"SELECT COUNT(*) AS jobs, MIN(j.changed_at) AS since FROM print_jobs j WHERE j.state = 'unclear' AND ({condition})", args), ct);
        if (found is not { Jobs: > 0 }) return [];
        return
        [
            new Notice($"printing.unclear:{found.Since}", NoticeSeverity.Warning, "printing.notice.unclear")
            {
                Args = new Dictionary<string, object?> { ["count"] = found.Jobs },
                Link = "#/auftraege?state=unclear",
                Since = found.Since is { } since ? DateTimeOffset.FromUnixTimeMilliseconds(since) : null,
            },
        ];
    }

    private sealed class Row
    {
        public long Jobs { get; set; }
        public long? Since { get; set; }
    }
}

/// <summary>Zählt, wie viele Aufträge auf diesem Knoten in welchen Zustand kamen.</summary>
internal sealed class PrintJobCounter : IPrintJobObserver
{
    private readonly long[] _entered = new long[Enum.GetValues<PrintJobState>().Length];
    private long _labels;

    /// <summary>Etiketten, die an Drucker gingen.</summary>
    public long Labels => Interlocked.Read(ref _labels);

    /// <summary>Wechsel in einen Zustand.</summary>
    public long Entered(PrintJobState state) => Interlocked.Read(ref _entered[(int)state]);

    public Task ChangedAsync(DbTx tx, PrintJobChange change)
    {
        if (change.From == change.Job.State) return Task.CompletedTask; // nur ein anderer Drucker
        var (state, labels) = (change.Job.State, change.Job.Labels);
        tx.AfterCommit(() =>
        {
            Interlocked.Increment(ref _entered[(int)state]);
            if (state == PrintJobState.Sent) Interlocked.Add(ref _labels, labels);
        });
        return Task.CompletedTask;
    }
}

/// <summary>Messwerte der Warteschlangen.</summary>
internal sealed class PrintingMetrics(Db db, QueueManager queues, PrintJobCounter counter) : IMetricSource
{
    public async Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        var open = await db.ReadAsync(r => r.QueryAsync<Row>("SELECT state, COUNT(*) AS jobs FROM print_jobs WHERE is_open = 1 GROUP BY state"), ct);
        foreach (var state in Enum.GetValues<PrintJobState>().Where(PrintJobStates.IsOpen))
        {
            var name = EnumText.Of(state);
            writer.Gauge("setzerei_print_jobs_open", "Print jobs in the queues by state.", open.FirstOrDefault(o => o.State == name)?.Jobs ?? 0, ("state", name));
        }
        foreach (var state in new[] { PrintJobState.Queued, PrintJobState.Sent, PrintJobState.Printed, PrintJobState.Unclear, PrintJobState.Failed, PrintJobState.Canceled })
        {
            writer.Counter("setzerei_print_jobs_total", "Print jobs that entered a state on this node.", counter.Entered(state), ("state", EnumText.Of(state)));
        }
        writer.Counter("setzerei_print_labels_total", "Labels transferred to printers by this node.", counter.Labels);
        writer.Gauge("setzerei_print_senders", "Printers this node is currently sending to.", queues.Active);
    }

    private sealed class Row
    {
        public string State { get; set; } = "";
        public long Jobs { get; set; }
    }
}
