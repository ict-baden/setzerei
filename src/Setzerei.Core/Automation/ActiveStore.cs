// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Automation;

/// <summary>Aktiver Stand einer Automatik, wie ihn die Ausführung braucht.</summary>
internal sealed record ActiveAutomation
{
    public required string Id { get; init; }

    /// <summary>Aktueller Name; ein Umbenennen ändert ihn, ohne die Arbeit zu unterbrechen.</summary>
    public required string Name { get; set; }

    public required bool Enabled { get; init; }
    public required bool Trial { get; init; }
    public required int Number { get; init; }
    public required AutomationDefinition Definition { get; init; }

    /// <summary>Kennwort des Postfachs, verschlüsselt.</summary>
    public string? Password { get; init; }

    public string? KeyHash { get; init; }

    /// <summary>Vorheriger Schlüssel des HTTP-Eingangs; er gilt noch bis <see cref="OldKeyUntil"/>.</summary>
    public string? OldKeyHash { get; init; }

    public DateTimeOffset? OldKeyUntil { get; init; }
    public DateTimeOffset? KeyUsedAt { get; init; }
    public DateTimeOffset? OldKeyUsedAt { get; init; }

    public NamedRef Ref => new(Id, Name);

    public RepeatRule Repeats => new(Definition.Repeats, Definition.RepeatHours) { Facts = RepeatRule.UsedFacts(Definition) };
}

/// <summary>Liest aktive Stände und führt Buch über Störungen der Quellen.</summary>
internal sealed class ActiveStore(Db db, IEventHub events, IEventLog eventLog, Clock clock)
{
    /// <summary>Verwendungszweck der Verschlüsselung des Postfachkennworts.</summary>
    public const string PasswordPurpose = "automation.mailbox";

    private const string Columns = "id, name, enabled, trial, active, active_number, active_password, key_hash, old_key_hash, old_key_until, key_used_at, old_key_used_at";

    /// <summary>Erst eine Störung, die so lange dauert, ist ein Ereignis; ein kurzer Aussetzer des Netzes nicht.</summary>
    private static readonly TimeSpan TellAfter = TimeSpan.FromMinutes(1);

    /// <summary>Frühere Stände ändern sich nie.</summary>
    private readonly ConcurrentDictionary<(string Id, int Number), AutomationDefinition> _versions = new();

    /// <summary>So lange ruht eine Automatik, die gerade gelöscht wird; fiel der Server dabei aus, geht es danach weiter wie zuvor.</summary>
    private static readonly TimeSpan Deleting = TimeSpan.FromMinutes(5);

    /// <summary>Laufende Automatiken und angehaltene, bei denen noch etwas zu Ende zu bringen ist.</summary>
    public async Task<IReadOnlyList<ActiveAutomation>> WithWorkAsync(CancellationToken ct) => [.. (await db.ReadAsync(r => r.QueryAsync<Row>(
        $"""
        SELECT {Columns} FROM automation_automations a
        WHERE active IS NOT NULL AND (deleting_since IS NULL OR enabled = 1 OR deleting_since < @old) AND (enabled = 1
            OR EXISTS (SELECT 1 FROM automation_runs r WHERE r.automation_id = a.id AND r.is_open = 1 AND r.state IN ('running', 'printing'))
            OR EXISTS (SELECT 1 FROM automation_replies p JOIN automation_runs r ON r.id = p.run_id WHERE p.state = 'pending' AND r.automation_id = a.id))
        ORDER BY id
        """, new { old = clock.Now - Deleting }), ct)).Select(Map)];

    /// <summary>Automatik nach Kennung; <c>null</c>, wenn es sie nicht gibt oder sie nie aktiviert wurde.</summary>
    public async Task<ActiveAutomation?> FindAsync(string id, CancellationToken ct) =>
        await db.ReadAsync(r => r.FirstAsync<Row>($"SELECT {Columns} FROM automation_automations WHERE id = @id AND active IS NOT NULL", new { id }), ct) is { } row ? Map(row) : null;

    /// <summary>
    /// Läuft die Automatik noch mit genau diesem Stand? Vom Anhalten oder einem neuen Stand erfährt der Ablauf erst einen Moment später; wer das
    /// fragt, bevor er etwas Neues beginnt, tut nach dem Anhalten nichts mehr.
    /// </summary>
    public async Task<bool> IsCurrentAsync(ActiveAutomation automation, CancellationToken ct) => await db.ReadAsync(r => r.ScalarAsync<long>(
        "SELECT COUNT(*) FROM automation_automations WHERE id = @Id AND enabled = 1 AND active_number = @Number AND trial = @Trial", new { automation.Id, automation.Number, automation.Trial }), ct) > 0;

    /// <summary>Stand, mit dem eine Ausführung lief.</summary>
    public async Task<AutomationDefinition> DefinitionAsync(ActiveAutomation automation, int? number, CancellationToken ct)
    {
        if (number is not { } n || n == automation.Number) return automation.Definition;
        if (_versions.TryGetValue((automation.Id, n), out var known)) return known;
        var json = await db.ReadAsync(r => r.FirstAsync<string>("SELECT definition FROM automation_versions WHERE automation_id = @Id AND number = @n", new { automation.Id, n }), ct);
        if (SetzereiJson.Read<AutomationDefinition>(json) is not { } definition) return automation.Definition;
        if (_versions.Count > 1000) _versions.Clear();
        return _versions[(automation.Id, n)] = definition;
    }

    /// <summary>Vermerkt, dass ein Schlüssel benutzt wurde; einmal je Minute genügt.</summary>
    public async Task KeyUsedAsync(ActiveAutomation automation, bool old, CancellationToken ct)
    {
        var now = clock.Now;
        if ((old ? automation.OldKeyUsedAt : automation.KeyUsedAt) is { } last && now - last < TimeSpan.FromMinutes(1)) return;
        await db.WriteAsync(tx => old ? tx.ExecuteAsync("UPDATE automation_automations SET old_key_used_at = @now WHERE id = @Id AND old_key_hash = @OldKeyHash", new { now, automation.Id, automation.OldKeyHash })
            : tx.ExecuteAsync("UPDATE automation_automations SET key_used_at = @now WHERE id = @Id AND key_hash = @KeyHash", new { now, automation.Id, automation.KeyHash }), ct);
    }

    /// <summary>Merker der Quelle.</summary>
    public Task<string?> BookmarkAsync(string id, CancellationToken ct) => db.ReadAsync(r => r.FirstAsync<string>("SELECT bookmark FROM automation_automations WHERE id = @id", new { id }), ct);

    /// <summary>Setzt den Merker.</summary>
    public static Task SetBookmarkAsync(DbTx tx, string id, string bookmark) => tx.ExecuteAsync("UPDATE automation_automations SET bookmark = @bookmark WHERE id = @id", new { id, bookmark });

    /// <summary>Vermerkt, dass die Quelle gerade nicht erreichbar ist oder das Konto fehlt.</summary>
    public Task ProblemAsync(ActiveAutomation automation, ApiException error, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        var now = clock.Now;
        var row = await tx.FirstAsync<ProblemRow>("SELECT problem, problem_at, problem_told FROM automation_automations WHERE id = @Id AND enabled = 1", new { automation.Id });
        if (row is null) return;
        var json = SetzereiJson.Write(error.ToInfo());
        var tell = !row.ProblemTold && row.ProblemAt is { } since && now - since >= TellAfter;
        if (row.Problem == json && !tell) return;
        await tx.ExecuteAsync("UPDATE automation_automations SET problem = @json, problem_at = COALESCE(problem_at, @now), problem_told = CASE WHEN @tell = 1 THEN 1 ELSE problem_told END WHERE id = @Id",
            new { json, now, tell, automation.Id });
        if (tell) await eventLog.AppendAsync(tx, Event(automation.Ref, "trigger.stopped", EventSeverity.Error) with { Error = RunError.WithoutValues(error.ToInfo()) });
        events.PublishAfter(tx, AutomationTopics.Automations, new { id = automation.Id });
    }, ct);

    /// <summary>Die Quelle ist wieder erreichbar.</summary>
    public Task RecoveredAsync(ActiveAutomation automation, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        if (await ClearProblemAsync(tx, automation.Ref)) events.PublishAfter(tx, AutomationTopics.Automations, new { id = automation.Id });
    }, ct);

    /// <summary>Entfernt den Vermerk; war die Störung gemeldet, wird auch ihr Ende gemeldet, damit keine Warnung stehen bleibt.</summary>
    public async Task<bool> ClearProblemAsync(DbTx tx, NamedRef automation)
    {
        var told = await tx.FirstAsync<ProblemRow>("SELECT problem, problem_at, problem_told FROM automation_automations WHERE id = @Id AND problem IS NOT NULL", new { automation.Id });
        if (told is null) return false;
        await tx.ExecuteAsync("UPDATE automation_automations SET problem = NULL, problem_at = NULL, problem_told = 0 WHERE id = @Id", new { automation.Id });
        if (told.ProblemTold) await eventLog.AppendAsync(tx, Event(automation, "trigger.recovered", EventSeverity.Info) with { Resolved = true });
        return true;
    }

    private static OperationalEvent Event(NamedRef automation, string type, EventSeverity severity) => new("automation", type, severity)
    {
        Origin = automation, Args = new Dictionary<string, object?> { ["name"] = automation.Name }, ConditionKey = $"automation.stopped:{automation.Id}",
    };

    private static ActiveAutomation Map(Row row) => new()
    {
        Id = row.Id, Name = row.Name, Enabled = row.Enabled, Trial = row.Trial, Number = row.ActiveNumber, Definition = SetzereiJson.Read<AutomationDefinition>(row.Active) ?? new AutomationDefinition(), Password = row.ActivePassword, KeyHash = row.KeyHash,
        OldKeyHash = row.OldKeyHash, OldKeyUntil = row.OldKeyUntil, KeyUsedAt = row.KeyUsedAt, OldKeyUsedAt = row.OldKeyUsedAt,
    };

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Enabled { get; set; }
        public bool Trial { get; set; }
        public string? Active { get; set; }
        public int ActiveNumber { get; set; }
        public string? ActivePassword { get; set; }
        public string? KeyHash { get; set; }
        public string? OldKeyHash { get; set; }
        public DateTimeOffset? OldKeyUntil { get; set; }
        public DateTimeOffset? KeyUsedAt { get; set; }
        public DateTimeOffset? OldKeyUsedAt { get; set; }
    }

    private sealed class ProblemRow
    {
        public string? Problem { get; set; }
        public DateTimeOffset? ProblemAt { get; set; }
        public bool ProblemTold { get; set; }
    }
}
