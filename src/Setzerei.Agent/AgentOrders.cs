// SPDX-License-Identifier: MIT
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Plakette.Core.Model;
using Plakette.Core.Platform;
using Setzerei.Core;
using Setzerei.Core.Computers;
using Setzerei.Core.Data;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;

namespace Setzerei.Agent;

/// <summary>Fristen des Agenten.</summary>
internal sealed record AgentTimes
{
    /// <summary>So lange bleibt die Verbindung zum Drucker ohne Freigabe des Servers offen.</summary>
    public TimeSpan Ready { get; init; } = AgentProtocol.ReadyTime;

    /// <summary>Höchstdauer einer Übertragung an eine Warteschlange des Systems, die gar nicht mehr antwortet.</summary>
    public TimeSpan Send { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>So lange wartet ein Ende des Programms auf laufende Übertragungen.</summary>
    public TimeSpan Stop { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Erste Wartezeit nach einem Fehler; verdoppelt sich bis <see cref="MaxRetry"/>.</summary>
    public TimeSpan Retry { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Längste Wartezeit, wenn der Server nicht erreichbar ist.</summary>
    public TimeSpan MaxRetry { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Wartezeit, nachdem der Server abgelehnt hat (gesperrt, widerrufen, zu alt).</summary>
    public TimeSpan Refused { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>So oft werden die Warteschlangen verglichen.</summary>
    public TimeSpan Inventory { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>So oft wird nachgesehen, ob jemand die Dateien des Agenten geändert hat.</summary>
    public TimeSpan Watch { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>So oft erfährt der Server beim Holen großer Druckdaten, wie weit sie sind.</summary>
    public TimeSpan Progress { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>So lange wartet der Agent nach dem Start mit Meldungen darauf, dass der Server ihn annimmt.</summary>
    public TimeSpan Welcome { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Fristen der Übertragungswege, dieselben wie im Server.</summary>
    public QueueTimes Printing { get; init; } = new();
}

/// <summary>
/// Aufträge des Servers bei diesem Agenten. Ein Druckauftrag wird vorbereitet (Daten holen, mit dem Drucker verbinden), dann gemeldet und
/// erst auf Freigabe gesendet. Vor dem ersten Byte steht im <see cref="SendJournal"/>, dass er begonnen hat; wiederholt wird hier nie etwas.
/// </summary>
internal sealed class AgentOrders : IAsyncDisposable
{
    private readonly LocalPrinters _printers;
    private readonly SendJournal _journal;
    private readonly AgentTimes _times;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly PrinterProbe _probe;
    private readonly Dictionary<PrinterConnection, IPrintTransport> _transports;
    private readonly PrintDataCache _data;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Order> _orders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _turns = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _running = [];
    private readonly CancellationTokenSource _abort = new();
    private bool _stopping;

    public AgentOrders(LocalPrinters printers, SendJournal journal, IReadOnlyList<AgentResult> pending, AgentTimes times, TimeProvider time, ILogger log, Func<IPrinterProvider>? provider = null)
    {
        (_printers, _journal, _times, _time, _log) = (printers, journal, times, time, log);
        _probe = new PrinterProbe(provider);
        _data = new PrintDataCache(time);
        IPrintTransport[] transports = [new NetworkPrintTransport(times.Printing), new TlsPrintTransport(times.Printing), new LprPrintTransport(times.Printing), new SystemPrintTransport(provider, whole: !OperatingSystem.IsWindows())];
        _transports = transports.ToDictionary(t => t.Connection);
        foreach (var result in pending) _orders[result.Id] = new Order(result.Id, print: true) { State = result.State, Result = result, Unreported = true };
    }

    /// <summary>Wird aufgerufen, sobald es etwas zu melden gibt.</summary>
    public Action Changed { get; set; } = () => { };

    /// <summary>Alles, was hier liegt und vom Server noch nicht bestätigt ist.</summary>
    public IReadOnlyList<AgentKnown> Known()
    {
        _data.Trim();
        lock (_gate) return [.. _orders.Values.Select(o => new AgentKnown(o.Id, o.State))];
    }

    /// <summary>Übernimmt eine Anweisung. Eine wiederholte ändert nichts.</summary>
    /// <param name="request">Anweisung.</param>
    /// <param name="data">Holt die Druckdaten eines Auftrags vom Server.</param>
    public void Handle(AgentOrder request, DataSource data)
    {
        lock (_gate)
        {
            var known = _orders.GetValueOrDefault(request.Id);
            switch (request.Action)
            {
                case AgentActions.Send when known?.State == AgentStates.Ready:
                    known.State = AgentStates.Sending;
                    known.Release.TrySetResult(true);
                    return;
                case AgentActions.Drop when known?.State is AgentStates.Opening or AgentStates.Ready:
                    _orders.Remove(known.Id);
                    known.State = AgentStates.Refused;
                    known.Release.TrySetResult(false);
                    _ = known.Cancel.CancelAsync(); // nicht hier drin: Was daran hängt, liefe sonst unter der Sperre
                    return;
                case AgentActions.Send or AgentActions.Drop:
                    return;
            }
            if (known is not null || request.Id.Length == 0 || _stopping) return;
            var order = _orders[request.Id] = new Order(request.Id, print: request.Kind == AgentKinds.Print);
            var task = Task.Run(() => RunAsync(order, request, data));
            _running.Add(task);
            task.ContinueWith(t => { lock (_gate) _running.Remove(t); }, TaskScheduler.Default);
        }
    }

    /// <summary>Stände und Ergebnisse, die der Server noch nicht hat.</summary>
    public IReadOnlyList<AgentResult> Unreported()
    {
        lock (_gate) return [.. _orders.Values.Where(o => o.Unreported).Select(o => o.Result is { } result && o.IsFinal ? result : new AgentResult { Id = o.Id, State = o.State, Loaded = o.Loaded })];
    }

    /// <summary>Der Server hat diese Stände übernommen; abgeschlossene Aufträge sind damit erledigt.</summary>
    public void Accepted(IEnumerable<AgentResult> reported)
    {
        foreach (var result in reported)
        {
            lock (_gate)
            {
                if (!_orders.TryGetValue(result.Id, out var order) || order.State != result.State) continue;
                order.Unreported = false;
                if (!order.IsFinal) continue;
                _orders.Remove(order.Id);
                if (!order.Print) continue;
            }
            Quietly(() => _journal.Accepted(result.Id));
        }
    }

    /// <summary>Gibt auf, was noch nicht gesendet wird, etwa weil der Computer neu angemeldet wurde.</summary>
    public void DropWaiting()
    {
        lock (_gate)
        {
            foreach (var order in _orders.Values.Where(o => o.State is AgentStates.Opening or AgentStates.Ready).ToList()) Handle(new AgentOrder { Id = order.Id, Action = AgentActions.Drop }, (_, _, _) => Task.CompletedTask);
        }
    }

    /// <summary>Nimmt nichts mehr an, gibt Wartendes auf und lässt Laufendes zu Ende gehen, höchstens bis zur Frist.</summary>
    public async Task StopAsync()
    {
        List<Task> running;
        lock (_gate)
        {
            _stopping = true;
            foreach (var order in _orders.Values.Where(o => o.State is AgentStates.Opening or AgentStates.Ready)) _ = order.Cancel.CancelAsync();
            running = [.. _running];
        }
        if (await Task.WhenAny(Task.WhenAll(running), Task.Delay(_times.Stop, CancellationToken.None)) is var first && first.IsCompletedSuccessfully && running.All(t => t.IsCompleted)) return;
        await _abort.CancelAsync();
        await Task.WhenAny(Task.WhenAll(running), Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None));
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _abort.Dispose();
    }

    // ---- Ausführen ----

    private async Task RunAsync(Order order, AgentOrder request, DataSource data)
    {
        try
        {
            if (request.Action == AgentActions.Open && request.Kind == AgentKinds.Print) await PrintAsync(order, request, data);
            else if (request.Action == AgentActions.Call) Finish(order, await AnswerAsync(order, request));
            else throw new TransportException(PrintingErrors.AgentTooOld.Info(), started: false);
        }
        catch (TransportException ex)
        {
            Finish(order, new AgentResult { State = AgentStates.Failed, Started = ex.Started, Error = ex.Error });
        }
        catch (OperationCanceledException)
        {
            Finish(order, new AgentResult { State = AgentStates.Refused, Error = PrintingErrors.ComputerNoAnswer.Info(("computer", Environment.MachineName)) });
        }
        catch (ConfigurationException ex)
        {
            _log.LogError("Auftrag abgelehnt, die Freigaben sind nicht lesbar: {Message}", ex.Message);
            Finish(order, new AgentResult { State = AgentStates.Refused, Error = PrintingErrors.TargetNotAllowed.Info(("address", request.Target?.Address ?? "")) });
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Auftrag {Order} ist gescheitert.", order.Id);
            Finish(order, new AgentResult { State = AgentStates.Failed, Error = PrintingErrors.SendFailed.Info() });
        }
    }

    private async Task PrintAsync(Order order, AgentOrder request, DataSource data)
    {
        var ct = order.Cancel.Token;
        var target = await _printers.CheckAsync(request.Target, ct);
        if (request.Job is not { } job || !EnumText.TryParse<PrinterLanguage>(job.Language, out var language)) throw new TransportException(PrintingErrors.AgentTooOld.Info(), started: false);
        using var turn = await TurnAsync(target.Key, ct);
        var bytes = await FetchAsync(order, job, data, ct);
        var link = await _transports[target.Connection].OpenAsync(target, new TransportJob(job.Id, job.Name, job.User, language), ct);
        try
        {
            if (!await ReleasedAsync(order)) return;
            _data.Forget(job.Sha256);
            await TransmitAsync(order, link, target, job, bytes);
        }
        finally
        {
            await CloseAsync(link);
        }
    }

    /// <summary>Meldet sich bereit und wartet auf die Freigabe. <c>false</c>, wenn der Auftrag zurückgezogen ist oder keine kam.</summary>
    private async Task<bool> ReleasedAsync(Order order)
    {
        lock (_gate)
        {
            if (order.State != AgentStates.Opening) return false; // zurückgezogen
            if (_stopping) throw new OperationCanceledException();
            order.State = AgentStates.Ready;
            order.Unreported = true;
        }
        Changed();
        await Task.WhenAny(order.Release.Task, Task.Delay(_times.Ready, _time, order.Cancel.Token));
        lock (_gate)
        {
            if (order.State == AgentStates.Sending) return true;
            if (order.State != AgentStates.Ready) return false;
            // Ab hier gilt keine Freigabe mehr, auch wenn sie noch unterwegs ist: Gesendet wird nichts, und genau das erfährt der Server.
            order.State = AgentStates.Opening;
        }
        throw new OperationCanceledException();
    }

    private async Task TransmitAsync(Order order, IPrintLink link, PrinterTarget target, AgentJob job, ReadOnlyMemory<byte> bytes)
    {
        try
        {
            _journal.Sending(order.Id, _time.GetUtcNow());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // Ohne den Vermerk könnte nach einem Neustart niemand sagen, ob gesendet wurde. Dann lieber gar nicht.
            _log.LogError("„{Job}“ wurde nicht gesendet, weil sich der Beginn nicht speichern ließ: {Message}", job.Name, ex.Message);
            throw new TransportException(PrintingErrors.SendFailed.Info(), started: false);
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_abort.Token);
        limit.CancelAfter(_times.Send);
        var watch = Stopwatch.StartNew();
        try
        {
            await link.SendAsync(bytes, limit.Token).WaitAsync(_times.Send + TimeSpan.FromSeconds(5), CancellationToken.None);
            _log.LogInformation("„{Job}“ an {Printer} übertragen ({Bytes} Bytes, {Milliseconds} ms).", job.Name, target.Address, bytes.Length, watch.ElapsedMilliseconds);
            Finish(order, new AgentResult { State = AgentStates.Done, Started = true });
        }
        catch (TransportException ex)
        {
            _log.LogWarning("„{Job}“ an {Printer}: {Error}{Unclear}", job.Name, target.Address, ex.Message, ex.Started ? "; ob gedruckt wurde, ist unklar" : "");
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning("„{Job}“ an {Printer} abgebrochen, ob gedruckt wurde, ist unklar: {Message}", job.Name, target.Address, ex.Message);
            throw new TransportException(PrintingErrors.Interrupted.Info(), started: true, ex);
        }
    }

    /// <summary>
    /// Holt die Druckdaten. Reißt die Leitung ab, geht es dort weiter, wo sie abriss; aufgegeben wird erst nach mehreren Versuchen ohne jeden
    /// Fortschritt. Was dann da ist, bleibt für das nächste Angebot desselben Auftrags liegen.
    /// </summary>
    private async Task<ReadOnlyMemory<byte>> FetchAsync(Order order, AgentJob job, DataSource source, CancellationToken ct)
    {
        const int Attempts = 5;
        var data = _data.Take(job.Sha256);
        var (watch, reported) = (Stopwatch.StartNew(), TimeSpan.Zero);
        data.Grown = () =>
        {
            order.Loaded = data.Length;
            if (watch.Elapsed - reported < _times.Progress) return;
            reported = watch.Elapsed;
            Progressed(order);
        };
        order.Loaded = data.Length;
        if (!data.IsComplete) Progressed(order);
        try
        {
            for (var futile = 0; ;)
            {
                var (before, error) = (data.Length, PrintingErrors.DataTransfer);
                try
                {
                    if (!data.IsComplete) await source(order.Id, data, ct);
                    if (data.Matches(job.Sha256))
                    {
                        if (watch.Elapsed > TimeSpan.FromSeconds(30)) _log.LogInformation("Druckdaten von „{Job}“ geholt ({Bytes} Bytes in {Seconds} s).", job.Name, data.Length, (int)watch.Elapsed.TotalSeconds);
                        return data.Bytes;
                    }
                    data.Clear();
                    futile++;
                    _log.LogWarning("Die Druckdaten von „{Job}“ sind beschädigt angekommen und werden noch einmal geholt.", job.Name);
                }
                catch (LinkException ex)
                {
                    futile = data.Length > before ? 1 : futile + 1;
                    if (ex.Status is null or >= System.Net.HttpStatusCode.InternalServerError) error = PrintingErrors.DataStalled;
                    else futile = Attempts; // abgelehnt, etwa weil der Auftrag inzwischen zurückgezogen ist
                    _log.LogWarning("Druckdaten von „{Job}“ unterbrochen nach {Bytes} von {Total} Bytes: {Message}{Next}", job.Name, data.Length, data.Total?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?", ex.Message,
                        futile < Attempts ? " Der Agent setzt dort fort." : "");
                }
                order.Loaded = data.Length;
                if (futile >= Attempts) throw new TransportException(error.Info(), started: false);
                await Task.Delay(_times.Retry * (1 << (futile - 1)), ct);
            }
        }
        finally
        {
            _data.Keep(job.Sha256, data);
        }
    }

    /// <summary>Meldet, wie weit die Druckdaten sind; solange sie wachsen, wartet der Server.</summary>
    private void Progressed(Order order)
    {
        lock (_gate)
        {
            if (order.State != AgentStates.Opening) return;
            order.Unreported = true;
        }
        Changed();
    }

    private async Task<AgentResult> AnswerAsync(Order order, AgentOrder request)
    {
        var timeout = TimeSpan.FromMilliseconds(Math.Clamp(request.TimeoutMs, 1000, 300_000));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(order.Cancel.Token);
        limit.CancelAfter(timeout + TimeSpan.FromSeconds(5));
        var done = new AgentResult { State = AgentStates.Done };
        if (request.Kind == AgentKinds.Discover)
        {
            var (network, ports) = _printers.CheckSearch(request.Search);
            var found = await NetworkSearch.RunAsync(network, ports, request.Search!.UseSnmp, request.Search.SnmpCommunity is { Length: > 0 } community ? community : "public", limit.Token);
            return done with { Found = [.. found.Select(AgentFound.Of).DistinctBy(f => f.Address).Take(500)] };
        }
        if (request.Kind is not (AgentKinds.Probe or AgentKinds.Certificate or AgentKinds.Ask or AgentKinds.Discard)) throw new TransportException(PrintingErrors.AgentTooOld.Info(), started: false);
        PrinterTarget target;
        try
        {
            target = await _printers.CheckAsync(request.Target, limit.Token);
        }
        catch (TransportException ex) when (request.Kind is AgentKinds.Probe or AgentKinds.Certificate && ReasonOf(ex) is { } reason)
        {
            return done with { Probe = AgentProbe.Of(reason) };
        }
        switch (request.Kind)
        {
            case AgentKinds.Probe:
                return done with { Probe = AgentProbe.Of(await _probe.RunAsync(target, timeout, limit.Token)) };
            case AgentKinds.Certificate:
                if (target.Connection != PrinterConnection.Tls) throw new TransportException(PrintingErrors.AgentTooOld.Info(), started: false);
                var (certificate, failure) = await _probe.CertificateAsync(target.Address, timeout, limit.Token);
                return done with { Probe = AgentProbe.Of(failure ?? new ProbeResult(PrinterHealth.Unknown, [PrinterReasons.Reachable]) { Certificate = certificate }) };
        }
        using var turn = await TurnAsync(target.Key, limit.Token); // nicht in einen laufenden Auftrag hinein
        var transport = _transports[target.Connection];
        if (request.Kind == AgentKinds.Discard)
        {
            if (transport.CanDiscard(target, target.Language)) await transport.DiscardAsync(target, limit.Token);
            return done;
        }
        var status = await transport.AskAsync(target, limit.Token);
        return done with { Buffer = new AgentBuffer { Answered = status is { Answered: true }, Done = status is not null && PrintedQuery.IsDone(status), Partial = status is { PartialFormat: true } } };
    }

    /// <summary>Was schon vor der Abfrage feststeht, ist eine Auskunft über den Drucker und kein Fehler des Agenten.</summary>
    private static ProbeResult? ReasonOf(TransportException ex) => ex.Error.Code == PrintingErrors.HostNotFound.Code ? new ProbeResult(PrinterHealth.Offline, [PrinterReasons.HostUnknown])
        : ex.Error.Code == PrintingErrors.SystemQueue.Code ? new ProbeResult(PrinterHealth.Error, [PrinterReasons.QueueMissing])
        : null;

    // ---- Kleines ----

    private void Finish(Order order, AgentResult result)
    {
        result = result with { Id = order.Id, At = _time.GetUtcNow() };
        lock (_gate)
        {
            if (_orders.GetValueOrDefault(order.Id) != order) return; // zurückgezogen, der Server weiß es schon
            var sent = order.State == AgentStates.Sending;
            if (!sent) result = result with { Loaded = order.Loaded };
            order.Result = result;
            order.State = result.State;
            order.Unreported = true;
            // Nur was begonnen hat, muss einen Neustart überdauern; alles andere darf der Server neu vergeben.
            if (sent && order.Print) Quietly(() => _journal.Finished(result));
        }
        Changed();
    }

    /// <summary>Aufträge an dasselbe Gerät laufen nacheinander.</summary>
    private async Task<IDisposable> TurnAsync(string key, CancellationToken ct)
    {
        SemaphoreSlim? turn;
        lock (_gate)
        {
            if (!_turns.TryGetValue(key, out turn)) _turns[key] = turn = new SemaphoreSlim(1, 1);
        }
        await turn.WaitAsync(ct);
        return new Turn(turn);
    }

    private async Task CloseAsync(IPrintLink link)
    {
        try
        {
            await link.DisposeAsync();
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            _log.LogDebug("Verbindung zum Drucker beim Schließen: {Message}", ex.Message);
        }
    }

    private void Quietly(Action write)
    {
        try
        {
            write();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            _log.LogError("Ein Ergebnis ließ sich nicht im Datenordner speichern: {Message}", ex.Message);
        }
    }

    private sealed class Order(string id, bool print)
    {
        public string Id { get; } = id;
        public bool Print { get; } = print;
        public string State { get; set; } = AgentStates.Opening;
        public AgentResult? Result { get; set; }
        public bool Unreported { get; set; }

        /// <summary>So viele Bytes der Druckdaten sind da; <c>null</c>, solange er sie noch nicht holt.</summary>
        public long? Loaded { get; set; }

        public bool IsFinal => State is AgentStates.Done or AgentStates.Failed or AgentStates.Refused;
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Cancel { get; } = new();
    }

    private sealed class Turn(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) semaphore.Release();
        }
    }
}
