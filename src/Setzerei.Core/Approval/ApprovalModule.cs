// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Approval;

/// <summary>Modul <c>approval</c>: Freigabeabläufe, Aufgaben, Unterschriften und geplante Veröffentlichung.</summary>
public sealed class ApprovalModule : IModule
{
    /// <inheritdoc/>
    public string Name => "approval";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, SetzereiOptions options)
    {
        services.AddSingleton<WorkflowStore>();
        services.AddSingleton<ApprovalEngine>();
        services.AddSingleton<ApprovalAssigner>();
        services.AddSingleton<IApprovalGate, ApprovalGate>();
        services.AddSingleton<ApprovalNotifier>();
        services.AddSingleton<WorkflowService>();
        services.AddSingleton<FolderWorkflowService>();
        services.AddSingleton<ApprovedFiles>();
        services.AddSingleton<ApprovalService>();

        services.AddStartupStep<BuiltInWorkflowStep>();
        services.AddScheduledTask<ApprovalScheduleTask>();
        services.AddScheduledTask<ApprovalRepairTask>();
        services.AddRestoreCleanup<ApprovalRestoreCleanup>();
        services.AddNoticeSource<ApprovalNotices>();
        services.AddMetricSource<ApprovalMetrics>();
        services.AddEventTopic(ApprovalEngine.Topic);
        services.AddContentReference("approval_files", "content_sha256");

        services.AddSettings(new SettingsSection<ApprovalSettings>("approval.general", Permissions.ApprovalManage).Flag(s => s.Enabled).Flag(s => s.DraftPrints));
        services.AddSettings(new SettingsSection<OfflineSettings>("approval.offline", Permissions.ApprovalManage).Flag(s => s.Enabled).Integer(s => s.Days, 1, 30, "days"));
    }
}

/// <summary>
/// Führt vorgemerkte Wechsel aus, sobald sie fällig sind, und hält danach fest, welche Dateien zu Fassungen gehören, die ohne eine Entscheidung
/// als freigegeben gelten, etwa weil ihr Ordner einen Ablauf bekommen hat.
/// </summary>
internal sealed class ApprovalScheduleTask(ApprovalService approvals, ApprovedFiles files) : IScheduledTask
{
    public string Name => "approval.schedules";

    public TimeSpan Interval => TimeSpan.FromMinutes(1);

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await approvals.RunDueAsync(ct);
        }
        finally
        {
            await files.FillAsync(ct);
        }
    }
}

/// <summary>
/// Nach dem Zurückspielen einer Sicherung: Was in der Zwischenzeit zur Veröffentlichung anstand, wurde damals vielleicht gestrichen oder
/// längst wieder zurückgenommen. Es wird deshalb nicht nachgeholt. Fällige Rücknahmen gelten weiter; sie machen nichts druckbar.
/// </summary>
internal sealed class ApprovalRestoreCleanup(WorkflowStore store, ApprovalEngine engine, Clock clock) : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        var plan = await store.PlanAsync(tx);
        foreach (var group in (await tx.QueryAsync<ScheduleRow>("SELECT * FROM approval_schedules WHERE due_at <= @now ORDER BY due_at", new { now = clock.UnixMs })).GroupBy(s => s.RevisionId))
        {
            var workflow = plan.Find((await ApprovalEngine.StateAsync(tx, group.Key))?.WorkflowId);
            if (!group.Any(s => workflow?.Step(workflow.Transitions.FirstOrDefault(t => t.Id == s.TransitionId)?.To ?? "")?.Status == ApprovalStatus.Published)) continue;
            // Mit der Veröffentlichung entfällt auch, was auf sie folgen sollte.
            await engine.CancelAsync(tx, Actor.System(), workflow, await ApprovalEngine.RevisionAsync(tx, group.Key), await ApprovalEngine.SchedulesAsync(tx, group.Key));
        }
    }
}

/// <summary>Weist darauf hin, wenn einen Übergang niemand mehr auslösen kann, weil seine Rollen gelöscht oder stillgelegt sind.</summary>
internal sealed class ApprovalNotices(Db db, WorkflowStore store) : INoticeSource
{
    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        if (!context.Access.Has(Permissions.ApprovalManage)) return [];
        var stuck = await db.ReadAsync(async r =>
        {
            var plan = await store.PlanAsync(r);
            var used = plan.Places.Values.OfType<string>().Distinct().Select(plan.Find).OfType<Workflow>().ToList();
            if (used.Count == 0) return used;
            var roles = (await r.QueryAsync<string>("SELECT id FROM security_roles WHERE status = 'active'")).ToHashSet(StringComparer.Ordinal);
            return [.. used.Where(w => w.Transitions.Any(t => !t.RoleIds.Any(roles.Contains)))];
        }, ct);
        return [.. stuck.Select(w => new Notice($"approval.roles.{w.Id}", NoticeSeverity.Warning, "approval.notice.roles")
        {
            Args = new Dictionary<string, object?> { ["name"] = ApprovalGate.NameText(w.Name, w.NameKey) }, Link = $"#/freigabe/ablaeufe/{w.Id}",
        })];
    }
}

/// <summary>Messwerte der Freigabe.</summary>
internal sealed class ApprovalMetrics(Db db, WorkflowStore store, Clock clock) : IMetricSource
{
    public async Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        var row = await db.ReadAsync(async r =>
        {
            var plan = await store.PlanAsync(r);
            var steps = JsonList.Of(plan.Workflows.Values.SelectMany(w => w.Steps.Where(w.Waits)).Select(s => s.Id));
            return await r.FirstAsync<Row>(
                """
                SELECT (SELECT COUNT(*) FROM approval_states WHERE step_id {IN steps}) AS open, (SELECT COALESCE(MIN(since), 0) FROM approval_states WHERE step_id {IN steps}) AS oldest,
                    (SELECT COUNT(*) FROM approval_schedules) AS scheduled, (SELECT COUNT(*) FROM approval_schedules WHERE due_at < @late) AS overdue
                """, new { steps, late = clock.UnixMs - 300_000 });
        }, ct) ?? new Row();
        writer.Gauge("setzerei_approvals_open", "Revisions waiting for a decision.", row.Open)
            .Gauge("setzerei_approval_oldest_seconds", "Time the oldest revision has been waiting in its step.", row.Oldest == 0 ? 0 : Math.Max(0, (clock.UnixMs - row.Oldest) / 1000d))
            .Gauge("setzerei_approvals_scheduled", "Planned releases and withdrawals.", row.Scheduled)
            .Gauge("setzerei_approvals_overdue", "Planned changes more than five minutes late.", row.Overdue);
    }

    private sealed class Row
    {
        public long Open { get; set; }
        public long Oldest { get; set; }
        public long Scheduled { get; set; }
        public long Overdue { get; set; }
    }
}
