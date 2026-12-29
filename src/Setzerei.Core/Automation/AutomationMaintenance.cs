// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Core.Automation;

/// <summary>
/// Mit SQLite gibt es nur diesen einen Knoten. Alleinrechte eines abgestürzten Vorgängers dürfen den Neustart nicht um ihre Laufzeit aufhalten.
/// </summary>
internal sealed class ReleaseOldSources(Db db) : IStartupStep
{
    public async Task RunAsync(CancellationToken ct)
    {
        if (db.Kind != DatabaseKind.Sqlite) return;
        await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE leases SET expires_at = 0 WHERE name LIKE @prefix", new { prefix = AutomationEngine.LeaseOf("") + "%" }), ct);
    }
}

/// <summary>
/// Nach dem Zurückspielen einer Sicherung arbeitet keine Automatik von selbst weiter: Die Sicherung weiß nicht, was seither gedruckt wurde, und
/// die Merker der Datenbanken stehen auf dem alten Stand. Alle werden angehalten; ein Hinweis bittet darum, sie einzeln wieder zu starten.
/// </summary>
internal sealed class AutomationRestoreCleanup(Clock clock) : IRestoreCleanup
{
    internal const string RestoredAt = "automation.restoredAt";

    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        var stopped = await tx.ExecuteAsync("UPDATE automation_automations SET enabled = 0, problem = NULL, problem_at = NULL, problem_told = 0 WHERE enabled = 1");
        var error = SetzereiJson.Write(new RunError { Error = Printing.PrintingErrors.Restored.Error().ToInfo() });
        var now = clock.Now;
        await tx.ExecuteAsync(
            """
            UPDATE automation_runs SET state = CASE WHEN state = 'queued' THEN 'canceled' ELSE 'unclear' END, is_open = 0, finished_at = @now, error = @error WHERE is_open = 1
            """, new { now, error });
        await tx.ExecuteAsync("UPDATE automation_runs SET acknowledged = 1 WHERE acknowledged = 0");
        await tx.ExecuteAsync("UPDATE automation_replies SET state = 'failed', finished_at = @now, error = @error WHERE state = 'pending'", new { now, error });
        if (stopped > 0) await ServerValues.SetAsync(tx, RestoredAt, clock.UnixMs.ToString(CultureInfo.InvariantCulture), clock);
    }
}

/// <summary>Löscht Eingaben, Werte und Ausführungen nach ihrer Aufbewahrung.</summary>
internal sealed class AutomationCleanupTask(Db db, ISettings settings, Clock clock) : IScheduledTask
{
    private const int Batch = 1000;

    public string Name => "automation.cleanup";

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public async Task RunAsync(CancellationToken ct)
    {
        var keep = await settings.GetAsync<AutomationRunSettings>(ct);
        // Offenes und noch nicht quittiertes behält alles: Es wird gebraucht, um nichts zweimal zu drucken.
        await RepeatAsync(
            """
            UPDATE automation_runs SET input_sha256 = NULL, plan_sha256 = NULL, extra = NULL WHERE id IN (
                SELECT r.id FROM automation_runs r WHERE (r.input_sha256 IS NOT NULL OR r.plan_sha256 IS NOT NULL) AND r.is_open = 0 AND r.acknowledged = 1 AND r.received_at < @before
                    AND NOT EXISTS (SELECT 1 FROM automation_replies p WHERE p.run_id = r.id AND p.state = 'pending') LIMIT @Batch)
            """, keep.KeepInputDays, ct);
        await RepeatAsync(
            """
            DELETE FROM automation_runs WHERE id IN (
                SELECT r.id FROM automation_runs r WHERE r.is_open = 0 AND r.acknowledged = 1 AND r.received_at < @before
                    AND NOT EXISTS (SELECT 1 FROM automation_replies p WHERE p.run_id = r.id AND p.state = 'pending') LIMIT @Batch)
            """, keep.KeepDays, ct);
    }

    /// <summary>Kleine Schritte: Zwischen ihnen kommen Annahme und Druck an die Datenbank.</summary>
    private async Task RepeatAsync(string sql, int days, CancellationToken ct)
    {
        var before = clock.Now.AddDays(-days);
        while (await db.WriteAsync(tx => tx.ExecuteAsync(sql, new { before, Batch }), ct) >= Batch)
        {
        }
    }
}

/// <summary>Hinweise: Quelle nicht erreichbar, nach einer Wiederherstellung angehalten.</summary>
internal sealed class AutomationNotices(Db db) : INoticeSource
{
    private const string Page = "#/automatisierung";

    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        if (!context.Access.Has(Permissions.AutomationView)) return [];
        var (restored, stopped, troubled) = await db.ReadAsync(async r => (
            await ServerValues.GetAsync(r, AutomationRestoreCleanup.RestoredAt),
            await r.ScalarAsync<long>("SELECT COUNT(*) FROM automation_automations WHERE active IS NOT NULL AND enabled = 0"),
            await r.QueryAsync<Row>("SELECT id, name, problem_at FROM automation_automations WHERE enabled = 1 AND problem_told = 1 ORDER BY name_key LIMIT 20")), ct);
        var notices = new List<Notice>();
        if (restored is not null && stopped > 0 && context.Access.Has(Permissions.AutomationControl))
        {
            notices.Add(new Notice($"automation.restored.{restored}", NoticeSeverity.Warning, "automation.notice.restored") { Link = Page + "?state=stopped", Since = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(restored, CultureInfo.InvariantCulture)) });
        }
        if (troubled.Count > 0)
        {
            // Kommt eine weitere dazu, ist es ein neuer Hinweis, auch wenn der alte weggeklickt ist.
            var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', troubled.Select(t => $"{t.Id} {t.ProblemAt?.ToUnixTimeMilliseconds()}")))))[..12];
            notices.Add(new Notice($"automation.problem.{key}", NoticeSeverity.Critical, "automation.notice.problem")
            {
                Args = new Dictionary<string, object?> { ["names"] = string.Join(", ", troubled.Select(t => t.Name)) }, Link = troubled.Count == 1 ? $"{Page}/{troubled[0].Id}" : Page + "?state=problem", Since = troubled.Min(t => t.ProblemAt),
            });
        }
        return notices;
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTimeOffset? ProblemAt { get; set; }
    }
}

/// <summary>Messwerte der Automatiken.</summary>
internal sealed class AutomationMetrics(Db db, AutomationEngine engine) : IMetricSource
{
    public async Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        var (states, waiting, replies) = await db.ReadAsync(async r => (
            await r.QueryAsync<Row>(
                "SELECT s.state, COUNT(*) AS total FROM (SELECT CASE WHEN active IS NULL THEN 'draft' WHEN enabled = 0 THEN 'stopped' WHEN problem IS NOT NULL THEN 'problem' ELSE 'running' END AS state FROM automation_automations) s GROUP BY s.state"),
            await r.ScalarAsync<long>("SELECT COUNT(*) FROM automation_runs WHERE is_open = 1"),
            await r.ScalarAsync<long>("SELECT COUNT(*) FROM automation_replies WHERE state = 'pending'")), ct);
        foreach (var state in Enum.GetValues<AutomationState>())
        {
            var name = EnumText.Of(state);
            writer.Gauge("setzerei_automations", "Automations by state.", states.FirstOrDefault(s => s.State == name)?.Total ?? 0, ("state", name));
        }
        writer.Gauge("setzerei_automation_runs_open", "Automation inputs that are waiting or being printed.", waiting);
        writer.Gauge("setzerei_automation_replies_pending", "Replies of automations that are still to be delivered.", replies);
        writer.Gauge("setzerei_automation_sources", "Automations this node is working on.", engine.Active);
    }

    private sealed class Row
    {
        public string State { get; set; } = "";
        public long Total { get; set; }
    }
}
