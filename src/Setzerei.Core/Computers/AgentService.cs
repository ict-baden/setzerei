// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Core.Computers;

/// <summary>
/// Gegenstelle der Agenten. Ein Agent weist sich mit seinem eigenen Schlüssel aus und bekommt nur, was seinem Computer gehört. Zum Senden
/// eines Druckauftrags kommt es in festen Schritten: anbieten, der Agent verbindet sich mit dem Drucker, der Sender setzt den Auftrag auf
/// <c>sending</c> und gibt ihn in derselben Transaktion frei, die Übergabe wird gespeichert, erst dann erfährt es der Agent. Nach der
/// Übergabe zählt nur noch, was er meldet.
/// Je Schlüssel arbeitet ein einziger Lauf eines Agenten. Ein anderer löst ihn nur ab, wenn er sich abgemeldet hat, lange schweigt oder auf
/// Rückfrage still bleibt; an der Zahl der Starts allein ist ein Neustart nicht von einer Kopie zu unterscheiden.
/// </summary>
internal sealed class AgentService(
    Db db, IContentStore content, PrintJobStore jobs, ComputerSignals signals, LoginThrottle throttle, ISettings settings, IAuditLog audit, IEventHub events, ComputerTimes times, Clock clock, IHostApplicationLifetime lifetime,
    ITexts texts, IServiceProvider services, ILogger<AgentService> log)
{
    private const int MaxOrders = 1000;
    private const int MaxQueues = 500;
    private const int MaxAnswer = 256 * 1024;
    private const int MaxErrorArgs = 2048;
    private const string KeyPrefix = SecretKeys.ComputerPrefix;

    /// <summary>So oft wird höchstens gemeldet, dass zwei Rechner denselben Schlüssel benutzen.</summary>
    private static readonly TimeSpan ConflictEvery = TimeSpan.FromHours(1);

    // Erst beim Gebrauch auflösen: Das Ereignisprotokoll gehört dem Modul history.
    private readonly Lazy<IEventLog?> _log = new(services.GetService<IEventLog>);

    /// <summary>Tauscht den Einmalcode gegen einen Schlüssel. Ein früherer Schlüssel des Computers gilt ab dann nicht mehr.</summary>
    public async Task<AgentEnrolled> EnrollAsync(AgentEnroll input, string? address, CancellationToken ct = default)
    {
        if (Common(input.ProtocolMin, input.ProtocolMax) is not { } protocol) throw Outdated();
        // Erst bremsen, dann nachsehen: Wer rät, erfährt auch einen Treffer nicht und beschäftigt die Datenbank nicht.
        var attempt = throttle.EnterComputerCode(address);
        var code = new string([.. (input.Code ?? "").Where(char.IsAsciiLetter).Select(char.ToUpperInvariant)]);
        if (code.Length > 64 || !await db.ReadAsync(async r => await r.ScalarAsync<long>("SELECT COUNT(*) FROM computer_codes WHERE code_hash = @hash AND expires_at > @now", new { hash = SecretKeys.Hash(code), now = clock.UnixMs }) > 0, ct))
            throw ComputerErrors.CodeUnknown.Error();
        var key = SecretKeys.New(KeyPrefix);
        var (machine, system, version) = (Clean(input.Machine, 200), Clean(input.System, 200), Clean(input.Version, 50));
        var computer = await db.WriteAsync(async tx =>
        {
            var now = clock.UnixMs;
            var id = await tx.FirstAsync<string>("DELETE FROM computer_codes WHERE code_hash = @hash AND expires_at > @now RETURNING computer_id", new { hash = SecretKeys.Hash(code), now });
            if (id is null || await ComputerStore.FindAsync(tx, id) is not { Blocked: false } found) return null;
            await ComputerStore.EndOrdersAsync(tx, signals, id, now);
            await tx.ExecuteAsync(
                """
                UPDATE computers SET key_hash = @hash, enrolled_at = @now, machine = @machine, system = @system, agent_version = @version, protocol = @protocol, address = @address, outdated = 0, boot_id = NULL, epoch = 0,
                    poll_id = NULL, poll_number = 0, rival_id = NULL, rival_at = 0, online = 0, seen_at = @now, seen_until = 0, conflict_at = NULL WHERE id = @id
                """, new { id, hash = SecretKeys.Hash(key), now, machine, system, version, protocol, address });
            await audit.AppendAsync(tx, Actor.Anonymous(address), new AuditEntry("printers", "computer.enrolled") { Target = ComputerService.TargetOf(found), Details = new { machine, system, version } });
            signals.WorkAfter(tx, id);
            Changed(tx, found, "enrolled");
            return found;
        }, ct);
        if (computer is null) throw ComputerErrors.CodeUnknown.Error(); // gerade abgelaufen oder von einem anderen benutzt
        attempt.Succeeded();
        log.LogInformation("Computer {Computer} ist verbunden ({Machine}, Agent {Version}).", computer.Name, machine, version);
        return new AgentEnrolled(computer.Id, computer.Name, key, protocol, await EnvironmentAsync(ct));
    }

    /// <summary>Hält die Anfrage offen, bis es Arbeit gibt oder die Zeit um ist.</summary>
    public async Task<AgentWork> PollAsync(string? key, AgentPoll input, string? address, CancellationToken ct = default)
    {
        var computer = await AuthenticateAsync(key, address, ct);
        var boot = BootOf(input.Boot);
        if (Common(input.ProtocolMin, input.Protocol) is not { } protocol)
        {
            await OutdatedAsync(computer, Clean(input.Version, 50), ct);
            throw Outdated();
        }
        var offline = TimeSpan.FromSeconds((await settings.GetAsync<ComputerSettings>(ct)).OfflineSeconds);
        var known = (input.Orders ?? []).Where(o => o is { Id: { Length: > 0 and <= 64 }, State: not null }).DistinctBy(o => o.Id).Take(MaxOrders).ToDictionary(o => o.Id, o => o.State, StringComparer.Ordinal);
        var poll = Ids.New();
        using var ticket = signals.Work(computer.Id);
        var until = clock.UnixMs + (long)times.Hold.TotalMilliseconds;
        Task<(Turn Turn, AgentWork? Work)> EnterAsync() => db.WriteAsync(async tx =>
        {
            var now = clock.UnixMs;
            // Sperren, dann entscheiden: Zwei Rechner mit demselben Schlüssel kommen nacheinander dran.
            var row = await tx.FirstAsync<ComputerRow>("UPDATE computers SET seen_at = seen_at WHERE id = @Id AND key_hash = @KeyHash AND blocked = 0 RETURNING *", new { computer.Id, computer.KeyHash });
            if (row is null) return (Turn.Refused, (AgentWork?)null);
            var turn = await TurnAsync(tx, row, boot, input, now);
            if (turn is not (Turn.Same or Turn.New)) return (turn, null);
            // Ein eigenes Lebenszeichen, während ein anderer übernehmen will: Dann ist der andere kein Neustart, sondern ein zweiter Rechner.
            var rival = turn == Turn.Same && row.RivalId is not null;
            if (rival && row.AliveAt < row.RivalAt) signals.WorkAfter(tx, row.Id);
            await tx.ExecuteAsync(
                """
                UPDATE computers SET boot_id = @boot, epoch = @Epoch, poll_id = @poll, poll_number = @Number, alive_at = @alive, rival_id = @rivalId, rival_at = @rivalAt, seen_at = @now, seen_until = @seenUntil, address = @address, agent_version = @version, machine = @machine, system = @system, protocol = @protocol,
                    outdated = 0, online = 1, offline_reported = 0, state_since = @since WHERE id = @Id
                """,
                new
                {
                    row.Id, boot, input.Epoch, poll, input.Number, alive = rival ? Math.Max(now, row.RivalAt) : now, rivalId = rival ? row.RivalId : null, rivalAt = rival ? row.RivalAt : 0, now, seenUntil = now + (long)(times.Hold + offline).TotalMilliseconds, address, version = Clean(input.Version, 50), machine = Clean(input.Machine, 200), system = Clean(input.System, 200),
                    protocol, since = row.Online && row.StateSince is { } since ? since.ToUnixTimeMilliseconds() : now,
                });
            if (!row.Online || row.Outdated) await BackAsync(tx, row, now);
            return (turn, await CollectAsync(tx, row, poll, known, first: true));
        }, ct);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        var (turn, work) = await EnterAsync();
        while (turn == Turn.Contested)
        {
            // Hört der Server auf, ist nichts entschieden; der Agent soll bald wieder fragen.
            if (lifetime.ApplicationStopping.IsCancellationRequested) throw CommonErrors.Unavailable.Error();
            await ticket.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(times.Poll.TotalMilliseconds, times.Challenge.TotalMilliseconds / 4)), ct);
            (turn, work) = await EnterAsync();
        }
        if (turn == Turn.Stale) return new AgentWork { Name = computer.Name };
        if (work is null)
        {
            await ConflictAsync(key, computer, address, ct);
            throw ComputerErrors.InUseElsewhere.Error();
        }
        if (turn == Turn.New) until = 0; // gleich antworten: Der Agent soll wissen, dass er dran ist, und meldet erst dann
        try
        {
            while (work is { Orders.Count: 0, WantInventory: false } && until - clock.UnixMs is > 0 and var left && !limit.IsCancellationRequested)
            {
                await ticket.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(left, times.Poll.TotalMilliseconds)), limit.Token);
                var state = await db.ReadAsync(r => LookAsync(r, computer.Id, known), limit.Token);
                if (state.Row is null || state.Row.KeyHash != computer.KeyHash) throw ComputerErrors.KeyInvalid.Error();
                if (state.Row.Blocked) throw ComputerErrors.Blocked.Error();
                if (state.Row.PollId != poll) return new AgentWork { Name = computer.Name }; // eine neuere Anfrage desselben Agenten hat übernommen
                if (state.Row.RivalId is not null && state.Row.AliveAt < state.Row.RivalAt) break; // Rückfrage: Lebt dieser Agent, fragt er gleich wieder
                if (state.HasWork) work = await db.WriteAsync(tx => CollectAsync(tx, state.Row, poll, known, first: false), limit.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Der Server hört auf; der Agent fragt gleich wieder.
        }
        finally
        {
            await SeenAsync(computer.Id, poll, offline);
        }
        return work;
    }

    /// <summary>Druckdaten eines Auftrags, den dieser Computer gerade vorbereitet.</summary>
    public async Task<byte[]> DataAsync(string? key, string orderId, string? address, CancellationToken ct = default)
    {
        var computer = await AuthenticateAsync(key, address, ct);
        var sha256 = await db.ReadAsync(r => r.FirstAsync<string>(
            "SELECT data_sha256 FROM computer_orders WHERE id = @orderId AND computer_id = @Id AND kind = 'print' AND state = 'offered'", new { orderId, computer.Id }), ct);
        return (sha256 is null ? null : await content.GetAsync(sha256, ct)) ?? throw CommonErrors.NotFound.Error();
    }

    /// <summary>Nimmt Ergebnisse und die Liste der Warteschlangen an. Wiederholte Meldungen ändern nichts mehr.</summary>
    public async Task<AgentReceipt> ReportAsync(string? key, AgentReport input, string? address, CancellationToken ct = default)
    {
        var computer = await AuthenticateAsync(key, address, ct);
        var boot = BootOf(input.Boot);
        var results = (input.Results ?? []).Where(r => r is { Id: { Length: > 0 and <= 64 }, State: not null }).Take(MaxOrders).ToList();
        if (computer.BootId != boot && !IsVacant(computer, clock.UnixMs))
        {
            // Ein anderer Lauf ist dran. Was diesem hier übergeben wurde, weiß trotzdem nur er; alles andere geht ihn nichts mehr oder noch nichts an.
            results = await OwnAsync(computer, boot, results, ct);
            if (results.Count == 0) throw ComputerErrors.InUseElsewhere.Error();
            input = input with { Inventory = null, Stopping = false };
        }
        else if (computer.RivalId is not null && computer.BootId == boot && computer.AliveAt < computer.RivalAt)
        {
            await db.WriteAsync(async tx =>
            {
                if (await tx.ExecuteAsync("UPDATE computers SET alive_at = rival_at WHERE id = @Id AND boot_id = @boot AND alive_at < rival_at", new { computer.Id, boot }) == 1) signals.WorkAfter(tx, computer.Id);
            }, ct);
        }
        var accepted = new List<string>();
        foreach (var part in results.Chunk(50)) // kurze Transaktionen
        {
            accepted.AddRange(await db.WriteAsync(async tx =>
            {
                var done = new List<string>();
                foreach (var result in part)
                {
                    if (await AcceptAsync(tx, computer, result)) done.Add(result.Id);
                }
                return done;
            }, ct));
        }
        if (input.Inventory is { } inventory) await db.WriteAsync(tx => InventoryAsync(tx, computer, inventory), ct);
        if (input.Stopping) await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE computers SET seen_until = @now, poll_id = NULL, poll_number = @farewell WHERE id = @Id AND boot_id = @boot", new { computer.Id, boot, now = clock.UnixMs, farewell = ComputerRow.Farewell }), ct);
        return new AgentReceipt(accepted);
    }

    /// <summary>Auskunft für den Befehl <c>status</c> am Computer. Ändert nichts, auch nicht das letzte Lebenszeichen.</summary>
    public async Task<AgentStatus> StatusAsync(string? key, string? boot, int min, int max, string? address, CancellationToken ct = default)
    {
        var computer = await AuthenticateAsync(key, address, ct);
        if (Common(min, max) is null) throw Outdated();
        var connected = computer.StateAt(clock.UnixMs) == ComputerState.Connected;
        var elsewhere = connected && computer.BootId is not null && computer.BootId != boot;
        return new AgentStatus
        {
            Name = computer.Name, Connected = connected, Elsewhere = elsewhere, Other = elsewhere ? string.Join(", ", new[] { computer.Machine, computer.Address }.OfType<string>()) : null, SeenAt = computer.SeenAt,
            RefusedAt = computer.ConflictAt is { } at ? DateTimeOffset.FromUnixTimeMilliseconds(at) : null, Server = ProductInfo.Version, Environment = await EnvironmentAsync(ct),
        };
    }

    /// <summary>Kennzeichen der Umgebung. Der Agent spricht Deutsch.</summary>
    private async Task<string?> EnvironmentAsync(CancellationToken ct) => (await settings.GetAsync<GeneralSettings>(ct)).EnvironmentLabel(texts, "de");

    // ---- Wer ist dran ----

    /// <summary>Was eine Anfrage nach Arbeit darf.</summary>
    private enum Turn
    {
        /// <summary>Derselbe Lauf wie bisher.</summary>
        Same,

        /// <summary>Ein neuer Lauf übernimmt.</summary>
        New,

        /// <summary>Eine verspätete Anfrage, die eine neuere überholt hat.</summary>
        Stale,

        /// <summary>Kann ein Neustart sein; der bisherige Lauf hat noch Zeit, sich zu melden.</summary>
        Contested,

        /// <summary>Ein anderer Rechner benutzt den Schlüssel.</summary>
        Refused,
    }

    /// <summary>
    /// Entscheidet, wer mit diesem Schlüssel arbeitet. Den bisherigen Lauf löst ein anderer nur ab, wenn jener sich abgemeldet hat, über seine
    /// Frist hinaus schweigt oder die Rückfrage nicht beantwortet: Seine offene Anfrage endet, und lebt er, fragt er sofort wieder. Damit ist
    /// auch ein im Betrieb kopierter Computer erkannt, dem der Lauf des Originals bekannt ist.
    /// </summary>
    private async Task<Turn> TurnAsync(DbTx tx, ComputerRow row, string boot, AgentPoll input, long now)
    {
        if (row.BootId == boot) return input.Number > 0 && input.Number <= row.PollNumber ? Turn.Stale : Turn.Same;
        if (row.BootId is null || row.SeenUntil < now - (long)times.Exclusive.TotalMilliseconds) return Turn.New;
        var restart = input.Before is { } before ? before.Contains(row.BootId, StringComparer.Ordinal) : input.Epoch > row.Epoch;
        if (!restart || (row.RivalId == boot && row.AliveAt >= row.RivalAt)) return Turn.Refused;
        if (row.PollNumber == ComputerRow.Farewell) return Turn.New;
        if (row.RivalId == boot) return now < row.RivalAt + (long)times.Challenge.TotalMilliseconds ? Turn.Contested : Turn.New;
        // Läuft schon eine Rückfrage für einen anderen, wartet dieser hier. Sonst begänne sie immer wieder von vorn, wenn nach einem Absturz neben
        // dem Neustart auch eine Kopie anklopft. Der nächste Start desselben Rechners kennt den vorigen und darf dessen Platz einnehmen.
        if (row.RivalId is not null && row.AliveAt < row.RivalAt && now < row.RivalAt + 2 * (long)times.Challenge.TotalMilliseconds && input.Before is { } known && !known.Contains(row.RivalId, StringComparer.Ordinal)) return Turn.Refused;
        await tx.ExecuteAsync("UPDATE computers SET rival_id = @boot, rival_at = @at WHERE id = @Id", new { row.Id, boot, at = Math.Max(now, row.AliveAt + 1) });
        signals.WorkAfter(tx, row.Id);
        return Turn.Contested;
    }

    /// <summary>Niemand ist dran, den ein anderer stören könnte.</summary>
    private bool IsVacant(ComputerRow row, long now) => row.BootId is null || row.PollNumber == ComputerRow.Farewell || row.SeenUntil < now - (long)times.Exclusive.TotalMilliseconds;

    /// <summary>Ergebnisse zu Aufträgen, die genau diesem Lauf übergeben wurden, und zu solchen, die es nicht mehr gibt.</summary>
    private async Task<List<AgentResult>> OwnAsync(ComputerRow computer, string boot, List<AgentResult> results, CancellationToken ct)
    {
        if (results.Count == 0) return results;
        var others = (await db.ReadAsync(r => r.QueryAsync<string>(
            "SELECT id FROM computer_orders WHERE computer_id = @Id AND id {IN ids} AND (boot_id IS NULL OR boot_id <> @boot)", new { computer.Id, ids = JsonList.Of(results.Select(r => r.Id)), boot }), ct)).ToHashSet(StringComparer.Ordinal);
        return [.. results.Where(r => !others.Contains(r.Id))];
    }

    // ---- Schlüssel und Verbindung ----

    private async Task<ComputerRow> AuthenticateAsync(string? key, string? address, CancellationToken ct)
    {
        var computer = key is { Length: > 40 and < 100 } && key.StartsWith(KeyPrefix, StringComparison.Ordinal)
            ? await db.ReadAsync(r => r.FirstAsync<ComputerRow>("SELECT * FROM computers WHERE key_hash = @hash", new { hash = SecretKeys.Hash(key) }), ct)
            : null;
        if (computer is null)
        {
            await throttle.CountWrongKeyAsync(address, ct);
            throw ComputerErrors.KeyInvalid.Error();
        }
        return computer.Blocked ? throw ComputerErrors.Blocked.Error() : computer;
    }

    /// <summary>Höchste Fassung, die beide Seiten sprechen.</summary>
    private static int? Common(int min, int max) => max < AgentProtocol.Oldest || min > AgentProtocol.Version || min > max ? null : Math.Min(max, AgentProtocol.Version);

    private static ApiException Outdated() => ComputerErrors.AgentOutdated.With(("oldest", AgentProtocol.Oldest), ("newest", AgentProtocol.Version), ("server", ProductInfo.Version));

    private static string BootOf(string? boot) => boot is { Length: >= 8 and <= 64 } && boot.All(char.IsAsciiLetterOrDigit) ? boot : throw CommonErrors.BadRequest.With(("name", "boot"));

    private Task OutdatedAsync(ComputerRow computer, string? version, CancellationToken ct) => computer.Outdated && computer.AgentVersion == version ? Task.CompletedTask : db.WriteAsync(async tx =>
    {
        await tx.ExecuteAsync("UPDATE computers SET outdated = 1, online = 0, seen_until = 0, seen_at = @now, state_since = @now, agent_version = @version WHERE id = @Id AND key_hash = @KeyHash", new { computer.Id, computer.KeyHash, now = clock.UnixMs, version });
        await ComputerStore.EndOrdersAsync(tx, signals, computer.Id, clock.UnixMs);
        await ComputerStore.CheckPrintersAsync(tx, computer.Id, clock.UnixMs);
        await AppendAsync(tx, computer, new OperationalEvent("computers", "computer.outdated", EventSeverity.Error) { ConditionKey = $"computer.outdated:{computer.Id}", Args = Args(computer, ("version", version ?? "")) });
        events.PublishAfter(tx, "notices", new { refresh = true });
        Changed(tx, computer, "state");
    }, ct);

    /// <summary>Der Computer ist wieder da: Drucker neu abfragen, wartende Aufträge wecken, Entwarnung geben.</summary>
    private async Task BackAsync(DbTx tx, ComputerRow computer, long now)
    {
        await ComputerStore.CheckPrintersAsync(tx, computer.Id, now);
        await PrintJobStore.HurryAsync(tx, computer.Id);
        if (computer.OfflineReported) await AppendAsync(tx, computer, new OperationalEvent("computers", "computer.online", EventSeverity.Info) { ConditionKey = $"computer.offline:{computer.Id}", Resolved = true, Args = Args(computer) });
        if (computer.Outdated)
        {
            await AppendAsync(tx, computer, new OperationalEvent("computers", "computer.updated", EventSeverity.Info) { ConditionKey = $"computer.outdated:{computer.Id}", Resolved = true, Args = Args(computer) });
            events.PublishAfter(tx, "notices", new { refresh = true });
        }
        Changed(tx, computer, "online");
    }

    private async Task ConflictAsync(string? key, ComputerRow computer, string? address, CancellationToken ct)
    {
        var current = await AuthenticateAsync(key, address, ct); // inzwischen gesperrt oder neu verbunden?
        var before = clock.UnixMs - (long)ConflictEvery.TotalMilliseconds;
        if (current.ConflictAt > before) return;
        await db.WriteAsync(async tx =>
        {
            if (await tx.ExecuteAsync("UPDATE computers SET conflict_at = @now WHERE id = @Id AND (conflict_at IS NULL OR conflict_at <= @before)", new { computer.Id, now = clock.UnixMs, before }) == 0) return;
            await AppendAsync(tx, computer, new OperationalEvent("computers", "computer.duplicate", EventSeverity.Warning) { Args = Args(computer, ("address", address ?? ""), ("other", current.Address ?? "")) });
        }, ct);
        log.LogWarning("Der Schlüssel von Computer {Computer} wird von zwei Rechnern benutzt ({Address} und {Other}).", computer.Name, address, current.Address);
    }

    private async Task SeenAsync(string id, string poll, TimeSpan offline)
    {
        try
        {
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE computers SET seen_at = @now, seen_until = @until WHERE id = @id AND poll_id = @poll", new { id, poll, now = clock.UnixMs, until = clock.UnixMs + (long)offline.TotalMilliseconds }), CancellationToken.None);
        }
        catch (Exception ex) when (db.IsUnavailable(ex))
        {
            log.LogDebug("Lebenszeichen von Computer {Computer} nicht gespeichert: {Message}", id, ex.Message);
        }
    }

    // ---- Arbeit ----

    private async Task<(ComputerRow? Row, bool HasWork)> LookAsync(DbSession session, string id, Dictionary<string, string> known)
    {
        var row = await ComputerStore.FindAsync(session, id);
        if (row is null) return (null, false);
        var open = await session.QueryAsync<OrderRow>("SELECT * FROM computer_orders WHERE computer_id = @id AND state IN ('offered', 'released')", new { id });
        if (row.InventoryWanted || open.Any(o => o.State == OrderStates.Released || !known.ContainsKey(o.Id))) return (row, true);
        var waiting = known.Where(k => k.Value is AgentStates.Opening or AgentStates.Ready).Select(k => k.Key).ToList();
        return (row, waiting.Count > 0 && await session.ScalarAsync<long>("SELECT COUNT(*) FROM computer_orders WHERE id {IN ids} AND state = 'cancelled'", new { ids = JsonList.Of(waiting) }) > 0);
    }

    /// <summary>
    /// Vergleicht, was der Agent hat, mit dem Stand hier und liefert, was er tun soll. Nur beim ersten Blick (<paramref name="first"/>) ist
    /// seine Liste frisch genug, um aus dem Fehlen eines Auftrags zu schließen, dass er ihn nicht mehr hat.
    /// </summary>
    private async Task<AgentWork> CollectAsync(DbTx tx, ComputerRow computer, string poll, Dictionary<string, string> known, bool first)
    {
        var now = clock.UnixMs;
        var current = await tx.FirstAsync<ComputerRow>("UPDATE computers SET inventory_wanted = 0 WHERE id = @Id AND poll_id = @poll RETURNING *", new { computer.Id, poll });
        if (current is null || current.Blocked) return new AgentWork { Name = computer.Name };
        var rows = await tx.QueryAsync<OrderRow>("SELECT * FROM computer_orders WHERE computer_id = @Id AND (state IN ('offered', 'ready', 'released', 'handed') OR id {IN ids}) ORDER BY created_at, id", new { computer.Id, ids = JsonList.Of(known.Keys) });
        if (first && known.Count > 0) await tx.ExecuteAsync("UPDATE computer_orders SET seen_at = @now WHERE computer_id = @Id AND id {IN ids} AND finished_at IS NULL", new { computer.Id, now, ids = JsonList.Of(known.Keys) });
        var orders = new List<AgentOrder>();
        foreach (var id in known.Where(k => k.Value is AgentStates.Opening or AgentStates.Ready).Select(k => k.Key).Except(rows.Where(r => !OrderStates.IsFinal(r.State)).Select(r => r.Id))) orders.Add(new AgentOrder { Id = id, Action = AgentActions.Drop });
        foreach (var row in rows.Where(r => !OrderStates.IsFinal(r.State)))
        {
            var state = known.GetValueOrDefault(row.Id);
            switch (row.State)
            {
                case OrderStates.Offered when state is null:
                    orders.Add(SetzereiJson.Read<AgentOrder>(row.Request)! with { Id = row.Id, Action = row.Kind == AgentKinds.Print ? AgentActions.Open : AgentActions.Call });
                    break;
                case OrderStates.Ready when state is null && first: // neu gestartet: Die Verbindung zum Drucker ist weg, gesendet ist nichts
                    await tx.ExecuteAsync("UPDATE computer_orders SET state = 'offered' WHERE id = @Id AND state = 'ready'", new { row.Id });
                    orders.Add(SetzereiJson.Read<AgentOrder>(row.Request)! with { Id = row.Id, Action = AgentActions.Open });
                    break;
                case OrderStates.Released when state is null && first:
                    await FinishAsync(tx, row, OrderStates.Failed, PrintingErrors.ComputerNoAnswer.Info(("computer", computer.Name)), started: false, null);
                    break;
                case OrderStates.Released:
                    // Erst speichern, dann übergeben: Stürzt der Server dazwischen ab, gilt der Auftrag als vielleicht gesendet.
                    if (await tx.ExecuteAsync("UPDATE computer_orders SET state = 'handed', handed_at = @now, boot_id = @BootId WHERE id = @Id AND state = 'released'", new { row.Id, now, current.BootId }) == 1) orders.Add(new AgentOrder { Id = row.Id, Action = AgentActions.Send });
                    break;
                case OrderStates.Handed when first && state == AgentStates.Ready: // die Antwort mit der Freigabe ging verloren
                    orders.Add(new AgentOrder { Id = row.Id, Action = AgentActions.Send });
                    break;
                case OrderStates.Handed when first && state is null: // der Agent weiß nichts mehr davon, etwa nach einem Verlust seines Ordners
                    await FinishAsync(tx, row, OrderStates.Failed, PrintingErrors.ComputerLost.Info(("computer", computer.Name)), started: true, null);
                    break;
            }
        }
        return new AgentWork { Name = current.Name, Orders = orders, WantInventory = computer.InventoryWanted };
    }

    // ---- Ergebnisse ----

    /// <returns><c>false</c>, wenn der Agent dieselbe Meldung noch einmal bringen soll.</returns>
    private async Task<bool> AcceptAsync(DbTx tx, ComputerRow computer, AgentResult result)
    {
        var row = await tx.FirstAsync<OrderRow>("UPDATE computer_orders SET seen_at = @now WHERE id = @Id AND computer_id = @computer RETURNING *", new { result.Id, computer = computer.Id, now = clock.UnixMs });
        if (row is null) return true; // schon aufgeräumt
        // Von hier aus für verloren erklärt: weil der Computer schwieg oder weil ein anderer Lauf nichts davon wusste.
        if (row.State == OrderStates.Abandoned || (row is { State: OrderStates.Failed, Started: true } && row.ErrorInfo?.Code == PrintingErrors.ComputerLost.Code)) return await LateAsync(tx, computer, row, result);
        if (OrderStates.IsFinal(row.State)) return true;
        if (row.Kind != AgentKinds.Print)
        {
            var answer = SetzereiJson.Write(result with { Error = null });
            if (result.State == AgentStates.Done && answer.Length <= MaxAnswer) await FinishAsync(tx, row, OrderStates.Done, null, started: false, answer);
            else if (result.State is AgentStates.Done or AgentStates.Failed or AgentStates.Refused) await FinishAsync(tx, row, OrderStates.Failed, ErrorOf(result.Error), started: false, null);
            return true;
        }
        if (result.Loaded is >= 0 && result.Loaded != row.Loaded && row.State == OrderStates.Offered)
            await tx.ExecuteAsync("UPDATE computer_orders SET loaded = @Loaded, loaded_at = @now WHERE id = @Id", new { row.Id, result.Loaded, now = clock.UnixMs });
        switch (result.State)
        {
            case AgentStates.Ready when row.State == OrderStates.Offered:
                await tx.ExecuteAsync("UPDATE computer_orders SET state = 'ready' WHERE id = @Id AND state = 'offered'", new { row.Id });
                signals.AnswerAfter(tx, row.Id);
                break;
            case AgentStates.Refused:
                await FinishAsync(tx, row, OrderStates.Failed, ErrorOf(result.Error), started: false, null);
                break;
            case AgentStates.Failed:
                await FinishAsync(tx, row, OrderStates.Failed, ErrorOf(result.Error), result.Started, null);
                break;
            case AgentStates.Done when row.State == OrderStates.Handed:
                await FinishAsync(tx, row, OrderStates.Done, null, started: true, null);
                break;
            case AgentStates.Done: // ohne Übergabe gesendet: Das darf es nicht geben, verschwiegen wird es trotzdem nicht
                log.LogError("Computer {Computer} meldet Auftrag {Order} als gesendet, der ihm nicht übergeben war.", computer.Name, row.Id);
                await FinishAsync(tx, row, OrderStates.Failed, PrintingErrors.ComputerLost.Info(("computer", computer.Name)), started: true, null);
                break;
        }
        return true;
    }

    private async Task FinishAsync(DbTx tx, OrderRow row, string state, ErrorInfo? error, bool started, string? answer)
    {
        await tx.ExecuteAsync("UPDATE computer_orders SET state = @state, error = @error, started = @started, answer = @answer, finished_at = @now WHERE id = @Id", new { row.Id, state, error = error is null ? null : SetzereiJson.Write(error), started, answer, now = clock.UnixMs });
        signals.AnswerAfter(tx, row.Id);
    }

    /// <summary>
    /// Der Server hat den Auftrag schon für unklar erklärt. Dabei bleibt es, aber wer ihn klärt, soll erfahren, was der Computer nachträglich
    /// meldet.
    /// </summary>
    private async Task<bool> LateAsync(DbTx tx, ComputerRow computer, OrderRow row, AgentResult result)
    {
        if (row.Answer is not null || row.JobId is null || result.State is not (AgentStates.Done or AgentStates.Failed or AgentStates.Refused)) return true;
        if (result.Error?.Code == PrintingErrors.ComputerLost.Code) return true; // auch der Agent weiß es nicht
        var found = await PrintJobStore.FindAsync(tx, row.JobId);
        if (found?.JobState == PrintJobState.Sending) return false; // der Sender erklärt ihn gerade erst für unklar; der Vermerk gehört dahinter
        await tx.ExecuteAsync("UPDATE computer_orders SET answer = @state WHERE id = @Id", new { row.Id, state = result.State });
        if (found is not { JobState: PrintJobState.Unclear } job) return true;
        var sent = result.State == AgentStates.Done;
        await jobs.UpdateAsync(tx, job, new JobEvent(sent ? "reportedSent" : "reportedFailed") { Error = sent ? null : ErrorOf(result.Error), Details = new Dictionary<string, object?> { ["computer"] = computer.Name } });
        return true;
    }

    /// <summary>Von einem Agenten nur Fehler, die dieser Server kennt, mit begrenzten Werten; so kommt kein beliebiger Text in Oberfläche und Mails.</summary>
    private static ErrorInfo ErrorOf(ErrorInfo? error)
    {
        if (error?.Code is null || !PrintingErrors.All.TryGetValue(error.Code, out var known)) return PrintingErrors.SendFailed.Info();
        return SetzereiJson.Write(error.Args).Length > MaxErrorArgs ? new ErrorInfo(known.Code, known.Key) : new ErrorInfo(known.Code, known.Key, error.Args);
    }

    // ---- Warteschlangen und Netze ----

    private async Task InventoryAsync(DbTx tx, ComputerRow computer, AgentInventory inventory)
    {
        var now = clock.UnixMs;
        var queues = (inventory.Queues ?? []).Select(q => (Queue: q, Name: Clean(q.Name, 220))).Where(q => q.Name is not null).DistinctBy(q => q.Name!.ToLowerInvariant()).Take(MaxQueues).ToList();
        var known = (await tx.QueryAsync<string>("SELECT name_key FROM computer_queues WHERE computer_id = @Id", new { computer.Id })).ToHashSet(StringComparer.Ordinal);
        foreach (var (queue, name) in queues)
        {
            var key = name!.ToLowerInvariant();
            known.Remove(key);
            await tx.ExecuteAsync(
                """
                INSERT INTO computer_queues (id, computer_id, name, name_key, is_default, driver, driver_version, port, model, first_seen_at)
                VALUES (@id, @computer, @name, @key, @IsDefault, @driver, @version, @port, @model, @now)
                ON CONFLICT (computer_id, name_key) DO UPDATE SET name = excluded.name, is_default = excluded.is_default, driver = excluded.driver, driver_version = excluded.driver_version, port = excluded.port, model = excluded.model
                """,
                new { id = Ids.New(), computer = computer.Id, name, key, queue.IsDefault, driver = Clean(queue.Driver, 200), version = Clean(queue.DriverVersion, 100), port = Clean(queue.Port, 300), model = Clean(queue.Model, 200), now });
        }
        await tx.ExecuteAsync("DELETE FROM computer_queues WHERE computer_id = @Id AND name_key {IN gone}", new { computer.Id, gone = JsonList.Of(known) });
        await tx.ExecuteAsync(
            "UPDATE computers SET inventory_at = @now, queue_problem = @problem, hidden_queues = @hidden, networks = @networks, ports = @ports WHERE id = @Id",
            new
            {
                computer.Id, now, problem = Clean(inventory.Problem, 500), hidden = Math.Clamp(inventory.Hidden, 0, 10_000),
                networks = SetzereiJson.Write((inventory.Networks ?? []).Where(n => Networks.IsValid(n)).Select(n => n.Trim()).Distinct().Take(50)), ports = SetzereiJson.Write((inventory.Ports ?? []).Where(p => p is >= 1 and <= 65535).Distinct().Take(20)),
            });
        Changed(tx, computer, "inventory");
    }

    // ---- Kleines ----

    private void Changed(DbTx tx, ComputerRow computer, string change) => events.PublishAfter(tx, ComputersModule.Topic, new { type = "computer", id = computer.Id, change }, ComputerService.Scope(computer.GroupId));

    private Task AppendAsync(DbTx tx, ComputerRow computer, OperationalEvent entry) =>
        _log.Value is { } events ? events.AppendAsync(tx, entry with { Computer = computer.Name, PrinterGroupId = computer.GroupId }) : Task.CompletedTask;

    internal static Dictionary<string, object?> Args(ComputerRow computer, params (string Name, object? Value)[] more)
    {
        var args = new Dictionary<string, object?> { ["computer"] = computer.Name };
        foreach (var (name, value) in more) args[name] = value;
        return args;
    }

    /// <summary>Text von einem fremden Rechner: ohne Steuerzeichen und begrenzt.</summary>
    private static string? Clean(string? text, int max)
    {
        var clean = new string([.. (text ?? "").Select(c => char.IsControl(c) || char.IsSurrogate(c) ? ' ' : c)]).Trim();
        return clean.Length == 0 ? null : clean.Length <= max ? clean : clean[..max].TrimEnd();
    }
}
