// SPDX-License-Identifier: MIT
using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;

namespace Setzerei.Core.Printing;

/// <summary>
/// Startet je Drucker mit Arbeit einen Sender. Meldungen wecken sofort; zusätzlich sieht ein Takt in der Datenbank nach, weil Meldungen
/// verloren gehen können und andere Knoten ausfallen. Hat ein Sender nichts mehr zu tun, gibt er das Alleinrecht zurück.
/// </summary>
internal sealed class QueueManager(Db db, ILeases leases, PrintSender sender, IEventHub events, Clock clock, QueueTimes times, ILogger<QueueManager> log) : BackgroundService
{
    private readonly Dictionary<string, Runner> _runners = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _scan = new(0, 1);
    private volatile bool _expedite;

    /// <summary>Drucker, für die dieser Knoten gerade einen Sender hat.</summary>
    public int Active
    {
        get
        {
            lock (_runners) return _runners.Count;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Task[] running;
        lock (_runners) running = [.. _runners.Values.Select(r => r.Task)];
        // Laufende Übertragungen gehen zu Ende; danach gibt jeder Sender sein Alleinrecht zurück.
        await Task.WhenAll(running).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var jobs = events.Listen("jobs", message =>
        {
            if (message.Data.TryGetProperty("printerId", out var id) && id.GetString() is { } printerId)
            {
                if (message.Data.TryGetProperty("state", out var state) && state.GetString() == "queued") Wake(printerId, stoppingToken);
            }
            else Rescan();
        });
        using var printers = events.Listen("printers", _ =>
        {
            _expedite = true;
            Rescan();
        });
        using var computers = events.Listen(Computers.ComputersModule.Topic, _ => Rescan());
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_expedite)
                {
                    _expedite = false;
                    await sender.ExpediteAsync(stoppingToken);
                }
                foreach (var printerId in await DueAsync(stoppingToken)) Wake(printerId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log.LogWarning("Warteschlangen konnten nicht gelesen werden: {Message}", ex.Message);
            }
            try
            {
                await _scan.WaitAsync(times.Poll, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Drucker, bei denen etwas zu tun ist – auch Aufträge, die ein ausgefallener Knoten zurückließ.</summary>
    private async Task<IReadOnlyList<string>> DueAsync(CancellationToken ct)
    {
        var now = clock.UnixMs;
        var (due, other) = await db.ReadAsync(async r => (await r.QueryAsync<string>(
            """
            SELECT DISTINCT printer_id FROM print_jobs
            WHERE is_open = 1 AND ((state IN ('queued', 'waiting') AND next_attempt_at <= @now) OR (state = 'held' AND hold_until <= @now))
            """, new { now }), await r.QueryAsync<string>(
            "SELECT DISTINCT printer_id FROM print_jobs WHERE is_open = 1 AND state = 'sending' UNION SELECT DISTINCT printer_id FROM print_jobs WHERE confirm_at <= @now", new { now })), ct);
        return [.. (await sender.SendableAsync(due, ct)).Union(other)];
    }

    private void Rescan()
    {
        try
        {
            _scan.Release();
        }
        catch (SemaphoreFullException)
        {
            // schon bestellt
        }
    }

    /// <summary>Weckt den Sender eines Druckers oder startet ihn.</summary>
    private void Wake(string printerId, CancellationToken stop)
    {
        if (stop.IsCancellationRequested) return;
        lock (_runners)
        {
            if (_runners.TryGetValue(printerId, out var running))
            {
                running.Wake();
                return;
            }
            var runner = new Runner();
            _runners[printerId] = runner;
            runner.Task = Task.Run(() => RunAsync(printerId, runner, stop), CancellationToken.None);
        }
    }

    private async Task RunAsync(string printerId, Runner runner, CancellationToken stop)
    {
        try
        {
            await WorkAsync(printerId, runner, stop);
        }
        catch (OperationCanceledException)
        {
            // Beenden oder Alleinrecht verloren
        }
        catch (LeaseLostException ex)
        {
            log.LogWarning("Sender für Drucker {Printer} hört auf: {Message}", printerId, ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (db.IsUnavailable(ex)) log.LogWarning("Sender für Drucker {Printer} pausiert, Datenbank nicht verfügbar: {Message}", printerId, ex.Message);
            else log.LogError(ex, "Sender für Drucker {Printer} ist gescheitert und beginnt von vorn.", printerId);
            runner.Clear(); // der Takt versucht es wieder, nicht sofort in einer Schleife
        }
        lock (_runners) _runners.Remove(printerId);
        // Kam zwischen dem letzten Blick und dem Ende noch etwas an, sonst bliebe es bis zum nächsten Takt liegen.
        if (runner.IsAwake) Wake(printerId, stop);
    }

    private async Task WorkAsync(string printerId, Runner runner, CancellationToken stop)
    {
        await using var lease = await AcquireAsync(printerId, runner, stop);
        if (lease is null) return;
        await sender.RecoverAsync(lease, printerId, stop);
        var asked = Stopwatch.GetTimestamp();
        while (!stop.IsCancellationRequested && !lease.Lost.IsCancellationRequested)
        {
            runner.Clear();
            var step = await sender.StepAsync(lease, printerId, stop);
            if (step.WakeOther is { } other) Wake(other, stop);
            // Auch ein Drucker mit Dauerlast soll gelegentlich gefragt werden, sonst bliebe alles bei „gesendet“.
            if (step.Worked && Stopwatch.GetElapsedTime(asked) < TimeSpan.FromSeconds(10)) continue;
            asked = Stopwatch.GetTimestamp();
            if (await sender.ConfirmAsync(lease, printerId, stop) || step.Worked) continue;
            await sender.RecoverAsync(lease, printerId, stop);
            if (!await runner.WaitAsync(times.Linger, stop)) return;
        }
    }

    /// <summary>
    /// Alleinrecht am Drucker, auf diesem Knoten geteilt mit der Zustandsabfrage. Auf einem anderen kann sie es gerade haben und braucht nur
    /// kurz; deshalb mehrere Versuche, danach übernimmt wieder der Takt.
    /// </summary>
    private async Task<ILease?> AcquireAsync(string printerId, Runner runner, CancellationToken stop)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (await leases.TryShareAsync(PrinterLease.NameOf(printerId), stop) is { } lease) return lease;
            if (Stopwatch.GetElapsedTime(started) > times.Poll)
            {
                runner.Clear();
                return null;
            }
            await Task.Delay(times.LeaseRetry, stop);
        }
    }

    /// <summary>Sender eines Druckers mit seinem Wecker.</summary>
    private sealed class Runner
    {
        private readonly SemaphoreSlim _signal = new(0, 1);

        public Task Task { get; set; } = Task.CompletedTask;

        public bool IsAwake => _signal.CurrentCount > 0;

        public void Wake()
        {
            if (_signal.CurrentCount == 0) _signal.Release(); // nur unter der Sperre der Liste aufgerufen
        }

        public void Clear() => _signal.Wait(0);

        public Task<bool> WaitAsync(TimeSpan time, CancellationToken ct) => _signal.WaitAsync(time, ct);
    }
}
