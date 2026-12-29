// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;

namespace Setzerei.Core.Computers;

/// <summary>Zeile der Tabelle <c>computers</c>.</summary>
internal sealed record ComputerRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? SiteId { get; set; }
    public string? GroupId { get; set; }
    public bool Blocked { get; set; }
    public string? KeyHash { get; set; }
    public DateTimeOffset? EnrolledAt { get; set; }
    public string? Machine { get; set; }
    public string? System { get; set; }
    public string? Address { get; set; }
    public string? AgentVersion { get; set; }
    public bool Outdated { get; set; }
    public string? BootId { get; set; }
    public long Epoch { get; set; }
    public string? PollId { get; set; }

    /// <summary>Höchste Nummer einer Anfrage dieses Laufs; <see cref="Farewell"/>, wenn er sich abgemeldet hat.</summary>
    public long PollNumber { get; set; }

    /// <summary>Letztes Lebenszeichen des Laufs, das er selbst gegeben hat; nur solange <see cref="RivalId"/> gesetzt ist, genau.</summary>
    public long AliveAt { get; set; }

    /// <summary>Anderer Lauf mit demselben Schlüssel, der übernehmen wollte, und seit wann.</summary>
    public string? RivalId { get; set; }
    public long RivalAt { get; set; }

    /// <summary>Ab hier wird der Computer erwartet; vorher gilt sein Schweigen nicht als Ausfall.</summary>
    public long ExpectedAt { get; set; }
    public bool Online { get; set; }
    public bool OfflineReported { get; set; }
    public DateTimeOffset? StateSince { get; set; }
    public DateTimeOffset? SeenAt { get; set; }
    public long SeenUntil { get; set; }
    public long? ConflictAt { get; set; }
    public bool InventoryWanted { get; set; }
    public DateTimeOffset? InventoryAt { get; set; }
    public string? QueueProblem { get; set; }
    public int HiddenQueues { get; set; }
    public string Networks { get; set; } = "[]";
    public string Ports { get; set; } = "[]";
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public int Version { get; set; }

    // Nur in Abfragen mit den passenden Verknüpfungen
    public string? SiteName { get; set; }
    public string? GroupName { get; set; }

    /// <summary>Nummer eines Laufs, der sich abgemeldet hat: Spätere Anfragen von ihm sind keine Rückkehr, sondern verspätet.</summary>
    public const long Farewell = long.MaxValue;

    public IReadOnlyList<int> PortList => SetzereiJson.Read<List<int>>(Ports) ?? [];

    /// <summary>Muss dasselbe ergeben wie <see cref="ComputerStore.StateSql"/>.</summary>
    public ComputerState StateAt(long now) =>
        Blocked ? ComputerState.Blocked : KeyHash is null ? ComputerState.Pending : Outdated ? ComputerState.UpdateRequired : Online && SeenUntil > now ? ComputerState.Connected : ComputerState.Disconnected;
}

/// <summary>Gemeinsame Abfragen des Moduls.</summary>
internal static class ComputerStore
{
    /// <summary>Zustand für Abfragen mit <c>computers c</c> und dem Parameter <c>now</c>.</summary>
    public const string StateSql =
        "CASE WHEN c.blocked = 1 THEN 'blocked' WHEN c.key_hash IS NULL THEN 'pending' WHEN c.outdated = 1 THEN 'updateRequired' WHEN c.online = 1 AND c.seen_until > @now THEN 'connected' ELSE 'disconnected' END";

    public static Task<ComputerRow?> FindAsync(DbSession session, string id) => session.FirstAsync<ComputerRow>("SELECT * FROM computers WHERE id = @id", new { id });

    /// <summary>Die Drucker des Computers sollen gleich neu abgefragt werden.</summary>
    public static Task CheckPrintersAsync(DbTx tx, string computerId, long now) => tx.ExecuteAsync(
        "UPDATE printer_status SET next_check_at = @now, failures = 0 WHERE printer_id IN (SELECT id FROM printers WHERE computer_id = @computerId)", new { computerId, now });

    /// <summary>Druckaufträge, die der Agent noch hat, enden: Was er senden durfte, ist unklar, alles andere kam nie zum Drucker.</summary>
    public static async Task EndOrdersAsync(DbTx tx, ComputerSignals signals, string computerId, long now)
    {
        var lost = SetzereiJson.Write(PrintingErrors.ComputerLost.Info());
        foreach (var id in await tx.QueryAsync<string>("SELECT id FROM computer_orders WHERE computer_id = @computerId AND state IN ('offered', 'ready', 'released', 'handed')", new { computerId })) signals.AnswerAfter(tx, id);
        await tx.ExecuteAsync("UPDATE computer_orders SET state = 'abandoned', started = 1, error = @lost, finished_at = @now WHERE computer_id = @computerId AND state = 'handed'", new { computerId, lost, now });
        await tx.ExecuteAsync("UPDATE computer_orders SET state = 'cancelled', finished_at = @now WHERE computer_id = @computerId AND state IN ('offered', 'ready', 'released')", new { computerId, now });
    }
}

/// <summary>Stände eines Auftrags an einen Agenten.</summary>
internal static class OrderStates
{
    /// <summary>Wartet darauf, dass der Agent ihn vorbereitet; Abfragen bleiben so bis zur Antwort.</summary>
    public const string Offered = "offered";

    /// <summary>Der Agent ist mit dem Drucker verbunden und wartet auf die Freigabe.</summary>
    public const string Ready = "ready";

    /// <summary>Der Druckauftrag steht auf <c>sending</c>; der Agent weiß es noch nicht.</summary>
    public const string Released = "released";

    /// <summary>Dem Agenten zum Senden übergeben. Ab hier weiß nur er, ob ein Byte beim Drucker ist.</summary>
    public const string Handed = "handed";

    /// <summary>Übertragen beziehungsweise beantwortet.</summary>
    public const string Done = "done";

    /// <summary>Gescheitert; <see cref="OrderRow.Started"/> sagt, ob Daten beim Drucker sein können.</summary>
    public const string Failed = "failed";

    /// <summary>Zurückgezogen, bevor er übergeben war.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>Übergeben, aber der Computer hat sich nicht mehr gemeldet: Ausgang unbekannt.</summary>
    public const string Abandoned = "abandoned";

    /// <summary>Steht fest und ändert sich nicht mehr.</summary>
    public static bool IsFinal(string state) => state is Done or Failed or Cancelled or Abandoned;
}

/// <summary>Zeile der Tabelle <c>computer_orders</c>.</summary>
internal sealed record OrderRow
{
    public string Id { get; set; } = "";
    public string ComputerId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string State { get; set; } = "";
    public string? PrinterId { get; set; }
    public string? JobId { get; set; }
    public string Request { get; set; } = "{}";
    public string? DataSha256 { get; set; }

    /// <summary>Lauf des Agenten, dem der Auftrag übergeben wurde. Nur er weiß, was daraus wurde, auch wenn ihn inzwischen ein anderer abgelöst hat.</summary>
    public string? BootId { get; set; }

    /// <summary>So viele Bytes der Druckdaten hat der Agent, und seit wann sind es so viele.</summary>
    public long? Loaded { get; set; }
    public long? LoadedAt { get; set; }
    public long CreatedAt { get; set; }
    public long SeenAt { get; set; }
    public long? ReleasedAt { get; set; }
    public long? HandedAt { get; set; }
    public bool Started { get; set; }
    public string? Error { get; set; }
    public string? Answer { get; set; }

    public ErrorInfo? ErrorInfo => SetzereiJson.Read<ErrorInfo>(Error);
}

/// <summary>
/// Weckt, wer auf Arbeit für einen Computer oder auf die Antwort zu einem Auftrag wartet, auch auf anderen Knoten. Signale können verloren
/// gehen; wer wartet, sieht zusätzlich im Takt nach.
/// </summary>
internal sealed class ComputerSignals : IDisposable
{
    private const string WorkTopic = "computers.work";
    private const string AnswerTopic = "computers.answer";
    private readonly Lock _gate = new();
    private readonly Dictionary<string, HashSet<Ticket>> _waiting = new(StringComparer.Ordinal);
    private readonly IEventHub _events;
    private readonly IDisposable[] _listeners;

    public ComputerSignals(IEventHub events)
    {
        _events = events;
        _listeners = [events.Listen(WorkTopic, m => Wake("w", m)), events.Listen(AnswerTopic, m => Wake("a", m))];
    }

    /// <summary>Wartet auf Arbeit für einen Computer. Vor dem ersten Blick in die Datenbank holen, sonst kann ein Signal dazwischen liegen.</summary>
    public Ticket Work(string computerId) => Watch("w" + computerId);

    /// <summary>Wartet auf eine Änderung an einem Auftrag.</summary>
    public Ticket Answer(string orderId) => Watch("a" + orderId);

    public void WorkAfter(DbTx tx, string computerId) => _events.PublishAfter(tx, WorkTopic, new { id = computerId });

    public void AnswerAfter(DbTx tx, string orderId) => _events.PublishAfter(tx, AnswerTopic, new { id = orderId });

    public void Dispose()
    {
        foreach (var listener in _listeners) listener.Dispose();
    }

    private Ticket Watch(string key)
    {
        var ticket = new Ticket(this, key);
        lock (_gate)
        {
            if (!_waiting.TryGetValue(key, out var tickets)) _waiting[key] = tickets = [];
            tickets.Add(ticket);
        }
        return ticket;
    }

    /// <summary>Ohne Kennung gingen Meldungen verloren: Dann sehen alle nach.</summary>
    private void Wake(string prefix, EventMessage message)
    {
        var id = message.Data.TryGetProperty("id", out var value) ? value.GetString() : null;
        lock (_gate)
        {
            foreach (var ticket in id is null ? _waiting.Where(w => w.Key.StartsWith(prefix, StringComparison.Ordinal)).SelectMany(w => w.Value) : _waiting.GetValueOrDefault(prefix + id) ?? []) ticket.Signal();
        }
    }

    private void Remove(string key, Ticket ticket)
    {
        lock (_gate)
        {
            if (_waiting.TryGetValue(key, out var tickets) && tickets.Remove(ticket) && tickets.Count == 0) _waiting.Remove(key);
        }
    }

    /// <summary>Ein Wartender. <see cref="Signal"/> nur unter der Sperre der Liste.</summary>
    internal sealed class Ticket(ComputerSignals owner, string key) : IDisposable
    {
        private readonly SemaphoreSlim _signal = new(0, 1);

        /// <summary>Kehrt beim nächsten Signal zurück, spätestens nach <paramref name="longest"/>.</summary>
        public Task WaitAsync(TimeSpan longest, CancellationToken ct) => _signal.WaitAsync(longest, ct);

        public void Signal()
        {
            if (_signal.CurrentCount == 0) _signal.Release();
        }

        public void Dispose() => owner.Remove(key, this);
    }
}
