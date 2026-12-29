// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.Computers;

/// <summary>Bemerkt, wenn ein Computer sich nicht mehr meldet: Seine Drucker werden gleich neu bewertet, und das Ereignisprotokoll bekommt einen Eintrag.</summary>
internal sealed class ComputerWatcher(Db db, IEventHub events, ISettings settings, Clock clock, IServiceProvider services, ILogger<ComputerWatcher> log) : BackgroundService
{
    private static readonly TimeSpan Beat = TimeSpan.FromSeconds(2);
    private readonly Lazy<IEventLog?> _log = new(services.GetService<IEventLog>);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Beat);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await CheckAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (db.IsUnavailable(ex)) log.LogWarning("Computer konnten nicht geprüft werden: {Message}", ex.Message);
                    else log.LogError(ex, "Computer konnten nicht geprüft werden.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Server wird beendet
        }
    }

    /// <summary>Setzt Computer auf getrennt, deren Frist abgelaufen ist, und meldet sie nach der eingestellten Zeit einmal.</summary>
    internal async Task CheckAsync(CancellationToken ct)
    {
        var due = await db.ReadAsync(r => r.QueryAsync<string>("SELECT id FROM computers WHERE online = 1 AND seen_until <= @now ORDER BY id", new { now = clock.UnixMs }), ct);
        foreach (var id in due)
        {
            await db.WriteAsync(async tx =>
            {
                // Auf mehreren Knoten gewinnt genau einer.
                var computer = await tx.FirstAsync<ComputerRow>("UPDATE computers SET online = 0, state_since = @now WHERE id = @id AND online = 1 AND seen_until <= @now RETURNING *", new { id, now = clock.UnixMs });
                if (computer is null) return;
                await ComputerStore.CheckPrintersAsync(tx, id, clock.UnixMs);
                events.PublishAfter(tx, ComputersModule.Topic, new { type = "computer", id, change = "offline" }, ComputerService.Scope(computer.GroupId));
                log.LogWarning("Computer {Computer} meldet sich nicht mehr.", computer.Name);
            }, ct);
        }
        // Ein ordentlich beendeter Agent (Neustart nach einem Update) ist sofort getrennt; gemeldet wird erst, wer so lange fehlt wie ein ausgefallener.
        var before = clock.UnixMs - (await settings.GetAsync<ComputerSettings>(ct)).OfflineSeconds * 1000L;
        var missing = await db.ReadAsync(r => r.QueryAsync<string>("SELECT id FROM computers WHERE online = 0 AND offline_reported = 0 AND blocked = 0 AND outdated = 0 AND key_hash IS NOT NULL AND seen_at <= @before AND expected_at <= @before ORDER BY id", new { before }), ct);
        foreach (var id in missing)
        {
            await db.WriteAsync(async tx =>
            {
                var computer = await tx.FirstAsync<ComputerRow>("UPDATE computers SET offline_reported = 1 WHERE id = @id AND online = 0 AND offline_reported = 0 AND seen_at <= @before AND expected_at <= @before RETURNING *", new { id, before });
                if (computer is null || _log.Value is not { } journal) return;
                await journal.AppendAsync(tx, new OperationalEvent("computers", "computer.offline", EventSeverity.Error)
                {
                    Computer = computer.Name, PrinterGroupId = computer.GroupId, ConditionKey = $"computer.offline:{id}",
                    Args = AgentService.Args(computer, ("printers", await tx.ScalarAsync<long>("SELECT COUNT(*) FROM printers WHERE computer_id = @id AND enabled = 1", new { id }))),
                });
            }, ct);
        }
    }
}

/// <summary>
/// Während der Server stand, konnte sich niemand melden. Verbundene Computer bekommen deshalb nach dem Start noch einmal ihre volle Frist:
/// Kein Fehlalarm, und begonnene Übertragungen gelten nicht vorschnell als verloren.
/// </summary>
internal sealed class ComputerStartGrace(Db db, ISettings settings, Clock clock) : IStartupStep
{
    public async Task RunAsync(CancellationToken ct)
    {
        var until = clock.UnixMs + Math.Max(60, (await settings.GetAsync<ComputerSettings>(ct)).OfflineSeconds) * 1000L;
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE computers SET seen_until = @until WHERE online = 1 AND seen_until < @until", new { until });
            await tx.ExecuteAsync("UPDATE computers SET expected_at = @now WHERE online = 0 AND offline_reported = 0", new { now = clock.UnixMs });
        }, ct);
    }
}

/// <summary>
/// Nach dem Zurückspielen einer Sicherung: Einmalcodes von damals gelten nicht mehr, laufende Übertragungen sind verloren. Die Schlüssel
/// bleiben, sonst müsste jemand an jeden Standort; wer seit der Sicherung gesperrt wurde, ist es danach allerdings nicht mehr. Wer nicht
/// wiederkommt, wird nach der eingestellten Zeit gemeldet, außer er fehlte schon damals und seine Meldung ist noch offen.
/// </summary>
internal sealed class ComputerRestoreCleanup(ComputerSignals signals, Clock clock) : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        await tx.ExecuteAsync("DELETE FROM computer_codes");
        foreach (var id in await tx.QueryAsync<string>("SELECT id FROM computers ORDER BY id")) await ComputerStore.EndOrdersAsync(tx, signals, id, clock.UnixMs);
        await tx.ExecuteAsync("UPDATE computers SET online = 0, seen_until = 0, expected_at = @now, boot_id = NULL, epoch = 0, poll_id = NULL, poll_number = 0, rival_id = NULL, rival_at = 0", new { now = clock.UnixMs });
    }
}

/// <summary>Räumt erledigte Aufträge an Agenten und abgelaufene Einmalcodes weg, auf Wunsch auch lange unbenutzte Computer.</summary>
internal sealed class ComputerCleanupTask(Db db, ComputerService computers, ISettings settings, Clock clock) : IScheduledTask
{
    private const int Batch = 1000;

    /// <summary>So lange bleiben Druckaufträge stehen: Eine verspätete Meldung des Agenten soll ihren Auftrag noch finden.</summary>
    private static readonly TimeSpan PrintAge = TimeSpan.FromDays(7);

    private static readonly TimeSpan CallAge = TimeSpan.FromMinutes(10);

    public string Name => "computers.cleanup";

    public TimeSpan Interval => TimeSpan.FromMinutes(10);

    public async Task RunAsync(CancellationToken ct)
    {
        await RepeatAsync("kind <> 'print' AND created_at < @before", CallAge, ct);
        await RepeatAsync("kind = 'print' AND finished_at IS NOT NULL AND created_at < @before AND NOT EXISTS (SELECT 1 FROM print_jobs j WHERE j.id = computer_orders.job_id AND j.state = 'sending')", PrintAge, ct);
        await db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM computer_codes WHERE expires_at <= @now", new { now = clock.UnixMs }), ct);
        if ((await settings.GetAsync<ComputerSettings>(ct)).UnusedDays is > 0 and var days) await computers.DeleteUnusedAsync(TimeSpan.FromDays(days), ct);
    }

    private async Task RepeatAsync(string condition, TimeSpan age, CancellationToken ct)
    {
        var before = clock.UnixMs - (long)age.TotalMilliseconds;
        while (await db.WriteAsync(tx => tx.ExecuteAsync($"DELETE FROM computer_orders WHERE id IN (SELECT id FROM computer_orders WHERE {condition} LIMIT @Batch)", new { before, Batch }), ct) >= Batch)
        {
        }
    }
}

/// <summary>Hinweis für Verwalter: Agenten, die für diesen Server zu alt sind, drucken nicht.</summary>
internal sealed class ComputerNotices(Db db) : INoticeSource
{
    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        if (!context.Access.Has(Permissions.PrintersComputers)) return [];
        var (condition, groups) = context.Access.PrinterGroups(PrinterRight.Manage).Sql("c.group_id", "groups");
        var old = await db.ReadAsync(r => r.QueryAsync<ComputerRow>($"SELECT c.* FROM computers c WHERE c.outdated = 1 AND c.blocked = 0 AND c.key_hash IS NOT NULL AND {condition} ORDER BY c.name_key", new { groups }), ct);
        if (old.Count == 0) return [];
        return
        [
            new Notice($"computers.outdated:{old.Count}", NoticeSeverity.Warning, "computers.notice.outdated")
            {
                Args = new Dictionary<string, object?> { ["count"] = old.Count, ["names"] = string.Join(", ", old.Take(5).Select(c => c.Name).Concat(old.Count > 5 ? ["…"] : [])) },
                Link = "#/computer?state=updateRequired",
            },
        ];
    }
}

/// <summary>Messwerte: Computer je Zustand, offene Aufträge an Agenten.</summary>
internal sealed class ComputerMetrics(Db db, Clock clock) : IMetricSource
{
    public async Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        var (states, open) = await db.ReadAsync(async r => (
            await r.QueryAsync<ComputerService.StateRow>($"SELECT {ComputerStore.StateSql} AS state, COUNT(*) AS count FROM computers c GROUP BY 1", new { now = clock.UnixMs }),
            await r.ScalarAsync<long>("SELECT COUNT(*) FROM computer_orders WHERE state IN ('offered', 'ready', 'released', 'handed')")), ct);
        foreach (var state in Enum.GetValues<ComputerState>())
        {
            writer.Gauge("setzerei_computers", "Computers with an agent by state.", states.FirstOrDefault(s => s.State == EnumText.Of(state))?.Count ?? 0, ("state", EnumText.Of(state)));
        }
        writer.Gauge("setzerei_computer_orders_open", "Orders currently open at agents.", open);
    }
}
