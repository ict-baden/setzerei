// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Printers;

/// <summary>Zeile der Tabelle <c>printer_status</c>.</summary>
internal sealed record StatusRow
{
    public string PrinterId { get; set; } = "";
    public string Health { get; set; } = "unknown";
    public string Reasons { get; set; } = "[]";
    public string? Detail { get; set; }
    public string? Origin { get; set; }
    public DateTimeOffset? Since { get; set; }
    public DateTimeOffset? CheckedAt { get; set; }
    public long NextCheckAt { get; set; }
    public int Failures { get; set; }
    public bool Enabled { get; set; } = true;

    public PrinterHealth State => EnumText.Parse<PrinterHealth>(Health);
}

/// <summary>Ab wann eine Meldung zu alt ist, um noch zu gelten.</summary>
internal sealed record StatusLimits(bool Monitored, long NextBefore, long CheckedBefore)
{
    /// <summary>
    /// Zustand für Abfragen mit <c>printers p LEFT JOIN printer_status s</c> und den Parametern <c>nextBefore</c> und <c>checkedBefore</c>. Muss
    /// dasselbe ergeben wie <see cref="PrinterStatusService.View"/>.
    /// </summary>
    public const string HealthSql =
        "CASE WHEN p.enabled = 0 OR s.checked_at IS NULL OR s.next_check_at < @nextBefore OR s.checked_at < @checkedBefore THEN 'unknown' ELSE s.health END";

    public bool IsStale(long nextCheckAt, DateTimeOffset checkedAt) => nextCheckAt < NextBefore || checkedAt.ToUnixTimeMilliseconds() < CheckedBefore;
}

/// <summary>Umsetzung von <see cref="IPrinterStatusSource"/>: speichert Zustände, meldet Wechsel und stimmt Verbindungen ab.</summary>
internal sealed class PrinterStatusService(Db db, PrinterStore store, PrinterProbe probe, ILeases leases, IEventHub events, ISettings settings, Clock clock, IServiceProvider services) : IPrinterStatusSource
{
    /// <summary>So lange nach dem geplanten Zeitpunkt der nächsten Abfrage gilt der letzte Zustand noch.</summary>
    private static readonly TimeSpan Overdue = TimeSpan.FromMinutes(2);

    /// <summary>So lange gilt eine Meldung des Senders, wenn die Abfrage abgeschaltet ist.</summary>
    private static readonly TimeSpan WithoutMonitoring = TimeSpan.FromMinutes(10);

    /// <summary>Ein zuletzt erreichbarer Drucker wird nach dem ersten Fehlschlag so bald noch einmal gefragt, bevor er als ausgefallen gilt.</summary>
    private static readonly TimeSpan SecondLook = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ManualWait = TimeSpan.FromSeconds(3);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    // Erst beim Gebrauch auflösen: Das Ereignisprotokoll gehört dem Modul history.
    private readonly Lazy<IEventLog?> _log = new(services.GetService<IEventLog>);

    // Ebenso der Weg über einen anderen Computer (Modul computers).
    private readonly Lazy<Computers.IComputerAccess> _computers = new(services.GetRequiredService<Computers.IComputerAccess>);

    public async Task<IReadOnlyDictionary<string, PrinterStatusInfo>> GetAsync(IReadOnlyCollection<string> printerIds, CancellationToken ct = default)
    {
        if (printerIds.Count == 0) return new Dictionary<string, PrinterStatusInfo>();
        var limits = await LimitsAsync(ct);
        var rows = await db.ReadAsync(r => r.QueryAsync<StatusRow>(
            "SELECT s.*, p.enabled FROM printer_status s JOIN printers p ON p.id = s.printer_id WHERE s.checked_at IS NOT NULL AND s.printer_id {IN ids}", new { ids = JsonList.Of(printerIds) }), ct);
        return rows.ToDictionary(r => r.PrinterId, r =>
        {
            var state = View(r, limits);
            return new PrinterStatusInfo { PrinterId = r.PrinterId, Health = state.Health, Reasons = state.Reasons, CheckedAt = state.CheckedAt, Since = state.Since };
        }, StringComparer.Ordinal);
    }

    public async Task<DateTimeOffset?> LastOfflineAsync(string printerId, CancellationToken ct = default) => await db.ReadAsync(r => r.ScalarAsync<long?>(
        "SELECT MAX(at) FROM printer_status_changes WHERE printer_id = @printerId AND to_health = 'offline'", new { printerId }), ct) is { } at ? DateTimeOffset.FromUnixTimeMilliseconds(at) : null;

    public async Task ReportAsync(string printerId, PrinterHealth health, string? reasonKey, CancellationToken ct = default)
    {
        var current = await db.ReadAsync(r => StatusAsync(r, printerId), ct);
        if (current is null) return; // gelöscht
        IReadOnlyList<string> reasons = reasonKey is null ? [] : [reasonKey];
        var known = current.State;
        // Der Sender meldet je Auftrag; geschrieben wird nur, was etwas ändert.
        var interval = await SettingsAsync(ct);
        // Ohne eigene Abfrage hält nur der Sender den Zustand frisch.
        var refresh = !interval.Enabled && !(current.CheckedAt > clock.Now.AddMinutes(-1));
        if (health == PrinterHealth.Unknown || (!refresh && ((health == PrinterHealth.Ready && known is PrinterHealth.Ready or PrinterHealth.Warning) || (health == PrinterHealth.Offline && known == PrinterHealth.Offline)
            || (health == known && SetzereiJson.ReadList(current.Reasons).SequenceEqual(reasons))))) return;
        await db.WriteAsync(async tx =>
        {
            var printer = await PrinterStore.FindAsync(tx, printerId);
            if (printer is null || printer.Way == PrinterConnection.Group) return;
            var before = await StatusAsync(tx, printerId) ?? new StatusRow { PrinterId = printerId };
            if (health == PrinterHealth.Ready)
            {
                // „Erreichbar“ hebt einen Ausfall auf, sagt aber nichts über Material und Kopf: Die Abfrage klärt es gleich.
                if (before.State == PrinterHealth.Error)
                {
                    await ScheduleAsync(tx, printerId, clock.UnixMs);
                    return;
                }
                if (!Reports(printer)) (health, reasons) = (PrinterHealth.Unknown, [PrinterReasons.Reachable]);
                if (!refresh && health == before.State && SetzereiJson.ReadList(before.Reasons).SequenceEqual(reasons)) return;
            }
            var next = health == PrinterHealth.Offline ? SecondLook : health == PrinterHealth.Unknown ? TimeSpan.FromSeconds(interval.IntervalSeconds) : TimeSpan.FromSeconds(1);
            await RecordAsync(tx, printer, before, new ProbeResult(health, reasons), PrinterStatusOrigin.Sender, health == PrinterHealth.Offline ? 1 : 0, clock.UnixMs + (long)next.TotalMilliseconds);
        }, ct);
    }

    public async Task<IDisposable?> TryConnectAsync(ILease lease, string printerId, TimeSpan wait, CancellationToken ct = default)
    {
        if (lease.Name != PrinterLease.NameOf(printerId)) throw new ArgumentException($"Das Alleinrecht „{lease.Name}“ gehört nicht zu Drucker {printerId}.", nameof(lease));
        if (lease.Lost.IsCancellationRequested) return null;
        var gate = _gates.GetOrAdd(printerId, _ => new SemaphoreSlim(1, 1));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
        try
        {
            if (!await gate.WaitAsync(wait, limit.Token)) return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null; // Alleinrecht beim Warten verloren
        }
        if (!lease.Lost.IsCancellationRequested) return new Connection(gate);
        gate.Release();
        return null;
    }

    /// <summary>Fragt einen Drucker sofort ab, bei einem Verbund alle Mitglieder.</summary>
    public async Task CheckNowAsync(PrinterInfo printer, CancellationToken ct)
    {
        if (printer.Connection == PrinterConnection.Group)
        {
            var members = await db.ReadAsync(r => PrinterStore.QueryAsync(r, "p.id {IN ids}", new { ids = JsonList.Of(printer.MemberIds) }), ct);
            await Task.WhenAll(members.Select(m => CheckAsync(m.Id, ct)));
            return;
        }
        await CheckAsync(printer.Id, ct);
    }

    /// <summary>Führt etwas aus, während die Verbindung zum Gerät diesem Ablauf gehört; 409, wenn sie nicht frei wird.</summary>
    public async Task<T> ConnectedAsync<T>(string printerId, Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        await using var lease = await leases.TryShareAsync(PrinterLease.NameOf(printerId), ct) ?? throw PrinterErrors.Busy.Error();
        using var connection = await TryConnectAsync(lease, printerId, ManualWait, ct) ?? throw PrinterErrors.Busy.Error();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
        return await action(limit.Token);
    }

    /// <summary>Abfrage im Takt: nur, wenn sie noch fällig ist und dieser Knoten das Alleinrecht bekommt. Liefert, ob etwas geschah.</summary>
    public async Task<bool> PollAsync(string printerId, CancellationToken ct)
    {
        await using var lease = await leases.TryShareAsync(PrinterLease.NameOf(printerId), ct);
        if (lease is null) return false;
        using var connection = await TryConnectAsync(lease, printerId, TimeSpan.FromSeconds(1), ct);
        if (connection is null)
        {
            // Der Sender benutzt das Gerät gerade, es lebt also; der letzte Zustand gilt weiter und zeigt sein Alter.
            var wait = await SettingsAsync(ct);
            await db.WriteAsync(tx => ScheduleAsync(tx, printerId, clock.UnixMs + wait.IntervalSeconds * 1000L), ct);
            return true;
        }
        // Zwischen der Liste und dem Alleinrecht kann ein anderer Knoten schneller gewesen sein.
        var (printer, status) = await db.ReadAsync(async r => (await PrinterStore.FindAsync(r, printerId), await StatusAsync(r, printerId)), ct);
        if (printer is null || !printer.Enabled || status is null || status.NextCheckAt > clock.UnixMs) return true;
        await ProbeAsync(printer, PrinterStatusOrigin.Poll, lease, ct);
        return true;
    }

    /// <summary>Drucker, deren Abfrage fällig ist.</summary>
    public Task<IReadOnlyList<string>> DueAsync(int max, CancellationToken ct) => db.ReadAsync(r => r.QueryAsync<string>(
        """
        SELECT s.printer_id FROM printer_status s JOIN printers p ON p.id = s.printer_id
        WHERE s.next_check_at <= @now AND p.enabled = 1 AND p.connection <> 'group' ORDER BY s.next_check_at LIMIT @max
        """, new { now = clock.UnixMs, max }), ct);

    /// <summary>Legt den Zustand eines neuen Druckers an oder stößt nach einer Änderung eine neue Abfrage an.</summary>
    public async Task ResetAsync(DbTx tx, string printerId, bool forget)
    {
        await tx.ExecuteAsync(
            "INSERT INTO printer_status (printer_id, health, reasons, next_check_at, failures) VALUES (@printerId, 'unknown', '[]', @now, 0) ON CONFLICT (printer_id) DO UPDATE SET next_check_at = excluded.next_check_at, failures = 0",
            new { printerId, now = clock.UnixMs });
        // Neue Adresse, neues Gerät: Der alte Zustand sagt nichts mehr.
        if (forget) await tx.ExecuteAsync("UPDATE printer_status SET health = 'unknown', reasons = '[]', detail = NULL, origin = NULL, since = NULL, checked_at = NULL WHERE printer_id = @printerId", new { printerId });
    }

    /// <summary>Berechnet den Zustand eines Verbunds aus seinen Mitgliedern neu.</summary>
    public async Task RefreshPoolAsync(DbTx tx, string poolId)
    {
        var pool = await PrinterStore.FindAsync(tx, poolId);
        if (pool is null || pool.Way != PrinterConnection.Group) return;
        // Zeile sperren, bevor die Mitglieder gelesen werden: Sonst rechnen zwei gleichzeitig geprüfte Mitglieder jeweils ohne das andere.
        await tx.ExecuteAsync("UPDATE printer_status SET failures = failures WHERE printer_id = @poolId", new { poolId });
        var members = await tx.QueryAsync<MemberRow>(
            """
            SELECT p.enabled, p.held, COALESCE(s.health, 'unknown') AS health, s.checked_at, COALESCE(s.next_check_at, 0) AS next_check_at
            FROM printer_members m JOIN printers p ON p.id = m.member_id LEFT JOIN printer_status s ON s.printer_id = p.id WHERE m.pool_id = @poolId ORDER BY m.position
            """, new { poolId });
        var usable = members.Where(m => m.Enabled && !m.Held && m.State is not (PrinterHealth.Error or PrinterHealth.Offline)).ToList();
        var result = usable.Count switch
        {
            0 when members.Count > 0 && members.All(m => m.Enabled && m.State == PrinterHealth.Offline) => new ProbeResult(PrinterHealth.Offline, [PrinterReasons.NoMemberReady]),
            0 => new ProbeResult(PrinterHealth.Error, [PrinterReasons.NoMemberReady]),
            var count when count < members.Count => new ProbeResult(PrinterHealth.Warning, [PrinterReasons.MemberDown]),
            _ when usable.All(m => m.State == PrinterHealth.Unknown) => new ProbeResult(PrinterHealth.Unknown, []),
            _ => new ProbeResult(PrinterHealth.Ready, []),
        };
        // Bis zur ersten Meldung aller Mitglieder steht nichts fest.
        if (members.Any(m => m.Enabled && m.CheckedAt is null)) result = new ProbeResult(PrinterHealth.Unknown, []);
        var active = members.Where(m => m.Enabled).ToList();
        var before = await StatusAsync(tx, poolId) ?? new StatusRow { PrinterId = poolId };
        await RecordAsync(tx, pool, before, result, PrinterStatusOrigin.Members, 0, active.Count == 0 ? long.MaxValue / 2 : active.Min(m => m.NextCheckAt));
    }

    /// <summary>Verbünde, zu denen ein Drucker gehört.</summary>
    public static Task<IReadOnlyList<string>> PoolsOfAsync(DbSession session, string printerId) =>
        session.QueryAsync<string>("SELECT pool_id FROM printer_members WHERE member_id = @printerId ORDER BY pool_id", new { printerId });

    public async Task<StatusLimits> LimitsAsync(CancellationToken ct)
    {
        var monitoring = await SettingsAsync(ct);
        return monitoring.Enabled
            ? new StatusLimits(true, clock.UnixMs - (long)Overdue.TotalMilliseconds, 0)
            : new StatusLimits(false, 0, clock.UnixMs - (long)WithoutMonitoring.TotalMilliseconds);
    }

    /// <summary>Zustand zum Anzeigen: Was zu alt ist, gilt als unbekannt, nie als bereit.</summary>
    public static PrinterState View(StatusRow row, StatusLimits limits)
    {
        if (!row.Enabled) return new PrinterState { Health = PrinterHealth.Unknown, Reasons = [], CheckedAt = row.CheckedAt };
        if (row.CheckedAt is not { } at) return new PrinterState { Health = PrinterHealth.Unknown, Reasons = [limits.Monitored ? PrinterReasons.NeverChecked : PrinterReasons.NotMonitored] };
        if (limits.IsStale(row.NextCheckAt, at)) return new PrinterState { Health = PrinterHealth.Unknown, Reasons = [limits.Monitored ? PrinterReasons.Stale : PrinterReasons.NotMonitored], CheckedAt = at };
        return new PrinterState
        {
            Health = row.State, Reasons = SetzereiJson.ReadList(row.Reasons), CheckedAt = at, Since = row.Since, Detail = row.Detail,
            Origin = EnumText.TryParse<PrinterStatusOrigin>(row.Origin, out var origin) ? origin : null,
        };
    }

    /// <summary>Der Drucker meldet Material, Kopf und Ähnliches; sonst ist nur bekannt, ob er erreichbar ist.</summary>
    public bool Reports(PrinterRow printer) => printer.Way switch
    {
        PrinterConnection.Network or PrinterConnection.Tls => Plakette.Core.Devices.PrinterQuery.StatusRefusal(store.Definition(printer)) is null,
        PrinterConnection.File => true,
        _ => false,
    };

    private Task<PrinterMonitoringSettings> SettingsAsync(CancellationToken ct) => settings.GetAsync<PrinterMonitoringSettings>(ct);

    private static Task<StatusRow?> StatusAsync(DbSession session, string printerId) => session.FirstAsync<StatusRow>("SELECT * FROM printer_status WHERE printer_id = @printerId", new { printerId });

    private static Task ScheduleAsync(DbTx tx, string printerId, long at) => tx.ExecuteAsync("UPDATE printer_status SET next_check_at = @at WHERE printer_id = @printerId", new { printerId, at });

    private async Task CheckAsync(string printerId, CancellationToken ct)
    {
        var started = clock.UnixMs;
        await using var lease = await leases.TryShareAsync(PrinterLease.NameOf(printerId), ct);
        if (lease is null)
        {
            // Ein anderer Knoten sendet gerade an diesen Drucker; er fragt auch ab.
            await db.WriteAsync(tx => ScheduleAsync(tx, printerId, started), ct);
            var patience = TimeSpan.FromSeconds((await SettingsAsync(ct)).TimeoutSeconds) + ManualWait;
            for (var waited = TimeSpan.Zero; waited < patience; waited += TimeSpan.FromMilliseconds(250))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                if (await db.ReadAsync(r => StatusAsync(r, printerId), ct) is not { } status || status.CheckedAt?.ToUnixTimeMilliseconds() >= started) return;
            }
            throw PrinterErrors.Busy.Error();
        }
        using var connection = await TryConnectAsync(lease, printerId, ManualWait, ct) ?? throw PrinterErrors.Busy.Error();
        if (await db.ReadAsync(r => PrinterStore.FindAsync(r, printerId), ct) is { } printer) await ProbeAsync(printer, PrinterStatusOrigin.Manual, lease, ct);
    }

    private async Task ProbeAsync(PrinterRow printer, PrinterStatusOrigin origin, ILease lease, CancellationToken ct)
    {
        var monitoring = await SettingsAsync(ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
        var timeout = TimeSpan.FromSeconds(monitoring.TimeoutSeconds);
        var result = printer.ComputerId is null
            ? await probe.RunAsync(printer.Way, store.Definition(printer), printer.Address, timeout, limit.Token)
            : await _computers.Value.ProbeAsync(store.ToInfo(printer, []).Target, timeout, limit.Token);
        await db.WriteAsync(async tx =>
        {
            await lease.AssertHeldAsync(tx);
            // Inzwischen geändert: Das Ergebnis gehört zu einer alten Adresse, die Änderung hat schon eine neue Abfrage bestellt.
            if (await PrinterStore.FindAsync(tx, printer.Id) is not { } current || current.Address != printer.Address || current.ComputerId != printer.ComputerId || current.Connection != printer.Connection || current.CertificateSha256 != printer.CertificateSha256
                || current.Language != printer.Language || current.DeviceProfile != printer.DeviceProfile) return;
            var before = await StatusAsync(tx, printer.Id) ?? new StatusRow { PrinterId = printer.Id };
            var failures = result.Health == PrinterHealth.Offline ? before.Failures + 1 : 0;
            if (origin == PrinterStatusOrigin.Poll && failures == 1 && !IsAway(result.Reasons) && before.CheckedAt is not null && before.State != PrinterHealth.Offline)
            {
                await tx.ExecuteAsync("UPDATE printer_status SET failures = 1, next_check_at = @next WHERE printer_id = @Id", new { next = clock.UnixMs + (long)SecondLook.TotalMilliseconds, printer.Id });
                return;
            }
            await RecordAsync(tx, current, before, result, origin, failures, clock.UnixMs + (long)Next(monitoring, result.Health, failures).TotalMilliseconds);
        }, ct);
    }

    /// <summary>Abstand bis zur nächsten Abfrage: bei Störungen kürzer, bei Ausfall jedes Mal doppelt so lang.</summary>
    internal static TimeSpan Next(PrinterMonitoringSettings monitoring, PrinterHealth health, int failures)
    {
        var interval = monitoring.IntervalSeconds;
        var seconds = health switch
        {
            PrinterHealth.Offline => Math.Min(interval * Math.Pow(2, Math.Clamp(failures - 2, 0, 20)), Math.Max(interval, monitoring.OfflineIntervalSeconds)),
            PrinterHealth.Error or PrinterHealth.Warning => Math.Max(5, interval / 2),
            _ => interval,
        };
        return TimeSpan.FromSeconds(seconds);
    }

    private async Task RecordAsync(DbTx tx, PrinterRow printer, StatusRow before, ProbeResult result, PrinterStatusOrigin origin, int failures, long nextCheckAt)
    {
        var from = before.State;
        var reasons = SetzereiJson.Write(result.Reasons);
        var changed = from != result.Health || before.CheckedAt is null || before.Reasons != reasons;
        await tx.ExecuteAsync(
            """
            INSERT INTO printer_status (printer_id, health, reasons, detail, origin, since, checked_at, next_check_at, failures)
            VALUES (@Id, @health, @reasons, @Detail, @origin, @since, @now, @nextCheckAt, @failures)
            ON CONFLICT (printer_id) DO UPDATE SET health = excluded.health, reasons = excluded.reasons, detail = excluded.detail, origin = excluded.origin, since = excluded.since,
                checked_at = excluded.checked_at, next_check_at = excluded.next_check_at, failures = excluded.failures
            """,
            new
            {
                printer.Id, health = EnumText.Of(result.Health), reasons, result.Detail, origin = EnumText.Of(origin), now = clock.UnixMs, nextCheckAt, failures,
                since = from == result.Health && before.CheckedAt is not null && before.Since is { } since ? since.ToUnixTimeMilliseconds() : clock.UnixMs,
            });
        if (changed)
        {
            // Fehlt nur der Computer, ist über den Drucker nichts Neues bekannt: Den Ausfall meldet der Computer, einmal statt je Drucker.
            // Danach zählt, was vor dem Ausfall galt, damit begonnene Störungen auch enden.
            var known = IsAway(SetzereiJson.ReadList(before.Reasons)) ? await BeforeAwayAsync(tx, printer.Id) : from;
            await tx.ExecuteAsync(
                "INSERT INTO printer_status_changes (id, printer_id, at, from_health, to_health, reasons, detail, origin) VALUES (@id, @printerId, @now, @from, @to, @reasons, @Detail, @origin)",
                new { id = Ids.New(clock.Now), printerId = printer.Id, now = clock.UnixMs, from = EnumText.Of(from), to = EnumText.Of(result.Health), reasons, result.Detail, origin = EnumText.Of(origin) });
            events.PublishAfter(tx, PrintersModule.Topic, new { type = "status", id = printer.Id, health = result.Health }, Scope(printer.GroupId));
            if (known != result.Health && !IsAway(result.Reasons)) await LogAsync(tx, printer, known, result);
        }
        if (printer.Way == PrinterConnection.Group) return;
        foreach (var pool in await PoolsOfAsync(tx, printer.Id)) await RefreshPoolAsync(tx, pool);
    }

    /// <summary>Nicht der Drucker, sondern der Computer davor fehlt.</summary>
    private static bool IsAway(IEnumerable<string> reasons) => reasons.Contains(PrinterReasons.ComputerOffline);

    private static async Task<PrinterHealth> BeforeAwayAsync(DbSession session, string printerId) => EnumText.TryParse<PrinterHealth>(await session.ScalarAsync<string>(
        "SELECT to_health FROM printer_status_changes WHERE printer_id = @printerId AND reasons NOT LIKE @away ORDER BY at DESC, id DESC LIMIT 1", new { printerId, away = $"%{PrinterReasons.ComputerOffline}%" }), out var health) ? health : PrinterHealth.Unknown;

    internal static EventScope Scope(string? groupId) => new() { PrinterGroupId = groupId ?? "" };

    /// <summary>Betriebsereignisse: Eine Störung beginnt und endet unter demselben Schlüssel, damit Alarme Entwarnung geben können.</summary>
    private async Task LogAsync(DbTx tx, PrinterRow printer, PrinterHealth from, ProbeResult result)
    {
        if (_log.Value is not { } log) return;
        OperationalEvent Entry(string type, EventSeverity severity, string condition) => new("printers", type, severity)
        {
            Printer = new NamedRef(printer.Id, printer.Name), PrinterGroupId = printer.GroupId, Detail = result.Detail, ConditionKey = $"{condition}:{printer.Id}",
            Args = new Dictionary<string, object?> { ["printer"] = printer.Name, ["reasons"] = result.Reasons.Select(r => new LocalizedText(r)).ToList() },
        };
        if (ConditionOf(from) is { } ended) await log.AppendAsync(tx, Entry(from == PrinterHealth.Offline ? "printer.online" : "printer.recovered", EventSeverity.Info, ended) with { Resolved = true });
        if (ConditionOf(result.Health) is { } begun)
            await log.AppendAsync(tx, Entry(begun, result.Health == PrinterHealth.Warning ? EventSeverity.Warning : EventSeverity.Error, begun));
    }

    private static string? ConditionOf(PrinterHealth health) => health switch
    {
        PrinterHealth.Offline => "printer.offline",
        PrinterHealth.Error => "printer.error",
        PrinterHealth.Warning => "printer.warning",
        _ => null,
    };

    private sealed class MemberRow
    {
        public bool Enabled { get; set; }
        public bool Held { get; set; }
        public string Health { get; set; } = "unknown";
        public DateTimeOffset? CheckedAt { get; set; }
        public long NextCheckAt { get; set; }

        public PrinterHealth State => EnumText.Parse<PrinterHealth>(Health);
    }

    private sealed class Connection(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
