// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Core.Automation;

/// <summary>Themen der Automatik.</summary>
internal static class AutomationTopics
{
    /// <summary>Automatiken und Ausführungen.</summary>
    public const string Automations = "automation";
}

/// <summary>Eine Eingabe, wie eine Quelle sie abgibt.</summary>
internal sealed record Delivery
{
    /// <summary>Unverwechselbar, solange die Quelle die Eingabe noch einmal abgeben könnte.</summary>
    public required string Key { get; init; }

    /// <summary>Womit die Quelle ihre Eingabe wiederfindet: Arbeitsdatei, Schlüssel der Zeile, Nummer der Mail.</summary>
    public string? SourceRef { get; init; }

    public byte[] Bytes { get; init; } = [];
    public string? Name { get; init; }
    public string? Sender { get; init; }
    public string? Subject { get; init; }
    public IReadOnlyDictionary<string, string>? Extra { get; init; }

    /// <summary>Schlüssel, den der Absender selbst vergeben hat; gilt auch, wenn gleiche Eingaben sonst wieder gedruckt werden.</summary>
    public string? SenderKey { get; init; }

    /// <summary>Gleicher Inhalt ist keine Wiederholung, z. B. bei Terminen.</summary>
    public bool IgnoreContent { get; init; }

    /// <summary>Schon beim Annehmen gescheitert, z. B. zu groß.</summary>
    public ApiException? Error { get; init; }
}

/// <summary>Umgang mit Eingaben, die noch einmal kommen.</summary>
/// <param name="Handling">Drucken oder überspringen.</param>
/// <param name="Hours">So lange gilt eine gleiche Eingabe als Wiederholung.</param>
internal sealed record RepeatRule(RepeatHandling Handling, int Hours)
{
    /// <summary>Angaben neben dem Inhalt, die auf das Etikett kommen oder darüber entscheiden; unterscheiden sie sich, ist es keine Wiederholung.</summary>
    public IReadOnlyList<string> Facts { get; init; } = [];

    /// <summary>Welche Angaben des Servers eine Automatik so benutzt. Der Auftragsname zählt nicht, er ändert am Druck nichts.</summary>
    public static IReadOnlyList<string> UsedFacts(AutomationDefinition definition)
    {
        var used = definition.Steps.SelectMany(s => s.Conditions.Select(c => c.Field).Concat(new[] { s.Template, s.Printer, s.Quantity, s.Copies }.Concat(s.Values.Values).OfType<ValueRule>().SelectMany(FieldsOf))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. new[] { SystemFields.File, SystemFields.Sender, SystemFields.Subject }.Where(used.Contains)];
    }

    private static IEnumerable<string> FieldsOf(ValueRule rule)
    {
        try
        {
            return rule.Kind switch { ValueKind.Field => [rule.Source.Trim()], ValueKind.Formula => FieldFormula.Parse(rule.Source).Fields, _ => FieldText.Fields(rule.Source) };
        }
        catch (FormatException)
        {
            return []; // Aktiv wird nur, was sich lesen lässt.
        }
    }

    /// <summary>
    /// Kennzeichen einer Eingabe: ihr Inhalt, alle Angaben aus der Adresse und die benutzten Angaben. Vor jedem Teil steht seine Länge, damit
    /// verschiedene Aufteilungen nie dasselbe ergeben.
    /// </summary>
    public string KeyOf(Delivery delivery)
    {
        var parts = (delivery.Extra ?? new Dictionary<string, string>()).Select(e => (Name: "?" + e.Key.ToLowerInvariant(), e.Value))
            .Concat(Facts.Select(f => (Name: f, Value: (f == SystemFields.File ? delivery.Name : f == SystemFields.Sender ? delivery.Sender : delivery.Subject) ?? ""))).OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
        if (parts.Count == 0) return RunStore.ContentKeyOf(delivery.Bytes);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(delivery.Bytes);
        foreach (var (name, value) in parts)
        {
            Add(Encoding.UTF8.GetBytes(name));
            Add(Encoding.UTF8.GetBytes(value));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());

        void Add(byte[] bytes)
        {
            hash.AppendData(BitConverter.GetBytes((long)bytes.Length));
            hash.AppendData(bytes);
        }
    }
}

/// <summary>Angenommene Eingabe.</summary>
/// <param name="RunId">Ausführung.</param>
/// <param name="Known">Es gab sie schon; <paramref name="RunId"/> ist die frühere.</param>
/// <param name="OriginalId">Frühere Ausführung mit demselben Inhalt.</param>
internal sealed record Accepted(string RunId, bool Known, string? OriginalId);

/// <summary>Zeile einer Ausführung.</summary>
internal sealed record RunRow
{
    public string Id { get; set; } = "";
    public string AutomationId { get; set; } = "";
    public string? AutomationName { get; set; }
    public long Number { get; set; }
    public string State { get; set; } = "";
    public bool IsOpen { get; set; }
    public bool Trial { get; set; }
    public string DeliveryKey { get; set; } = "";
    public string? SourceRef { get; set; }
    public bool Acknowledged { get; set; }
    public string? ContentKey { get; set; }
    public string? OriginalId { get; set; }
    public string? RepeatOf { get; set; }
    public string? RequestedBy { get; set; }
    public string? InputSha256 { get; set; }
    public long InputSize { get; set; }
    public string? InputName { get; set; }
    public string? Sender { get; set; }
    public string? Subject { get; set; }
    public string? Extra { get; set; }
    public int? Definition { get; set; }
    public string? RunAs { get; set; }
    public string? PlanSha256 { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public int Records { get; set; }
    public int Skipped { get; set; }
    public int Jobs { get; set; }
    public int Accepted { get; set; }
    public long Labels { get; set; }
    public long Printed { get; set; }
    public string? Error { get; set; }

    /// <summary>So oft begann das Lesen, ohne zu einem Ergebnis zu kommen; mehr als eins heißt, dass der Server dabei ausfiel.</summary>
    public int Begun { get; set; }

    public RunState RunState => EnumText.Parse<RunState>(State);

    public RunItem ToItem(bool values)
    {
        var item = new RunItem
        {
            Id = Id, Automation = new NamedRef(AutomationId, AutomationName ?? ""), Number = Number, State = RunState, Trial = Trial, InputName = InputName, InputSize = InputSize, Sender = Sender, ReceivedAt = ReceivedAt, StartedAt = StartedAt,
            FinishedAt = FinishedAt, Attempts = Attempts, NextAttemptAt = RunState == RunState.Queued && Attempts > 0 ? NextAttemptAt : null, Records = Records, Skipped = Skipped, Jobs = Jobs, Labels = Labels, Printed = Printed,
            Error = SetzereiJson.Read<RunError>(Error), OriginalId = OriginalId, RepeatOf = RepeatOf, RequestedBy = PrincipalRef.FromColumn(RequestedBy),
        };
        return values ? item : item with { InputName = null, Sender = null, Error = item.Error?.WithoutValues() };
    }
}

/// <summary>Zeile eines Druckauftrags.</summary>
internal sealed record RunJobRow
{
    public string RunId { get; set; } = "";
    public int Number { get; set; }
    public int Step { get; set; }
    public int FirstRecord { get; set; }
    public string State { get; set; } = "";
    public string TemplateId { get; set; } = "";
    public string TemplateName { get; set; } = "";
    public string? PrinterId { get; set; }
    public string? PrinterName { get; set; }
    public int Labels { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public string? JobId { get; set; }
    public string? Error { get; set; }

    /// <summary>Ändert sich von selbst nicht mehr.</summary>
    public bool IsSettled => State is "sent" or "printed" or "unclear" or "failed" or "canceled" or "checked";
}

/// <summary>Zeile einer Rückmeldung.</summary>
internal sealed record ReplyRow
{
    public string RunId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string State { get; set; } = "";
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Error { get; set; }
}

/// <summary>Arten von Rückmeldungen.</summary>
internal static class ReplyKinds
{
    public const string Source = "source", File = "file", Database = "database", Webhook = "webhook", Log = "log";
}

/// <summary>Was mit einer Eingabe herauskam.</summary>
internal sealed record Outcome(RunState State, long Printed, RunError? Error);

/// <summary>Speichert Ausführungen. Alles, was den Druck höchstens einmal macht, steht hier in Transaktionen.</summary>
internal sealed class RunStore(Db db, WriteBatcher batch, IContentStore content, IEventHub events, IEventLog eventLog, Clock clock)
{
    /// <summary>So viele Eingaben je Automatik dürfen warten.</summary>
    public const int MaxWaiting = 10_000;

    /// <summary>Jetzt.</summary>
    public DateTimeOffset Now => clock.Now;

    /// <summary>Prüfsumme einer Eingabe.</summary>
    public static string ContentKeyOf(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>
    /// Nimmt Eingaben an, alle oder keine. Dieselbe Abgabe (<see cref="Delivery.Key"/>) gibt es nur einmal; gleicher Inhalt wird als Wiederholung
    /// vermerkt und nicht gedruckt, wenn die Automatik es so will.
    /// </summary>
    /// <param name="automationId">Automatik.</param>
    /// <param name="repeats">Umgang mit gleichen Eingaben.</param>
    /// <param name="deliveries">Eingaben in ihrer Reihenfolge.</param>
    /// <param name="also">Gehört in dieselbe Transaktion, z. B. der Merker der Datenbank.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<IReadOnlyList<Accepted>> AddAsync(string automationId, RepeatRule repeats, IReadOnlyList<Delivery> deliveries, Func<DbTx, Task>? also = null, CancellationToken ct = default)
    {
        var prepared = deliveries.Select(d => d.Bytes.Length == 0 ? null : content.Prepare(d.Bytes)).ToList();
        return await batch.WriteAsync(async tx =>
        {
            var now = clock.Now;
            // Zuerst die Zeile der Automatik: Sie reiht gleichzeitige Eingaben hintereinander, sodass die Suche nach Wiederholungen nichts übersieht.
            var owner = await tx.FirstAsync<OwnerRow>("UPDATE automation_automations SET run_count = run_count + @count, last_run_at = @now WHERE id = @automationId AND enabled = 1 RETURNING run_count, trial",
                new { automationId, now, count = deliveries.Count }) ?? throw AutomationErrors.NotRunning.Error();
            var waiting = await tx.ScalarAsync<long>("SELECT COUNT(*) FROM automation_runs WHERE automation_id = @automationId AND is_open = 1", new { automationId });
            if (waiting + deliveries.Count > MaxWaiting) throw AutomationErrors.QueueFull.Error();
            var number = owner.RunCount - deliveries.Count;
            var result = new List<Accepted>();
            for (var i = 0; i < deliveries.Count; i++)
            {
                var d = deliveries[i];
                number++;
                if (await tx.FirstAsync<string>("SELECT id FROM automation_runs WHERE automation_id = @automationId AND delivery_key = @Key AND acknowledged = 0", new { automationId, d.Key }) is { } known)
                {
                    result.Add(new Accepted(known, true, null));
                    continue;
                }
                var contentKey = d.SenderKey is { } key ? "key:" + ContentKeyOf(Encoding.UTF8.GetBytes(key)) : d.IgnoreContent || d.Error is not null ? null : repeats.KeyOf(d);
                // Wiederholt ist nur, was gedruckt wurde, gerade gedruckt wird oder unklar ist. Angenommen genügt nicht: Ein abgebrochener Auftrag hat
                // kein Etikett gebracht, und die Eingabe darf noch einmal kommen.
                var original = contentKey is null || (d.SenderKey is null && repeats.Handling == RepeatHandling.Print) ? null : await tx.FirstAsync<string>(
                    """
                    SELECT r.id FROM automation_runs r
                    WHERE r.automation_id = @automationId AND r.content_key = @contentKey AND r.received_at > @since AND r.state <> 'duplicate' AND r.trial = @Trial
                        AND (r.is_open = 1 OR r.state = 'unclear' OR EXISTS (SELECT 1 FROM automation_run_jobs j WHERE j.run_id = r.id AND j.state NOT IN ('planned', 'skipped', 'checked', 'failed', 'canceled')))
                    ORDER BY r.number DESC LIMIT 1
                    """, new { automationId, contentKey, since = now.AddHours(-Math.Max(d.SenderKey is null ? 0 : 24, repeats.Hours)), owner.Trial });
                var state = original is not null ? RunState.Duplicate : d.Error is not null ? RunState.Failed : RunState.Queued;
                var sha = prepared[i] is { } bytes ? await content.PutAsync(tx, bytes) : null;
                var id = Ids.New();
                await tx.ExecuteAsync(
                    """
                    INSERT INTO automation_runs (id, automation_id, number, state, is_open, trial, delivery_key, source_ref, acknowledged, content_key, original_id, input_sha256, input_size, input_name, sender, subject, extra,
                        received_at, finished_at, attempts, next_attempt_at, records, skipped, jobs, accepted, labels, printed, error)
                    VALUES (@id, @automationId, @number, @state, @open, @Trial, @Key, @SourceRef, 0, @contentKey, @original, @sha, @size, @name, @sender, @subject, @extra,
                        @now, @finished, 0, @now, 0, 0, 0, 0, 0, 0, @error)
                    """, new
                    {
                        id, automationId, number, state = EnumText.Of(state), open = state == RunState.Queued, owner.Trial, d.Key, d.SourceRef, contentKey, original, sha, size = d.Bytes.LongLength, name = Cut(d.Name, 400), sender = Cut(d.Sender, 300),
                        subject = Cut(d.Subject, 400), extra = d.Extra is { Count: > 0 } ? SetzereiJson.Write(d.Extra) : null, now, finished = state == RunState.Queued ? (DateTimeOffset?)null : now, error = d.Error is null ? null : SetzereiJson.Write(RunError.Of(d.Error)),
                    });
                if (state != RunState.Queued)
                {
                    await AddReplyAsync(tx, id, ReplyKinds.Source, now);
                    if (state == RunState.Failed) await FailedAsync(tx, automationId, id, number, RunError.Of(d.Error!));
                }
                result.Add(new Accepted(id, false, original));
            }
            if (also is not null) await also(tx);
            if (result.Any(r => !r.Known)) Changed(tx, automationId, null);
            return (IReadOnlyList<Accepted>)result;
        }, ct);
    }

    /// <summary>Älteste wartende Ausführung.</summary>
    public Task<RunRow?> NextAsync(string automationId, CancellationToken ct) => db.ReadAsync(r => r.FirstAsync<RunRow>(
        "SELECT * FROM automation_runs WHERE automation_id = @automationId AND is_open = 1 AND state IN ('queued', 'running') ORDER BY number LIMIT 1", new { automationId }), ct);

    /// <summary>Vermerkt vor dem Lesen, dass es beginnt: Reißt eine Eingabe den Server mit, soll sie das nicht nach jedem Neustart wieder tun.</summary>
    public async Task BeginAsync(ILease lease, RunRow run, CancellationToken ct)
    {
        await batch.WriteAsync(async tx =>
        {
            await lease.AssertHeldAsync(tx);
            await tx.ExecuteAsync("UPDATE automation_runs SET begun = begun + 1 WHERE id = @Id AND is_open = 1", new { run.Id });
        }, ct);
        run.Begun++;
    }

    /// <summary>Der Server hält an, bevor das Lesen fertig war; dafür kann die Eingabe nichts.</summary>
    public Task InterruptedAsync(RunRow run, CancellationToken ct) => db.WriteAsync(tx => tx.ExecuteAsync("UPDATE automation_runs SET begun = begun - 1 WHERE id = @Id AND is_open = 1 AND begun > 0", new { run.Id }), ct);

    /// <summary>Hält den Plan fest, bevor der erste Auftrag eingereicht wird; das Einreichen gilt damit als begonnen.</summary>
    public async Task PlanAsync(ILease lease, RunRow run, PrintPlan plan, int definition, string runAs, bool trial, CancellationToken ct)
    {
        var prepared = content.Prepare(JsonSerializer.SerializeToUtf8Bytes(plan, SetzereiJson.Column));
        var begun = trial || plan.Jobs.Count == 0 ? 0 : 1;
        await batch.WriteAsync(async tx =>
        {
            await lease.AssertHeldAsync(tx);
            var now = clock.Now;
            await tx.ExecuteAsync("DELETE FROM automation_run_jobs WHERE run_id = @Id", new { run.Id });
            for (var i = 0; i < plan.Jobs.Count; i++)
            {
                var job = plan.Jobs[i];
                await tx.ExecuteAsync(
                    """
                    INSERT INTO automation_run_jobs (run_id, number, step, first_record, state, template_id, template_name, printer_id, printer_name, labels)
                    VALUES (@Id, @number, @step, @FirstRecord, @state, @templateId, @templateName, (SELECT id FROM printers WHERE id = @Printer), COALESCE((SELECT name FROM printers WHERE id = @Printer), @Printer), @labels)
                    """, new { run.Id, number = i + 1, step = job.Step + 1, job.FirstRecord, state = trial ? "checked" : "planned", templateId = job.Template.Id, templateName = job.Template.Name, job.Printer, labels = Labels(job) });
            }
            await tx.ExecuteOneAsync(
                """
                UPDATE automation_runs SET state = 'running', trial = @trial, plan_sha256 = @sha, definition = @definition, run_as = @runAs, started_at = @now, attempts = attempts + 1,
                    records = @records, skipped = @skipped, jobs = @jobs, labels = @labels, error = NULL, begun = @begun
                WHERE id = @Id AND is_open = 1
                """, new { sha = await content.PutAsync(tx, prepared), definition, runAs, now, trial, begun, records = plan.Records, skipped = plan.Skipped, jobs = plan.Jobs.Count, labels = plan.Jobs.Sum(j => (long)Labels(j)), run.Id });
            Changed(tx, run.AutomationId, run.Id);
        }, ct);
        run.State = EnumText.Of(RunState.Running);
        run.Trial = trial;
        run.Definition = definition;
        run.RunAs = runAs;
        run.StartedAt = clock.Now;
        run.Attempts++;
        run.Begun = begun;
        (run.Records, run.Skipped, run.Jobs) = (plan.Records, plan.Skipped, plan.Jobs.Count);
    }

    private static int Labels(PlannedJob job) => (int)Math.Min(int.MaxValue, (long)job.Labels * job.Copies);

    /// <summary>Plan einer angefangenen Ausführung.</summary>
    public async Task<PrintPlan?> PlanOfAsync(RunRow run, CancellationToken ct) =>
        run.PlanSha256 is { } sha && await content.GetAsync(sha, ct) is { } bytes ? JsonSerializer.Deserialize<PrintPlan>(bytes, SetzereiJson.Column) : null;

    /// <summary>Druckaufträge einer Ausführung.</summary>
    public Task<IReadOnlyList<RunJobRow>> JobsAsync(string runId, CancellationToken ct) =>
        db.ReadAsync(r => r.QueryAsync<RunJobRow>("SELECT * FROM automation_run_jobs WHERE run_id = @runId ORDER BY number", new { runId }), ct);

    /// <summary>
    /// Vermerkt angenommene Aufträge. Ihr Zustand kommt aus der Tabelle der Aufträge selbst: Bis hierher kann der Drucker schon fertig sein, und
    /// dessen Meldung fand noch keine Zeile.
    /// </summary>
    public Task SubmittedAsync(ILease lease, RunRow run, IReadOnlyList<(int Number, PrintJobInfo? Job, RunError? Error)> jobs, bool complete, CancellationToken ct) => batch.WriteAsync(async tx =>
    {
        await lease.AssertHeldAsync(tx);
        var now = clock.Now;
        foreach (var (number, job, error) in jobs)
        {
            if (job is null)
            {
                await tx.ExecuteAsync("UPDATE automation_run_jobs SET state = 'failed', error = @error WHERE run_id = @Id AND number = @number", new { run.Id, number, error = SetzereiJson.Write(error) });
                continue;
            }
            await tx.ExecuteAsync(
                """
                UPDATE automation_run_jobs SET job_id = @jobId, submitted_at = @now, printer_id = @printerId, printer_name = @printerName, labels = @Labels, state = COALESCE((SELECT state FROM print_jobs WHERE id = @jobId), @state)
                WHERE run_id = @Id AND number = @number
                """, new { run.Id, number, jobId = job.Id, now, printerId = job.Printer.Id, printerName = job.Printer.Name, job.Labels, state = EnumText.Of(job.State) });
        }
        await tx.ExecuteAsync("UPDATE automation_runs SET accepted = accepted + @accepted, state = @state, begun = begun * @keep WHERE id = @Id AND is_open = 1",
            new { accepted = jobs.Count(j => j.Job is not null), keep = complete ? 0 : 1, state = EnumText.Of(complete ? RunState.Printing : RunState.Running), run.Id });
        if (complete) Changed(tx, run.AutomationId, run.Id);
    }, ct);

    /// <summary>Verschiebt den nächsten Versuch; gedruckt ist noch nichts.</summary>
    public Task RetryAsync(ILease lease, RunRow run, RunError error, DateTimeOffset next, bool count, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await lease.AssertHeldAsync(tx);
        await tx.ExecuteAsync("UPDATE automation_runs SET state = CASE WHEN plan_sha256 IS NULL THEN 'queued' ELSE state END, attempts = attempts + @more, next_attempt_at = @next, error = @error, begun = 0 WHERE id = @Id AND is_open = 1",
            new { run.Id, more = count ? 1 : 0, next, error = SetzereiJson.Write(error) });
        Changed(tx, run.AutomationId, run.Id);
    }, ct);

    /// <summary>Ausführungen, deren Druckaufträge alle fertig sind.</summary>
    public Task<IReadOnlyList<RunRow>> ReadyAsync(string automationId, CancellationToken ct) => db.ReadAsync(r => r.QueryAsync<RunRow>(
        """
        SELECT r.* FROM automation_runs r
        WHERE r.automation_id = @automationId AND r.is_open = 1 AND r.state = 'printing'
            AND NOT EXISTS (SELECT 1 FROM automation_run_jobs j WHERE j.run_id = r.id AND j.state NOT IN ('sent', 'printed', 'unclear', 'failed', 'canceled', 'checked'))
        ORDER BY r.number LIMIT 50
        """, new { automationId }), ct);

    /// <summary>
    /// Aufträge, deren Meldung verloren ging: Ihr Zustand wird aus der Tabelle der Druckaufträge übernommen. Nur für den langsamen Takt.
    /// </summary>
    public Task ReconcileAsync(string automationId, CancellationToken ct) => db.WriteAsync(tx => tx.ExecuteAsync(
        """
        UPDATE automation_run_jobs SET state = COALESCE((SELECT p.state FROM print_jobs p WHERE p.id = automation_run_jobs.job_id), 'unclear')
        WHERE job_id IS NOT NULL AND state IN ('queued', 'held', 'waiting', 'sending') AND run_id IN (SELECT id FROM automation_runs WHERE automation_id = @automationId AND is_open = 1)
            AND state <> COALESCE((SELECT p.state FROM print_jobs p WHERE p.id = automation_run_jobs.job_id), 'unclear')
        """, new { automationId }), ct);

    /// <summary>Schließt eine Ausführung ab und bestellt die Rückmeldungen.</summary>
    public Task FinishAsync(ILease? lease, RunRow run, Outcome outcome, IReadOnlyList<string> replies, CancellationToken ct) => batch.WriteAsync(async tx =>
    {
        if (lease is not null) await lease.AssertHeldAsync(tx);
        await FinishAsync(tx, run, outcome, replies);
    }, ct);

    /// <summary>Wie <see cref="FinishAsync(ILease?, RunRow, Outcome, IReadOnlyList{string}, CancellationToken)"/> in einer laufenden Transaktion.</summary>
    public async Task FinishAsync(DbTx tx, RunRow run, Outcome outcome, IReadOnlyList<string> replies)
    {
        var now = clock.Now;
        var changed = await tx.ExecuteAsync(
            """
            UPDATE automation_runs SET state = @state, is_open = 0, finished_at = @now, started_at = COALESCE(started_at, @now), printed = @Printed, error = @error, acknowledged = @done, attempts = attempts + @more
            WHERE id = @Id AND is_open = 1
            """, new { state = EnumText.Of(outcome.State), now, outcome.Printed, error = outcome.Error is null ? null : SetzereiJson.Write(outcome.Error), done = !replies.Contains(ReplyKinds.Source), more = outcome.State == RunState.Failed && run.PlanSha256 is null && run.RunState != RunState.Running ? 1 : 0, run.Id });
        if (changed == 0) return; // inzwischen von Hand abgebrochen
        if (outcome.State is RunState.Failed or RunState.Unclear)
        {
            await tx.ExecuteAsync("UPDATE automation_run_jobs SET state = @state WHERE run_id = @Id AND job_id IS NULL AND state = 'planned'", new { run.Id, state = outcome.State == RunState.Failed ? "skipped" : "unclear" });
        }
        foreach (var kind in replies) await AddReplyAsync(tx, run.Id, kind, now);
        if (outcome.State is RunState.Failed or RunState.Unclear) await FailedAsync(tx, run.AutomationId, run.Id, run.Number, outcome.Error);
        Changed(tx, run.AutomationId, run.Id);
    }

    private static Task AddReplyAsync(DbTx tx, string runId, string kind, DateTimeOffset now) => tx.ExecuteAsync(
        "INSERT INTO automation_replies (run_id, kind, state, attempts, next_attempt_at) VALUES (@runId, @kind, 'pending', 0, @now) ON CONFLICT (run_id, kind) DO NOTHING", new { runId, kind, now });

    private async Task FailedAsync(DbTx tx, string automationId, string runId, long number, RunError? error)
    {
        var name = await tx.FirstAsync<string>("UPDATE automation_automations SET error_count = error_count + 1 WHERE id = @automationId RETURNING name", new { automationId });
        await eventLog.AppendAsync(tx, new OperationalEvent("automation", "trigger.failed", EventSeverity.Error)
        {
            // Ereignisse sieht auch, wer keine Eingaben sehen darf; das Ganze steht an der Ausführung.
            Origin = new NamedRef(automationId, name ?? ""), Error = error?.Summary(), Args = new Dictionary<string, object?> { ["name"] = name, ["number"] = number, ["run"] = runId },
        });
    }

    /// <summary>Fällige Rückmeldungen, je Ausführung in ihrer Reihenfolge.</summary>
    public Task<IReadOnlyList<ReplyRow>> DueRepliesAsync(string automationId, CancellationToken ct) => db.ReadAsync(r => r.QueryAsync<ReplyRow>(
        """
        SELECT p.* FROM automation_replies p JOIN automation_runs r ON r.id = p.run_id
        WHERE p.state = 'pending' AND p.next_attempt_at <= @now AND r.automation_id = @automationId ORDER BY r.number, p.kind LIMIT 100
        """, new { automationId, now = clock.Now }), ct);

    /// <summary>Ausführung nach Kennung.</summary>
    public Task<RunRow?> FindAsync(string runId, CancellationToken ct) => db.ReadAsync(r => r.FirstAsync<RunRow>("SELECT * FROM automation_runs WHERE id = @runId", new { runId }), ct);

    /// <summary>Weitere Ausführungen aus derselben Quelle, z. B. die übrigen Anhänge einer Mail.</summary>
    public Task<IReadOnlyList<RunRow>> SiblingsAsync(RunRow run, CancellationToken ct) => db.ReadAsync(r => r.QueryAsync<RunRow>(
        "SELECT * FROM automation_runs WHERE automation_id = @AutomationId AND source_ref = @SourceRef AND id <> @Id AND acknowledged = 0", new { run.AutomationId, run.SourceRef, run.Id }), ct);

    /// <summary>Hält den Ausgang einer Rückmeldung fest.</summary>
    /// <param name="lease">Alleinrecht.</param>
    /// <param name="run">Ausführung.</param>
    /// <param name="reply">Rückmeldung.</param>
    /// <param name="error">Fehler, sonst <c>null</c>.</param>
    /// <param name="next">Nächster Versuch; <c>null</c> = keiner mehr.</param>
    /// <param name="acknowledge">Die Quelle gibt diese Eingabe nicht noch einmal ab.</param>
    /// <param name="ct">Abbruch.</param>
    public Task RepliedAsync(ILease lease, RunRow run, ReplyRow reply, ApiException? error, DateTimeOffset? next, bool acknowledge, CancellationToken ct) => batch.WriteAsync(async tx =>
    {
        await lease.AssertHeldAsync(tx);
        var now = clock.Now;
        await tx.ExecuteAsync("UPDATE automation_replies SET state = @state, attempts = attempts + 1, next_attempt_at = @next, finished_at = @finished, error = @error WHERE run_id = @RunId AND kind = @Kind",
            new { state = error is null ? "done" : next is null ? "failed" : "pending", next = next ?? now, finished = next is null || error is null ? now : (DateTimeOffset?)null, error = error is null ? null : SetzereiJson.Write(RunError.Of(error)), reply.RunId, reply.Kind });
        if (acknowledge)
        {
            await tx.ExecuteAsync("UPDATE automation_runs SET acknowledged = 1 WHERE id = @Id", new { run.Id });
            // Erledigt sind damit auch die ursprüngliche Abgabe einer von Hand wiederholten Eingabe und die übrigen Anhänge derselben Mail.
            if (run.SourceRef is not null) await tx.ExecuteAsync("UPDATE automation_runs SET acknowledged = 1 WHERE automation_id = @AutomationId AND source_ref = @SourceRef AND is_open = 0", new { run.AutomationId, run.SourceRef });
        }
        // Die Quelle wird weiter versucht; nach dem fünften Mal soll es trotzdem jemand erfahren.
        if (error is not null && (next is null || (reply.Kind == ReplyKinds.Source && reply.Attempts == 4)))
        {
            var name = await tx.FirstAsync<string>("SELECT name FROM automation_automations WHERE id = @AutomationId", new { run.AutomationId });
            await eventLog.AppendAsync(tx, new OperationalEvent("automation", "trigger.replyFailed", EventSeverity.Error)
            {
                Origin = new NamedRef(run.AutomationId, name ?? ""), Error = RunError.WithoutValues(error.ToInfo()), Args = new Dictionary<string, object?> { ["name"] = name, ["number"] = run.Number, ["run"] = run.Id },
            });
        }
        if (error is not null) Changed(tx, run.AutomationId, run.Id);
    }, ct);

    /// <summary>Es wartet noch etwas oder eine Rückmeldung steht aus.</summary>
    public Task<bool> HasWorkAsync(string automationId, CancellationToken ct) => db.ReadAsync(async r => await r.ScalarAsync<long>(
        """
        SELECT (SELECT COUNT(*) FROM automation_runs WHERE automation_id = @automationId AND is_open = 1 AND state IN ('running', 'printing'))
            + (SELECT COUNT(*) FROM automation_replies p JOIN automation_runs r ON r.id = p.run_id WHERE p.state = 'pending' AND r.automation_id = @automationId)
        """, new { automationId }) > 0, ct);

    /// <summary>
    /// Offene und noch nicht quittierte Abgaben: ihre Schlüssel und ihre Verweise in die Quelle. Wer eine Quelle liest, holt sie <b>vor</b> dem Lesen und
    /// übergeht sie danach: Während des Lesens kann die Quelle eine Abgabe als erledigt kennzeichnen und die Ausführung quittiert werden. Der gelesene
    /// Stand bietet sie dann noch an, die Datenbank kennt sie nicht mehr als offen, und sie würde ein zweites Mal gedruckt.
    /// </summary>
    public async Task<(HashSet<string> Keys, HashSet<string> References)> OpenDeliveriesAsync(string automationId, CancellationToken ct)
    {
        var rows = await db.ReadAsync(r => r.QueryAsync<OpenRow>("SELECT delivery_key, source_ref FROM automation_runs WHERE automation_id = @automationId AND acknowledged = 0", new { automationId }), ct);
        return ([.. rows.Select(r => r.DeliveryKey).OfType<string>()], [.. rows.Select(r => r.SourceRef).OfType<string>()]);
    }

    private sealed class OpenRow
    {
        public string? DeliveryKey { get; set; }
        public string? SourceRef { get; set; }
    }

    /// <summary>Fehler, bei denen die Quelle wartet, bis die Zeile gekennzeichnet ist.</summary>
    public static bool HoldsRows(string code) => code == AutomationErrors.RowNotFound.Code || code == AutomationErrors.KeyNotUnique.Code;

    /// <summary>Fehler einer gedruckten Zeile, die sich nicht kennzeichnen oder löschen lässt; <c>null</c>, wenn es keine gibt.</summary>
    public async Task<ApiException?> UnsettledRowAsync(string automationId, CancellationToken ct)
    {
        var errors = await db.ReadAsync(r => r.QueryAsync<string>(
            """
            SELECT p.error FROM automation_replies p JOIN automation_runs r ON r.id = p.run_id
            WHERE p.state = 'pending' AND p.kind = 'source' AND p.error IS NOT NULL AND r.automation_id = @automationId ORDER BY r.number LIMIT 100
            """, new { automationId }), ct);
        return errors.Select(e => SetzereiJson.Read<RunError>(e)?.Error).FirstOrDefault(e => e is not null && HoldsRows(e.Code)) is { } error ? new ApiException(422, error.Code, error.Key, error.Args) : null;
    }

    /// <summary>Kleine Änderung im gemeinsamen Schreibvorgang.</summary>
    public Task WriteAsync(Func<DbTx, Task> write, CancellationToken ct) => batch.WriteAsync(write, ct);

    /// <summary>Zahl der offenen Ausführungen.</summary>
    public Task<long> OpenAsync(string automationId, CancellationToken ct) =>
        db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM automation_runs WHERE automation_id = @automationId AND is_open = 1 AND state <> 'printing'", new { automationId }), ct);

    /// <summary>Meldet eine Änderung an Oberflächen und an die Knoten.</summary>
    public void Changed(DbTx tx, string automationId, string? runId) => events.PublishAfter(tx, AutomationTopics.Automations, new { id = automationId, run = runId });

    private static string? Cut(string? text, int max) => text?.Length > max ? text[..max] : text;

    private sealed class OwnerRow
    {
        public long RunCount { get; set; }
        public bool Trial { get; set; }
    }
}
