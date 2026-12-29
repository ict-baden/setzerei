// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Printers;

/// <summary>Fragt Drucker im eigenen Takt ab, viele nebeneinander, jeden zu seiner Zeit. Ein langsames Gerät hält die anderen nicht auf.</summary>
internal sealed class PrinterMonitor(PrinterStatusService status, ISettings settings, Db db, ILogger<PrinterMonitor> log) : BackgroundService
{
    private const int Parallel = 16;
    private static readonly TimeSpan Beat = TimeSpan.FromSeconds(1);

    /// <summary>Hat ein anderer Knoten das Alleinrecht, fragt er selbst ab; so lange lässt ihn dieser in Ruhe.</summary>
    private static readonly TimeSpan OtherNode = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _notBefore = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Beat);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    if ((await settings.GetAsync<PrinterMonitoringSettings>(stoppingToken)).Enabled) await StartDueAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (db.IsUnavailable(ex)) log.LogWarning("Drucker konnten nicht abgefragt werden: {Message}", ex.Message);
                    else log.LogError(ex, "Drucker konnten nicht abgefragt werden.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Server wird beendet
        }
        await Task.WhenAll(_running.Values);
    }

    private async Task StartDueAsync(CancellationToken ct)
    {
        var free = Parallel - _running.Count;
        if (free <= 0) return;
        var now = Environment.TickCount64;
        foreach (var (id, until) in _notBefore)
        {
            if (until <= now) _notBefore.TryRemove(id, out _);
        }
        // Mehr lesen als frei: Zurückgestellte und laufende stehen vorn in der Liste.
        var due = await status.DueAsync(free + _running.Count + _notBefore.Count, ct);
        foreach (var id in due.Where(id => !_running.ContainsKey(id) && !_notBefore.ContainsKey(id)).Take(free))
        {
            var started = new TaskCompletionSource();
            _running[id] = PollAsync(id, started.Task, ct);
            started.SetResult();
        }
    }

    private async Task PollAsync(string id, Task registered, CancellationToken ct)
    {
        await registered.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (!await status.PollAsync(id, ct)) _notBefore[id] = Environment.TickCount64 + (long)OtherNode.TotalMilliseconds;
        }
        catch (Exception ex) when (ex is LeaseLostException or OperationCanceledException)
        {
            // Beim Beenden oder an einen anderen Knoten verloren; dort geht es weiter.
        }
        catch (Exception ex)
        {
            _notBefore[id] = Environment.TickCount64 + 30_000;
            log.LogWarning(ex, "Zustand des Druckers {Id} konnte nicht abgefragt werden.", id);
        }
        finally
        {
            _running.TryRemove(id, out _);
        }
    }
}

/// <summary>Entfernt alte Zustandswechsel.</summary>
internal sealed class PrinterHistoryCleanup(Db db, ISettings settings, Clock clock) : IScheduledTask
{
    public string Name => "printers.history.cleanup";

    public TimeSpan Interval => TimeSpan.FromHours(12);

    public async Task RunAsync(CancellationToken ct)
    {
        var days = (await settings.GetAsync<PrinterMonitoringSettings>(ct)).HistoryDays;
        var before = clock.Now.AddDays(-days).ToUnixTimeMilliseconds();
        // In Stücken, damit der Schreiber zwischendurch frei wird.
        while (await db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM printer_status_changes WHERE id IN (SELECT id FROM printer_status_changes WHERE at < @before ORDER BY at LIMIT 2000)", new { before }), ct) > 0) ct.ThrowIfCancellationRequested();
    }
}

/// <summary>Messwerte: Drucker je Zustand.</summary>
internal sealed class PrinterMetrics(Db db, PrinterStatusService status) : IMetricSource
{
    public async Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        var limits = await status.LimitsAsync(ct);
        var counts = await db.ReadAsync(r => r.QueryAsync<Row>(
            $"SELECT {StatusLimits.HealthSql} AS health, COUNT(*) AS count FROM printers p LEFT JOIN printer_status s ON s.printer_id = p.id WHERE p.enabled = 1 GROUP BY 1",
            new { nextBefore = limits.NextBefore, checkedBefore = limits.CheckedBefore }), ct);
        foreach (var health in Enum.GetValues<PrinterHealth>())
        {
            var name = EnumText.Of(health);
            writer.Gauge("setzerei_printers", "Enabled printers by health.", counts.FirstOrDefault(c => c.Health == name)?.Count ?? 0, ("health", name));
        }
    }

    private sealed class Row
    {
        public string Health { get; set; } = "";
        public long Count { get; set; }
    }
}

/// <summary>Nach dem Zurückspielen gilt der Zustand von damals nicht mehr; alle Drucker werden neu abgefragt.</summary>
internal sealed class PrinterRestoreCleanup(Clock clock) : IRestoreCleanup
{
    public Task RunAsync(DbTx tx, CancellationToken ct) => tx.ExecuteAsync(
        "UPDATE printer_status SET health = 'unknown', reasons = '[]', detail = NULL, origin = NULL, since = NULL, checked_at = NULL, next_check_at = @now, failures = 0", new { now = clock.UnixMs });
}
