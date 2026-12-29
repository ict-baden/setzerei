// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Exchange;

/// <summary>
/// Arbeitet offene Läufe des Abgleichs und Übernahmen ab und beginnt fällige. Je Quelle einer nach dem anderen, verschiedene nebeneinander.
/// Nach einem Neustart geht es dort weiter, wo der letzte Vermerk steht.
/// </summary>
internal sealed class ExchangeWorker(Db db, ILeases leases, SyncService sync, SourceService sources, SyncRunner runner, ImportRunner imports, ExchangeSignal signal, IEventHub events, ExchangeTimes times, Clock clock, ILogger<ExchangeWorker> log)
    : BackgroundService
{
    private const int MaxParallel = 3;

    private readonly Dictionary<string, Task> _working = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Task[] running;
        lock (_working) running = [.. _working.Values];
        await Task.WhenAll(running).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        // Auf mehreren Knoten kommt der Auftrag vielleicht woanders herein.
        using var a = events.Listen(ExchangeTopics.Sync, _ => signal.Wake());
        using var b = events.Listen(ExchangeTopics.Imports, _ => signal.Wake());
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ScanAsync(stoppingToken);
                await signal.WaitAsync(times.Poll, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log.LogWarning("Offene Läufe des Austauschs konnten nicht gelesen werden: {Message}", ex.Message);
                await Task.Delay(times.Poll, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task ScanAsync(CancellationToken stop)
    {
        await StartDueAsync(stop);
        var open = await db.ReadAsync(async r => (
            Runs: await r.QueryAsync<RunRow>("SELECT * FROM exchange_runs WHERE is_open = 1 AND state IN ('planning', 'running') ORDER BY created_at, id"),
            Imports: await r.QueryAsync<string>("SELECT id FROM exchange_imports WHERE is_open = 1 AND state IN ('checking', 'running') ORDER BY created_at, id")), stop);
        foreach (var run in open.Runs) Begin(SyncRunner.LeaseOf(run.SourceId), lease => SafeAsync(run.Id, lease, stop), stop);
        foreach (var id in open.Imports) Begin(ImportRunner.LeaseOf(id), lease => WithLossAsync(lease, stop, ct => imports.RunAsync(id, lease, ct)), stop);
    }

    /// <summary>Ein Fehler, der beim nächsten Durchgang wiederkäme: Der Lauf endet damit, statt für immer von vorn zu beginnen.</summary>
    internal static bool IsUnexpected(Exception ex, Db db, CancellationToken ct) =>
        ex is not (OperationCanceledException or LeaseLostException or OutOfMemoryException) && !ct.IsCancellationRequested && !db.IsUnavailable(ex);

    private async Task SafeAsync(string runId, ILease lease, CancellationToken stop)
    {
        try
        {
            await WithLossAsync(lease, stop, ct => runner.RunAsync(runId, lease, ct));
        }
        catch (ApiException ex)
        {
            await runner.FailAsync(runId, ex, lease, stop); // z. B. Schlüssel nicht mehr lesbar
        }
    }

    private static async Task WithLossAsync(ILease lease, CancellationToken stop, Func<CancellationToken, Task> work)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, lease.Lost);
        await work(linked.Token);
    }

    private void Begin(string name, Func<ILease, Task> work, CancellationToken stop)
    {
        lock (_working)
        {
            if (_working.Count >= MaxParallel || _working.ContainsKey(name)) return;
            _working[name] = Task.Run(async () =>
            {
                var worked = false;
                try
                {
                    await using var lease = await leases.TryAcquireAsync(name, stop);
                    if (lease is null) return; // ein anderer Knoten ist am Werk
                    await work(lease);
                    worked = true;
                }
                catch (OperationCanceledException)
                {
                    // angehalten oder Alleinrecht verloren; der nächste Durchgang macht weiter
                }
                catch (LeaseLostException ex)
                {
                    log.LogWarning("Austausch gibt ab: {Message}", ex.Message);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (db.IsUnavailable(ex)) log.LogWarning("Austausch pausiert, Datenbank nicht verfügbar: {Message}", ex.Message);
                    else log.LogError(ex, "Austausch {Name} ist gescheitert und beginnt beim nächsten Durchgang wieder.", name);
                }
                finally
                {
                    lock (_working) _working.Remove(name);
                }
                if (worked) signal.Wake(); // inzwischen kann ein weiterer Lauf bestellt oder ein Platz frei geworden sein
            }, CancellationToken.None);
        }
    }

    /// <summary>
    /// Beginnt fällige Läufe. Der nächste Termin zählt ab jetzt: Stand der Server still, wird einmal nachgeholt, nicht für jeden verpassten
    /// Termin. Läuft noch einer oder wartet eine Vorschau auf eine Entscheidung, die jemand gerade trifft, entfällt der Termin.
    /// </summary>
    private async Task StartDueAsync(CancellationToken ct)
    {
        var due = await db.ReadAsync(r => r.QueryAsync<string>("SELECT id FROM exchange_sources WHERE enabled = 1 AND next_run_at <= @now", new { now = clock.UnixMs }), ct);
        foreach (var id in due)
        {
            await db.WriteAsync(async tx =>
            {
                var source = await SourceRow.LoadAsync(tx, id);
                if (await tx.ExecuteAsync("UPDATE exchange_sources SET next_run_at = @next WHERE id = @id AND enabled = 1 AND next_run_at <= @now", new { id, now = clock.UnixMs, next = await sources.NextAsync(tx, source) }) == 0) return; // ein anderer Knoten war schneller
                var busy = await tx.FirstAsync<RunRow>("SELECT * FROM exchange_runs WHERE source_id = @id AND is_open = 1", new { id });
                if (busy is not null && (busy.RunState != SyncRunState.Ready || busy.CreatedAt > clock.Now.AddHours(-2))) return;
                await sync.BeginAsync(tx, source, SyncOccasion.Schedule, Actor.System());
            }, ct);
        }
    }
}
