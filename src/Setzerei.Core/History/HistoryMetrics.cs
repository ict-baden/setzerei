// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Operations;

namespace Setzerei.Core.History;

/// <summary>Messwerte zu Druck, Ereignissen und Versand.</summary>
internal sealed class HistoryMetrics(Db db, Clock clock) : IMetricSource
{
    public async Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        var row = await db.ReadAsync(r => r.FirstAsync<Row>(
            """
            SELECT (SELECT COUNT(*) FROM history_jobs WHERE state_group IN ('open', 'running') AND incomplete = 0 AND external_key IS NULL) AS waiting,
                (SELECT COALESCE(MIN(created_at), 0) FROM history_jobs WHERE state IN ('queued', 'waiting') AND incomplete = 0 AND external_key IS NULL) AS oldest,
                (SELECT COUNT(*) FROM history_events WHERE status = 'open') AS events,
                (SELECT COUNT(*) FROM mail_deliveries WHERE status = 'pending') AS mails,
                (SELECT COUNT(*) FROM webhook_deliveries WHERE status = 'pending') AS webhooks,
                (SELECT CAST(COALESCE(SUM(labels), 0) AS BIGINT) FROM report_daily) AS labels,
                (SELECT CAST(COALESCE(SUM(errors), 0) AS BIGINT) FROM report_daily) AS errors
            """), ct) ?? new Row();
        writer.Gauge("setzerei_print_jobs_open", "Print jobs that are waiting or being sent.", row.Waiting)
            .Gauge("setzerei_print_job_oldest_seconds", "Age of the oldest waiting print job.", row.Oldest == 0 ? 0 : Math.Max(0, (clock.UnixMs - row.Oldest) / 1000d))
            .Gauge("setzerei_events_open", "Warnings and errors nobody has dealt with.", row.Events)
            .Gauge("setzerei_mails_pending", "Mails waiting to be sent.", row.Mails)
            .Gauge("setzerei_webhooks_pending", "Webhook calls waiting to be sent.", row.Webhooks)
            .Gauge("setzerei_labels_printed", "Printed labels in the daily numbers.", row.Labels)
            .Gauge("setzerei_print_jobs_failed", "Failed print jobs in the daily numbers.", row.Errors);
    }

    private sealed class Row
    {
        public long Waiting { get; set; }
        public long Oldest { get; set; }
        public long Events { get; set; }
        public long Mails { get; set; }
        public long Webhooks { get; set; }
        public long Labels { get; set; }
        public long Errors { get; set; }
    }
}
