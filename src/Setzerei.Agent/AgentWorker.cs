// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Plakette.Core.Platform;
using Setzerei.Core;
using Setzerei.Core.Computers;
using Setzerei.Core.Data;

namespace Setzerei.Agent;

/// <summary>
/// Hält die Verbindung zum Server: fragt nach Arbeit, meldet Ergebnisse und die Warteschlangen. Fällt die Verbindung aus, laufen begonnene
/// Übertragungen zu Ende und ihre Ergebnisse warten; neue beginnen ohne Freigabe des Servers nicht.
/// </summary>
internal sealed class AgentWorker(AgentFiles files, AgentTimes times, TimeProvider time, ILogger<AgentWorker> log, Func<IPrinterProvider>? provider = null, Func<HttpMessageHandler>? wire = null) : BackgroundService
{
    private readonly string _boot = Guid.NewGuid().ToString("N");
    private readonly LocalPrinters _printers = new(files, provider);
    private readonly SemaphoreSlim _reports = new(0);
    private readonly SemaphoreSlim _inventories = new(0);
    private string? _problem;
    private long _polls;

    /// <summary>Wie der Agent sich beim Server vorstellt.</summary>
    public static string SystemName => RuntimeInformation.OSDescription;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var (journal, pending) = SendJournal.Open(files.Folder, files.Connection()?.Computer ?? Environment.MachineName, time, _boot);
        using var opened = journal;
        await using var orders = new AgentOrders(_printers, journal, pending, times, time, log, provider ?? (() => AgentPlatform.Printers)) { Changed = () => _reports.Release() };
        log.LogInformation("Setzerei Agent {Version} läuft, Datenordner {Folder}.", AgentInfo.Version, files.Folder.Root);
        if (pending.Count > 0) log.LogInformation("{Count} Ergebnisse vom letzten Lauf werden nachgemeldet.", pending.Count);
        ServerLink? link = null;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var stamp = files.Stamp(AgentFiles.ConnectionFile);
                using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var watch = WatchAsync(stamp, session);
                try
                {
                    if (Connect() is { } connected)
                    {
                        link?.Dispose();
                        link = connected;
                        // Melden erst, wenn der Server diesen Lauf angenommen hat: Vorher weist er alles ab, falls noch ein anderer dran ist.
                        var welcome = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        await Task.WhenAll(PollAsync(link, orders, journal, welcome, session.Token), ReportAsync(link, orders, journal.Epoch, welcome.Task, session.Token), InventoryAsync(link, journal.Epoch, welcome.Task, session.Token));
                    }
                    else
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, session.Token);
                    }
                }
                catch (OperationCanceledException) when (session.IsCancellationRequested)
                {
                    // Ende des Programms oder neue Anmeldung
                }
                await session.CancelAsync();
                await watch;
                if (stoppingToken.IsCancellationRequested) break;
                log.LogInformation("Die Verbindungsdaten wurden geändert, der Agent verbindet sich neu.");
                orders.DropWaiting();
                _problem = null;
            }
            await orders.StopAsync();
            if (link is not null) await GoodbyeAsync(link, orders, journal.Epoch);
        }
        finally
        {
            link?.Dispose();
        }
    }

    private ServerLink? Connect()
    {
        try
        {
            if (files.Connection() is not { } connection)
            {
                log.LogWarning("Dieser Computer ist noch mit keiner Setzerei verbunden. Dort unter „Computer“ einen Code erzeugen und den angezeigten Befehl hier ausführen.");
                return null;
            }
            var link = new ServerLink(AgentConnection.Create(connection.Server, connection.Fingerprint, connection.AllowHttp, connection.Proxy), KeyProtection.Unprotect(connection.Key), wire?.Invoke());
            log.LogInformation("Verbindet sich als „{Computer}“ mit {Server}.", connection.Computer, connection.Server);
            return link;
        }
        catch (ConfigurationException ex)
        {
            log.LogError("{Message}", ex.Message);
            return null;
        }
    }

    /// <summary>Beendet die Sitzung, sobald jemand die Verbindungsdaten ändert.</summary>
    private async Task WatchAsync(string stamp, CancellationTokenSource session)
    {
        try
        {
            while (files.Stamp(AgentFiles.ConnectionFile) == stamp) await Task.Delay(times.Watch, session.Token);
            await session.CancelAsync();
        }
        catch (OperationCanceledException)
        {
            // Sitzung ist zu Ende
        }
    }

    private async Task PollAsync(ServerLink link, AgentOrders orders, SendJournal journal, TaskCompletionSource welcome, CancellationToken ct)
    {
        var wait = times.Retry;
        IReadOnlyList<string> before = [.. journal.Boots.Skip(1)];
        while (true)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                var work = await link.PollAsync(new AgentPoll
                {
                    Boot = _boot, Epoch = journal.Epoch, Before = before, Number = ++_polls, ProtocolMin = AgentProtocol.Oldest, Protocol = AgentProtocol.Version, Version = AgentInfo.Version, Machine = Environment.MachineName, System = SystemName, Orders = orders.Known(),
                }, ct);
                welcome.TrySetResult();
                Good(work.Name);
                wait = times.Retry;
                foreach (var order in work.Orders ?? []) orders.Handle(order, link.DataAsync);
                if (work.WantInventory) _inventories.Release();
                // Leere Antworten kommen sonst nach der Haltezeit; ein Server, der gleich antwortet, wird nicht bestürmt.
                if (work is not { Orders.Count: > 0 } && watch.Elapsed < times.Retry) await Task.Delay(times.Retry, ct);
            }
            catch (LinkException ex)
            {
                Bad(ex);
                await Task.Delay(ex.Refused ? times.Refused : wait * (0.75 + Random.Shared.NextDouble() / 2), ct);
                wait = wait * 2 < times.MaxRetry ? wait * 2 : times.MaxRetry;
            }
        }
    }

    private async Task ReportAsync(ServerLink link, AgentOrders orders, long epoch, Task welcome, CancellationToken ct)
    {
        await WelcomeAsync(welcome, ct);
        var wait = times.Retry;
        while (true)
        {
            while (_reports.Wait(0, CancellationToken.None))
            {
            }
            if (orders.Unreported() is { Count: > 0 } results)
            {
                try
                {
                    var receipt = await link.ReportAsync(new AgentReport { Boot = _boot, Epoch = epoch, Results = results }, null, ct);
                    var accepted = receipt.Accepted.ToHashSet(StringComparer.Ordinal);
                    orders.Accepted(results.Where(r => accepted.Contains(r.Id)));
                    wait = times.Retry;
                    if (accepted.Count > 0) continue;
                }
                catch (LinkException ex)
                {
                    log.LogDebug("Ergebnisse noch nicht gemeldet: {Message}", ex.Message);
                }
                await Task.Delay(wait, ct);
                wait = wait * 2 < times.MaxRetry ? wait * 2 : times.MaxRetry;
                continue;
            }
            await _reports.WaitAsync(ct);
        }
    }

    private async Task InventoryAsync(ServerLink link, long epoch, Task welcome, CancellationToken ct)
    {
        await WelcomeAsync(welcome, ct);
        string? sent = null;
        while (true)
        {
            var policy = files.Stamp(AgentFiles.PolicyFile);
            try
            {
                var inventory = await Task.Run(_printers.Inventory, ct);
                var text = SetzereiJson.Write(inventory);
                if (text != sent)
                {
                    await link.ReportAsync(new AgentReport { Boot = _boot, Epoch = epoch, Inventory = inventory }, null, ct);
                    sent = text;
                    log.LogInformation("Freigegeben sind {Count} Warteschlangen, Netze: {Networks}.", inventory.Queues.Count, inventory.Networks.Count == 0 ? "keine" : string.Join(", ", inventory.Networks));
                }
            }
            catch (LinkException ex)
            {
                log.LogDebug("Warteschlangen noch nicht gemeldet: {Message}", ex.Message);
            }
            catch (ConfigurationException ex)
            {
                log.LogError("Die Freigaben sind nicht lesbar, der Agent druckt nichts: {Message}", ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Die Warteschlangen dieses Computers lassen sich nicht lesen: {Message}", ex.Message);
            }
            var next = Stopwatch.StartNew();
            while (next.Elapsed < times.Inventory && files.Stamp(AgentFiles.PolicyFile) == policy)
            {
                if (!await _inventories.WaitAsync(times.Watch, ct)) continue;
                sent = null; // der Server fragt ausdrücklich
                break;
            }
        }
    }

    /// <summary>Meldet beim Beenden, was noch offen ist, damit der Server nicht erst auf das Schweigen wartet.</summary>
    private async Task GoodbyeAsync(ServerLink link, AgentOrders orders, long epoch)
    {
        try
        {
            var results = orders.Unreported();
            var receipt = await link.ReportAsync(new AgentReport { Boot = _boot, Epoch = epoch, Results = results, Stopping = true }, TimeSpan.FromSeconds(4), CancellationToken.None);
            var accepted = receipt.Accepted.ToHashSet(StringComparer.Ordinal);
            orders.Accepted(results.Where(r => accepted.Contains(r.Id)));
        }
        catch (LinkException ex)
        {
            log.LogDebug("Abmeldung nicht angekommen: {Message}", ex.Message);
        }
    }

    /// <summary>Ältere Server halten auch die erste Anfrage offen; darauf wartet niemand ganz.</summary>
    private async Task WelcomeAsync(Task welcome, CancellationToken ct)
    {
        await Task.WhenAny(welcome, Task.Delay(times.Welcome, ct));
        ct.ThrowIfCancellationRequested();
    }

    private void Good(string? name)
    {
        if (_problem == "") return;
        _problem = "";
        log.LogInformation("Verbunden{Name}.", name is null ? "" : $" als „{name}“");
    }

    /// <summary>Dieselbe Meldung nur einmal: Ein Ausfall über Nacht soll das Protokoll nicht füllen.</summary>
    private void Bad(LinkException ex)
    {
        if (_problem == ex.Message) return;
        _problem = ex.Message;
        log.LogWarning("{Message} Der Agent versucht es weiter.{Certificate}", ex.Message, ex.Certificate is null ? "" : $" Fingerabdruck des Zertifikats: {ex.Certificate}");
    }
}
