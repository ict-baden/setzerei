// SPDX-License-Identifier: MIT
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;

namespace Setzerei.Core.Automation;

/// <summary>Abstände der Automatik; Tests verkürzen sie.</summary>
internal sealed class EngineTimes
{
    /// <summary>So oft wird ohne Meldung nachgesehen.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Erste Pause nach einer Störung der Quelle; verdoppelt sich bis <see cref="MaxPause"/>.</summary>
    public TimeSpan FirstPause { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Längste Pause.</summary>
    public TimeSpan MaxPause { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>So lange darf ein Mailserver für eine Antwort brauchen.</summary>
    public TimeSpan Mail { get; init; } = TimeSpan.FromSeconds(20);
}

/// <summary>
/// Hält je Automatik genau einen Knoten am Werk. Drei Abläufe je Automatik: Eingaben abholen, eine nach der anderen verarbeiten, Fertiges abschließen
/// und melden. Angehaltene Automatiken holen nichts mehr ab, bringen aber zu Ende, was schon beim Drucker ist.
/// </summary>
internal sealed class AutomationEngine(
    Db db, ILeases leases, RunStore runs, ActiveStore active, Runner runner, Replier replier, SourceHost sources, RunSignals signals, IEventHub events, ISettings settings, EngineTimes times, ILogger<AutomationEngine> log) : BackgroundService
{
    private readonly Dictionary<string, Worker> _workers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _scan = new(0, 1);
    private Gate _gate = new(4);

    /// <summary>Name des Alleinrechts an einer Automatik.</summary>
    public static string LeaseOf(string automationId) => $"automation.source:{automationId}";

    /// <summary>Automatiken, die dieser Knoten gerade bearbeitet.</summary>
    public int Active
    {
        get
        {
            lock (_workers) return _workers.Values.Count(w => w.Holds);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Task[] running;
        lock (_workers) running = [.. _workers.Values.Select(w => w.Task)];
        await Task.WhenAll(running).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var listening = events.Listen(AutomationTopics.Automations, message =>
        {
            if (message.Data.TryGetProperty("run", out var run) && run.ValueKind == JsonValueKind.String) signals.Pulse(run.GetString()!);
            if (!message.Data.TryGetProperty("id", out var id) || id.GetString() is not { } automationId) return;
            Worker? worker;
            lock (_workers) worker = _workers.GetValueOrDefault(automationId);
            worker?.Wake();
            if (worker is null || message.Data.TryGetProperty("change", out _)) Rescan();
        });
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var limit = (await settings.GetAsync<AutomationRunSettings>(stoppingToken)).Parallel;
                if (limit != _gate.Size) _gate = new Gate(limit);
                await ScanAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log.LogWarning("Automatiken konnten nicht gelesen werden: {Message}", ex.Message);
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

    private async Task ScanAsync(CancellationToken stop)
    {
        var wanted = (await active.WithWorkAsync(stop)).ToDictionary(a => a.Id, StringComparer.Ordinal);
        lock (_workers)
        {
            foreach (var (id, worker) in _workers)
            {
                if (!wanted.TryGetValue(id, out var now)) worker.Stop();
                else if (!Same(worker.Automation, now)) worker.Stop(); // der nächste Durchgang beginnt mit dem neuen Stand
                else worker.Automation.Name = now.Name; // ein neuer Name ist kein neuer Stand
            }
            foreach (var automation in wanted.Values)
            {
                if (_workers.ContainsKey(automation.Id)) continue;
                var worker = new Worker(automation, stop);
                _workers[automation.Id] = worker;
                worker.Task = Task.Run(() => RunAsync(worker), CancellationToken.None);
            }
        }
    }

    private static bool Same(ActiveAutomation a, ActiveAutomation b) => a.Number == b.Number && a.Enabled == b.Enabled && a.Trial == b.Trial && a.Password == b.Password;

    private async Task RunAsync(Worker worker)
    {
        var automation = worker.Automation;
        try
        {
            await using var lease = await leases.TryAcquireAsync(LeaseOf(automation.Id), worker.Token);
            if (lease is null) return; // ein anderer Knoten ist am Werk
            worker.Holds = true;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(worker.Token, lease.Lost);
            var tasks = new List<Task> { FinishAsync(worker, lease, stop.Token), ProcessAsync(worker, lease, stop.Token) };
            if (automation.Enabled) tasks.Add(CollectAsync(worker, stop.Token));
            try
            {
                await Task.WhenAny(tasks);
            }
            finally
            {
                await stop.CancelAsync();
                await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            // angehalten, neuer Stand oder Alleinrecht verloren
        }
        catch (LeaseLostException ex)
        {
            log.LogWarning("Automatik {Automation} gibt ab: {Message}", automation.Name, ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (db.IsUnavailable(ex)) log.LogWarning("Automatik {Automation} pausiert, Datenbank nicht verfügbar: {Message}", automation.Name, ex.Message);
            else log.LogError(ex, "Automatik {Automation} ist gescheitert und beginnt von vorn.", automation.Name);
        }
        finally
        {
            lock (_workers) _workers.Remove(automation.Id);
            worker.Dispose();
        }
        if (worker.Restart) Rescan();
    }

    /// <summary>Holt Eingaben ab. Ist die Quelle nicht erreichbar, steht das an der Automatik, und sie versucht es weiter.</summary>
    private async Task CollectAsync(Worker worker, CancellationToken ct)
    {
        var automation = worker.Automation;
        var pause = times.FirstPause;
        var troubled = true; // ein Vermerk kann von einem früheren Lauf stammen
        while (true)
        {
            try
            {
                if (SourceReader.For(sources, automation) is not { } reader)
                {
                    if (!worker.Blocked) await active.RecoveredAsync(automation, ct);
                    await Task.Delay(Timeout.Infinite, ct);
                    return;
                }
                reader.Reached = async () =>
                {
                    pause = times.FirstPause;
                    if (!troubled || worker.Blocked) return;
                    await active.RecoveredAsync(automation, ct);
                    troubled = false;
                };
                reader.Trouble = async error =>
                {
                    pause = times.FirstPause;
                    if (worker.Blocked) return;
                    await active.ProblemAsync(automation, error, ct);
                    troubled = true;
                };
                await reader.RunAsync(ct);
                await Task.Delay(times.Poll, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException and not LeaseLostException && !db.IsUnavailable(ex))
            {
                var error = ex as ApiException;
                if (error is null)
                {
                    log.LogError(ex, "Quelle der Automatik {Automation} ist unerwartet gescheitert.", automation.Name);
                    error = AutomationErrors.Unexpected.Error();
                }
                troubled = true;
                await active.ProblemAsync(automation, error, ct);
                await Task.Delay(pause, ct);
                pause = pause * 2 < times.MaxPause ? pause * 2 : times.MaxPause;
            }
        }
    }

    /// <summary>Verarbeitet eine Eingabe nach der anderen. Wartet die vorderste auf einen neuen Versuch, warten alle dahinter: Die Reihenfolge gilt.</summary>
    private async Task ProcessAsync(Worker worker, ILease lease, CancellationToken ct)
    {
        var automation = worker.Automation;
        while (true)
        {
            worker.Work.Clear();
            var run = await runs.NextAsync(automation.Id, ct);
            // Angehalten: Nur was schon halb eingereicht ist, wird noch fertig.
            if (run is not null && !automation.Enabled && run.RunState != RunState.Running) run = null;
            var wait = run is null ? times.Poll : run.NextAttemptAt - runs.Now;
            if (run is null || wait > TimeSpan.Zero)
            {
                await worker.Work.WaitAsync(wait < times.Poll ? wait : times.Poll, ct);
                continue;
            }
            if (run.RunState != RunState.Running && !await active.IsCurrentAsync(automation, ct))
            {
                Rescan();
                await worker.Work.WaitAsync(times.Poll, ct);
                continue;
            }
            try
            {
                var gate = _gate;
                await gate.EnterAsync(ct);
                try
                {
                    await runner.ProcessAsync(lease, automation, run, ct);
                }
                finally
                {
                    gate.Leave();
                }
                worker.Done.Wake();
                if (!worker.Blocked) continue;
                worker.Blocked = false;
                await active.RecoveredAsync(automation, ct);
            }
            catch (ApiException ex) when (ex.Code == AutomationErrors.AccountUnavailable.Code)
            {
                worker.Blocked = true;
                await active.ProblemAsync(automation, ex, ct);
                await Task.Delay(times.FirstPause, ct);
            }
        }
    }

    /// <summary>Schließt ab, was der Drucker erledigt hat, und schickt die Rückmeldungen.</summary>
    private async Task FinishAsync(Worker worker, ILease lease, CancellationToken ct)
    {
        var automation = worker.Automation;
        var last = Environment.TickCount64;
        while (true)
        {
            worker.Done.Clear();
            var ready = await runs.ReadyAsync(automation.Id, ct);
            foreach (var run in ready) await runner.FinishPrintedAsync(lease, automation, run, ct);
            var replies = await runs.DueRepliesAsync(automation.Id, ct);
            foreach (var reply in replies) await replier.SendAsync(lease, automation, reply, ct);
            if (ready.Count > 0 || replies.Count > 0) continue;
            if (!automation.Enabled && !await runs.HasWorkAsync(automation.Id, ct)) return;
            if (!await worker.Done.WaitAsync(times.Poll, ct) && Environment.TickCount64 - last > 30_000)
            {
                last = Environment.TickCount64;
                await runs.ReconcileAsync(automation.Id, ct);
            }
        }
    }

    /// <summary>Begrenzt gleichzeitige Verarbeitung über alle Automatiken dieses Knotens.</summary>
    private sealed class Gate(int size)
    {
        private readonly SemaphoreSlim _free = new(size);

        public int Size => size;

        public Task EnterAsync(CancellationToken ct) => _free.WaitAsync(ct);

        public void Leave() => _free.Release();
    }

    /// <summary>Wecker eines Ablaufs.</summary>
    private sealed class Signal
    {
        private readonly SemaphoreSlim _signal = new(0, 1);

        public void Wake()
        {
            try
            {
                _signal.Release();
            }
            catch (SemaphoreFullException)
            {
                // schon wach
            }
        }

        public void Clear() => _signal.Wait(0);

        public Task<bool> WaitAsync(TimeSpan time, CancellationToken ct) => _signal.WaitAsync(time, ct);
    }

    /// <summary>Eine Automatik auf diesem Knoten.</summary>
    private sealed class Worker(ActiveAutomation automation, CancellationToken stop) : IDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(stop);

        public ActiveAutomation Automation => automation;
        public CancellationToken Token => _stop.Token;
        public Task Task { get; set; } = Task.CompletedTask;
        public Signal Work { get; } = new();
        public Signal Done { get; } = new();

        /// <summary>Dieser Knoten hat das Alleinrecht.</summary>
        public volatile bool Holds;

        /// <summary>Das Konto fehlt; die Quelle darf den Vermerk nicht löschen, nur weil sie selbst erreichbar ist.</summary>
        public volatile bool Blocked;

        /// <summary>Angehalten, damit ein neuer Stand gilt.</summary>
        public volatile bool Restart;

        public void Wake()
        {
            Work.Wake();
            Done.Wake();
        }

        public void Stop()
        {
            Restart = true;
            _stop.Cancel();
        }

        public void Dispose() => _stop.Dispose();
    }
}

/// <summary>
/// Überträgt den Zustand eines Druckauftrags in seine Ausführung. Läuft in der Transaktion des Wechsels, damit nichts verloren geht, auch wenn der
/// Drucker an einem anderen Knoten hängt als die Automatik.
/// </summary>
internal sealed class AutomationPrintObserver(IEventHub events) : IPrintJobObserver
{
    public async Task ChangedAsync(DbTx tx, PrintJobChange change)
    {
        // Bei der Annahme gibt es noch keine Zeile; sie entsteht gleich danach und liest den Zustand selbst.
        if (change.Job.Source != PrintSource.Automation || change.From is null || change.Job.Origin is not { Kind: "trigger" }) return;
        var state = EnumText.Of(change.Job.State);
        var run = await tx.FirstAsync<string>("UPDATE automation_run_jobs SET state = @state, printer_id = @printer, printer_name = @name, error = @error WHERE job_id = @Id RETURNING run_id",
            new { state, printer = change.Job.Printer.Id, name = change.Job.Printer.Name, error = change.Job.Error is null ? null : SetzereiJson.Write(new RunError { Error = change.Job.Error }), change.Job.Id });
        if (run is null) return;
        if (change.From == PrintJobState.Unclear)
        {
            // Jemand hat nachgesehen: Damit ist auch das Ergebnis der Ausführung nicht mehr offen.
            await tx.ExecuteAsync(
                """
                UPDATE automation_runs SET
                    state = CASE WHEN EXISTS (SELECT 1 FROM automation_run_jobs WHERE run_id = @run AND state IN ('failed', 'canceled')) THEN 'failed' ELSE 'done' END,
                    printed = (SELECT COALESCE(SUM(labels), 0) FROM automation_run_jobs WHERE run_id = @run AND state IN ('sent', 'printed'))
                WHERE id = @run AND state = 'unclear' AND NOT EXISTS (SELECT 1 FROM automation_run_jobs WHERE run_id = @run AND (state = 'unclear' OR job_id IS NULL))
                """, new { run });
        }
        if (change.Job.State is PrintJobState.Sent or PrintJobState.Printed or PrintJobState.Unclear or PrintJobState.Failed or PrintJobState.Canceled)
        {
            events.PublishAfter(tx, AutomationTopics.Automations, new { id = change.Job.Origin.Id, run });
        }
    }
}
