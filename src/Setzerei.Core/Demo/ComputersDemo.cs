// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Plakette.Core.Model;
using Setzerei.Core.Computers;
using Setzerei.Core.Data;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Core.Demo;

/// <summary>Drei Standorte mit vier Computern: zwei verbunden und mit Druckern, einer ausgefallen, einer noch nicht verbunden.</summary>
public sealed class ComputersDemo : IDemoSeeder
{
    /// <inheritdoc/>
    public int Order => 320;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var printers = context.Get<PrinterService>();
        var group = (await context.Get<PrinterGroupService>().CreateAsync(context.System, new PrinterGroupInput { Name = "Außenstellen", Description = "Drucker, die über einen Computer vor Ort laufen" }, ct)).Id;
        var north = await SiteAsync("Außenlager Nordhafen", "Hafenring 14\nMusterhafen", "Jule Petersen, Durchwahl 41", "Kommissionierung für den Norden, Schichtbetrieb");
        var valley = await SiteAsync("Filiale Talstadt", "Am Markt 3\nTalstadt", "Emre Kaya, Durchwahl 12", null);
        var meadow = await SiteAsync("Werk Auenbach", "Industriestraße 80\nAuenbach", "Sofia Brandt, Durchwahl 77", "Geht im nächsten Quartal in Betrieb");

        var packing = context.AddPrinter("Packplatz");
        var ramp = context.AddPrinter("Rampe Nordhafen");
        var returns = context.AddPrinter("Retouren Nordhafen");
        var pack = await ConnectedAsync("Packplatz Nordhafen", north, "Steht am Packtisch 2, Drucker am USB-Anschluss", "PACK-NORD-01", "Microsoft Windows 11", new Dictionary<string, PrinterSimulator> { ["Etiketten Packtisch"] = packing, ["Retouren"] = returns },
            queue => new AgentQueue { Name = queue, IsDefault = queue == "Etiketten Packtisch", Driver = "Thermo 4 Etikettentreiber", DriverVersion = queue == "Retouren" ? "8.2.0" : "8.5.2", Port = "USB00" + (queue == "Retouren" ? 2 : 1), Model = "Thermo 4" });
        await PrinterAsync("Packtisch 2", "Außenlager Nordhafen, Packtisch 2", pack, PrinterConnection.System, "Etiketten Packtisch", "Thermo 4");
        await PrinterAsync("Rampe Nordhafen", "Außenlager Nordhafen, Tor 5", pack, PrinterConnection.Network, ramp.Address, "Industrie 6");

        var office = context.AddPrinter("Versand Talstadt");
        var shop = await ConnectedAsync("Versandbüro Talstadt", valley, null, "talstadt-print", "Ubuntu 24.04 LTS", new Dictionary<string, PrinterSimulator> { ["versand"] = office },
            queue => new AgentQueue { Name = queue, IsDefault = true, Port = "usb://Thermo/4", Model = "Thermo 4" });
        await PrinterAsync("Versand Talstadt", "Filiale Talstadt, Büro", shop, PrinterConnection.System, "versand", "Thermo 4");

        // Vor Stunden ausgefallen: Der Drucker daran ist nicht erreichbar, der Alarm steht in den Meldungen
        var (cold, _) = await EnrollAsync("Kühlhaus Nordhafen", north, "Tablet an der Schleuse", "KUEHL-NORD-01", "Microsoft Windows 11");
        await PrinterAsync("Kühlhaus Nordhafen", "Außenlager Nordhafen, Schleuse", cold, PrinterConnection.System, "Etiketten", "Tisch 2");
        await context.Get<Db>().WriteAsync(tx => tx.ExecuteAsync("UPDATE computers SET seen_at = @seen, state_since = @seen, enrolled_at = @enrolled WHERE id = @cold",
            new { cold, seen = context.Get<Clock>().UnixMs - 3 * 3_600_000L, enrolled = context.Get<Clock>().UnixMs - 40 * 86_400_000L }), ct);

        await context.Get<ComputerService>().CreateAsync(context.System, new ComputerInput { Name = "Linie Auenbach", Description = "Wird mit der neuen Linie geliefert", SiteId = meadow, GroupId = group }, ct);

        async Task<string> SiteAsync(string name, string address, string contact, string? description) =>
            (await context.Get<SiteService>().CreateAsync(context.System, new SiteInput { Name = name, Address = address, Contact = contact, Description = description }, ct)).Id;

        async Task<(string Id, string Key)> EnrollAsync(string name, string site, string? description, string machine, string system)
        {
            var computers = context.Get<ComputerService>();
            var computer = await computers.CreateAsync(context.System, new ComputerInput { Name = name, Description = description, SiteId = site, GroupId = group }, ct);
            var code = await computers.CreateCodeAsync(context.System, computer.Id, new ComputerCodeRequest(), ct);
            var enrolled = await context.Get<AgentService>().EnrollAsync(new AgentEnroll { Code = code.Code, Machine = machine, System = system, Version = ProductInfo.Version, ProtocolMin = AgentProtocol.Oldest, ProtocolMax = AgentProtocol.Version }, null, ct);
            return (computer.Id, enrolled.Key);
        }

        async Task<string> ConnectedAsync(string name, string site, string? description, string machine, string system, IReadOnlyDictionary<string, PrinterSimulator> queues, Func<string, AgentQueue> describe)
        {
            var (id, key) = await EnrollAsync(name, site, description, machine, system);
            var agent = context.Keep(new DemoAgent(context.Get<AgentService>(), context.Get<ILogger<DemoAgent>>(), key, machine, system, queues, [.. queues.Keys.Select(describe)]));
            await agent.StartAsync(ct);
            return id;
        }

        async Task PrinterAsync(string name, string location, string computer, PrinterConnection connection, string address, string model) => await printers.CreateAsync(context.System, new PrinterInput
        {
            Name = name, Location = location, GroupId = group, ComputerId = computer, Connection = connection, Address = address, Language = PrinterLanguage.Zpl, Dpi = 203, Model = model, Tags = new Optional<IReadOnlyList<string>>(["Außenstelle"], true),
        }, ct);
    }
}

/// <summary>
/// Spielt in der Demo den Agenten eines anderen Computers, im Prozess des Servers und nur mit simulierten Druckern: Eine Warteschlange steht
/// für einen Simulator. Er spricht dasselbe Protokoll wie der echte, merkt sich aber nichts über das Ende des Servers hinaus.
/// </summary>
internal sealed class DemoAgent(AgentService server, ILogger<DemoAgent> log, string key, string machine, string system, IReadOnlyDictionary<string, PrinterSimulator> queues, IReadOnlyList<AgentQueue> inventory) : IAsyncDisposable
{
    private const string Loopback = "127.0.0.1/32";

    private readonly string _boot = Guid.NewGuid().ToString("N");
    private readonly CancellationTokenSource _stop = new();
    private readonly NetworkPrintTransport _transport = new(new QueueTimes());
    private readonly PrinterProbe _probe = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Order> _orders = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _turn = new(1, 1);
    private Task _running = Task.CompletedTask;
    private long _polls;

    /// <summary>Verbindet sich und meldet die Warteschlangen, danach läuft er weiter.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        _running = Task.Run(RunAsync, CancellationToken.None);
        for (var attempt = 0; attempt < 50; attempt++)
        {
            try
            {
                await InventoryAsync(ct);
                return;
            }
            catch (ApiException)
            {
                await Task.Delay(100, ct); // noch nicht angemeldet
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _running.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private Task InventoryAsync(CancellationToken ct) => ReportAsync(new AgentReport { Inventory = new AgentInventory { Queues = inventory, Networks = [Loopback], Ports = [.. queues.Values.Select(q => q.Port).Append(9100).Distinct()] } }, ct);

    private Task ReportAsync(AgentReport report, CancellationToken ct) => server.ReportAsync(key, report with { Boot = _boot, Epoch = 1 }, IPv4, ct);

    private const string IPv4 = "127.0.0.1";

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                IReadOnlyList<AgentKnown> known;
                lock (_gate) known = [.. _orders.Select(o => new AgentKnown(o.Key, o.Value.State))];
                var work = await server.PollAsync(key, new AgentPoll { Boot = _boot, Epoch = 1, Number = ++_polls, ProtocolMin = AgentProtocol.Oldest, Protocol = AgentProtocol.Version, Version = ProductInfo.Version, Machine = machine, System = system, Orders = known }, IPv4, _stop.Token);
                if (work.WantInventory) await InventoryAsync(_stop.Token);
                foreach (var order in work.Orders) Handle(order);
                if (work.Orders.Count == 0) await Task.Delay(100, _stop.Token);
            }
            catch (Exception ex) when (ex is ApiException { Status: 401 or 403 } or ObjectDisposedException)
            {
                return; // gelöscht oder neu verbunden, oder der Server hört auf
            }
            catch (Exception ex) when (!_stop.IsCancellationRequested)
            {
                log.LogDebug("Agent der Demo: {Message}", ex.Message);
                await Task.Delay(1000, _stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void Handle(AgentOrder request)
    {
        lock (_gate)
        {
            var known = _orders.GetValueOrDefault(request.Id);
            if (request.Action == AgentActions.Send && known is { State: AgentStates.Ready })
            {
                known.State = AgentStates.Sending;
                known.Release.TrySetResult(true);
            }
            else if (request.Action == AgentActions.Drop && known is { State: AgentStates.Opening or AgentStates.Ready })
            {
                _orders.Remove(request.Id);
                known.Release.TrySetResult(false);
            }
            else if (known is null && request.Action is AgentActions.Open or AgentActions.Call)
            {
                var order = _orders[request.Id] = new Order();
                _ = Task.Run(() => ExecuteAsync(request, order));
            }
        }
    }

    private async Task ExecuteAsync(AgentOrder request, Order order)
    {
        AgentResult? result;
        try
        {
            result = request.Kind == AgentKinds.Print ? await PrintAsync(request, order) : await AnswerAsync(request);
        }
        catch (TransportException ex)
        {
            result = new AgentResult { State = AgentStates.Failed, Started = ex.Started, Error = ex.Error };
        }
        catch (Exception ex)
        {
            log.LogDebug("Agent der Demo, Auftrag {Order}: {Message}", request.Id, ex.Message);
            result = new AgentResult { State = AgentStates.Failed, Started = order.State == AgentStates.Sending, Error = PrintingErrors.SendFailed.Info() };
        }
        if (result is null) return; // zurückgezogen
        order.State = result.State;
        await QuietlyAsync(result with { Id = request.Id });
        lock (_gate) _orders.Remove(request.Id);
    }

    private async Task<AgentResult?> PrintAsync(AgentOrder request, Order order)
    {
        var target = Resolve(request.Target);
        await _turn.WaitAsync(_stop.Token);
        try
        {
            var data = await server.DataAsync(key, request.Id, IPv4, _stop.Token);
            await using var link = await _transport.OpenAsync(target, new TransportJob(request.Job!.Id, request.Job.Name, request.Job.User, target.Language), _stop.Token);
            lock (_gate)
            {
                if (!_orders.ContainsKey(request.Id)) return null;
                order.State = AgentStates.Ready;
            }
            await QuietlyAsync(new AgentResult { Id = request.Id, State = AgentStates.Ready });
            if (!await order.Release.Task.WaitAsync(AgentProtocol.ReadyTime, _stop.Token)) return null;
            await link.SendAsync(data, _stop.Token);
            return new AgentResult { State = AgentStates.Done, Started = true };
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task<AgentResult> AnswerAsync(AgentOrder request)
    {
        var done = new AgentResult { State = AgentStates.Done };
        switch (request.Kind)
        {
            case AgentKinds.Discover when request.Search is { } search && Networks.TryParse(search.Network, out var network) && NetworkSearch.IsWithin(network, [Loopback]):
                return done with { Found = [.. (await NetworkSearch.RunAsync(network, search.Ports, false, "", _stop.Token)).Select(AgentFound.Of)] };
            case AgentKinds.Probe:
                return done with { Probe = AgentProbe.Of(await _probe.RunAsync(Resolve(request.Target), TimeSpan.FromMilliseconds(Math.Clamp(request.TimeoutMs, 1000, 30_000)), _stop.Token)) };
            case AgentKinds.Ask:
                var status = await _transport.AskAsync(Resolve(request.Target), _stop.Token);
                return done with { Buffer = new AgentBuffer { Answered = status is { Answered: true }, Done = status is not null && PrintedQuery.IsDone(status), Partial = status is { PartialFormat: true } } };
            case AgentKinds.Discard:
                await _transport.DiscardAsync(Resolve(request.Target), _stop.Token);
                return done;
            default:
                throw new TransportException(PrintingErrors.AgentTooOld.Info(), started: false);
        }
    }

    /// <summary>Eine Warteschlange der Demo ist ein Simulator; andere Adressen gibt es nur auf dem eigenen Rechner.</summary>
    private PrinterTarget Resolve(AgentTarget? wanted)
    {
        var target = wanted?.ToTarget() ?? throw new TransportException(PrintingErrors.AgentTooOld.Info(), started: false);
        if (target.Connection == PrinterConnection.System)
        {
            return queues.TryGetValue(target.Address, out var printer) ? target with { Connection = PrinterConnection.Network, Address = printer.Address } : throw new TransportException(PrintingErrors.SystemQueue.Info(), started: false);
        }
        return target.Connection == PrinterConnection.Network && target.Address.StartsWith(IPv4 + ":", StringComparison.Ordinal) ? target : throw new TransportException(PrintingErrors.TargetNotAllowed.Info(("address", target.Address)), started: false);
    }

    private async Task QuietlyAsync(AgentResult result)
    {
        for (var attempt = 0; attempt < 5 && !_stop.IsCancellationRequested; attempt++)
        {
            try
            {
                await ReportAsync(new AgentReport { Results = [result with { At = DateTimeOffset.UtcNow }] }, _stop.Token);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogDebug("Meldung der Demo: {Message}", ex.Message);
                await Task.Delay(500, _stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private sealed class Order
    {
        public string State { get; set; } = AgentStates.Opening;
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
