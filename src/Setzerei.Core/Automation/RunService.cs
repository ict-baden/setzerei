// SPDX-License-Identifier: MIT
using System.Text;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Automation;

/// <summary>Ausführungen ansehen, wiederholen und abbrechen.</summary>
internal sealed class RunService(Db db, RunStore runs, IContentStore content, IAuditLog audit, Clock clock)
{
    private const int MaxText = 20_000;
    private const int MaxJobs = 200;
    private const int MaxValues = 20;

    private static readonly ListDefinition Runs = new ListDefinition("r.*, a.name AS automation_name", "automation_runs r JOIN automation_automations a ON a.id = r.automation_id", "r.id")
        .Token("automation", "r.automation_id", sortable: false).Token("state", "r.state", sortable: true).Text("input", "COALESCE(r.input_name, '')", sortable: false).Text("sender", "COALESCE(r.sender, '')", sortable: false)
        .Number("number", "r.number").Number("labels", "r.printed").Flag("trial", "r.trial").Time("receivedAt", "r.received_at").Time("finishedAt", "r.finished_at", nullable: true)
        .DefaultSort("-receivedAt");

    /// <summary>Wie <see cref="Runs"/>, dazu Suche in Angaben aus der Eingabe; nur für die, die sie sehen dürfen.</summary>
    private static readonly ListDefinition RunsWithInput = new ListDefinition("r.*, a.name AS automation_name", "automation_runs r JOIN automation_automations a ON a.id = r.automation_id", "r.id")
        .Token("automation", "r.automation_id", sortable: false).Token("state", "r.state", sortable: true).Text("input", "COALESCE(r.input_name, '')", sortable: false).Text("sender", "COALESCE(r.sender, '')", sortable: false)
        .Number("number", "r.number").Number("labels", "r.printed").Flag("trial", "r.trial").Time("receivedAt", "r.received_at").Time("finishedAt", "r.finished_at", nullable: true)
        .Search("COALESCE(r.input_name, '')", "COALESCE(r.sender, '')", "COALESCE(r.subject, '')").DefaultSort("-receivedAt");

    /// <summary>Eingaben können Namen und Anschriften enthalten; die Zahlen dazu sieht jeder, der Automatiken sieht.</summary>
    internal static bool SeesInput(IAccess access) => access.Has(Permissions.AutomationManage) || access.Has(Permissions.HistoryViewValues);

    public async Task<Page<RunItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationView);
        var values = SeesInput(access);
        // Auch das Filtern nach einem verborgenen Wert verriete ihn.
        if (!values && query.Filters.Any(f => f.Field is "input" or "sender")) access.Require(Permissions.HistoryViewValues);
        return (await db.ReadAsync(r => (values ? RunsWithInput : Runs).PageAsync<RunRow>(r, query), ct)).Select(r => r.ToItem(values));
    }

    public async Task<RunDetail> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationView);
        var run = await FindAsync(id, ct);
        var values = SeesInput(access);
        var (jobs, replies) = await db.ReadAsync(async r => (
            await r.QueryAsync<RunJobRow>($"SELECT * FROM automation_run_jobs WHERE run_id = @id ORDER BY number LIMIT {MaxJobs}", new { id }), await r.QueryAsync<ReplyRow>("SELECT * FROM automation_replies WHERE run_id = @id ORDER BY kind", new { id })), ct);
        var plan = values ? await runs.PlanOfAsync(run, ct) : null;
        var text = values && run.InputSha256 is { } sha && await content.GetAsync(sha, ct) is { } bytes ? Text(bytes) : null;
        var item = run.ToItem(values);
        return new RunDetail
        {
            Id = item.Id, Automation = item.Automation, Number = item.Number, State = item.State, Trial = item.Trial, InputName = item.InputName, InputSize = item.InputSize, Sender = item.Sender, ReceivedAt = item.ReceivedAt, StartedAt = item.StartedAt,
            FinishedAt = item.FinishedAt, Attempts = item.Attempts, NextAttemptAt = item.NextAttemptAt, Records = item.Records, Skipped = item.Skipped, Jobs = item.Jobs, Labels = item.Labels, Printed = item.Printed, Error = item.Error, OriginalId = item.OriginalId,
            RepeatOf = item.RepeatOf, RequestedBy = item.RequestedBy,
            Subject = values ? run.Subject : null, Definition = run.Definition, RunAs = await RunAsAsync(run, ct),
            JobList = [.. jobs.Select(j => new RunJob
            {
                Number = j.Number, Step = j.Step, FirstRecord = j.FirstRecord, State = j.State, Template = new NamedRef(j.TemplateId, j.TemplateName), Printer = j.PrinterName is null ? null : new NamedRef(j.PrinterId ?? "", j.PrinterName), Labels = j.Labels, JobId = j.JobId,
                Error = Visible(j.Error), Values = plan?.Jobs.ElementAtOrDefault(j.Number - 1)?.Records.Take(MaxValues).ToList(),
            })],
            Replies = [.. replies.Select(r => new RunReply(r.Kind, r.State, r.Attempts, r.FinishedAt, Visible(r.Error)))],
            InputAvailable = values && (run.InputSha256 is not null || run.InputSize == 0), InputText = text, CanRepeat = !run.IsOpen && (run.InputSha256 is not null || run.InputSize == 0) && run.RunState != RunState.Duplicate, CanCancel = run.RunState == RunState.Queued,
        };

        RunError? Visible(string? json) => SetzereiJson.Read<RunError>(json) is { } error ? values ? error : error.WithoutValues() : null;
    }

    /// <summary>Eingabe zum Herunterladen.</summary>
    public async Task<(string Name, byte[] Bytes)> InputAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationView);
        if (!SeesInput(access)) access.Require(Permissions.HistoryViewValues);
        var run = await FindAsync(id, ct);
        var bytes = run.InputSha256 is { } sha ? await content.GetAsync(sha, ct) : null;
        return (ServerFolders.SafeName(run.InputName ?? $"{run.Number}.txt"), bytes ?? throw AutomationErrors.InputGone.Error());
    }

    /// <summary>
    /// Verarbeitet eine Eingabe noch einmal, mit dem heutigen aktiven Stand. Es entsteht eine neue Ausführung; die Prüfung auf Wiederholungen gilt
    /// nicht, weil ein Mensch es ausdrücklich will.
    /// </summary>
    public async Task<RunItem> RepeatAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationControl);
        var newId = Ids.New();
        await db.WriteAsync(async tx =>
        {
            var old = await tx.FirstAsync<RunRow>("SELECT r.*, a.name AS automation_name FROM automation_runs r JOIN automation_automations a ON a.id = r.automation_id WHERE r.id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
            if (old.IsOpen) throw AutomationErrors.WrongState.With(("state", old.State));
            if (old.InputSha256 is null && old.InputSize > 0) throw AutomationErrors.InputGone.Error();
            var number = await tx.FirstAsync<long?>("UPDATE automation_automations SET run_count = run_count + 1, last_run_at = @now WHERE id = @AutomationId AND enabled = 1 RETURNING run_count", new { old.AutomationId, now = clock.Now }) ?? throw AutomationErrors.NotRunning.Error();
            var trial = await tx.ScalarAsync<bool>("SELECT trial FROM automation_automations WHERE id = @AutomationId", new { old.AutomationId });
            await tx.ExecuteAsync(
                """
                INSERT INTO automation_runs (id, automation_id, number, state, is_open, trial, delivery_key, source_ref, acknowledged, content_key, repeat_of, requested_by, input_sha256, input_size, input_name, sender, subject, extra,
                    received_at, attempts, next_attempt_at, records, skipped, jobs, accepted, labels, printed)
                VALUES (@newId, @AutomationId, @number, 'queued', 1, @trial, @key, @SourceRef, 0, @ContentKey, @Id, @by, @InputSha256, @InputSize, @InputName, @Sender, @Subject, @Extra, @now, 0, @now, 0, 0, 0, 0, 0, 0)
                """, new
                {
                    newId, old.AutomationId, number, trial, key = $"repeat:{newId}", old.SourceRef, old.ContentKey, old.Id, by = access.Actor.ToRef().ToColumn(), old.InputSha256, old.InputSize, old.InputName, old.Sender, old.Subject, old.Extra, now = clock.Now,
                });
            await RecordAsync(tx, access, "run.repeated", old, new { run = old.Id, number = old.Number, repeat = newId });
            runs.Changed(tx, old.AutomationId, newId);
        }, ct);
        return (await FindAsync(newId, ct)).ToItem(SeesInput(access));
    }

    /// <summary>Bricht eine wartende Ausführung ab. Gedruckt ist noch nichts; die Eingabe gilt für die Quelle als gescheitert.</summary>
    public async Task CancelAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationControl);
        await db.WriteAsync(async tx =>
        {
            var run = await tx.FirstAsync<RunRow>("SELECT r.*, a.name AS automation_name FROM automation_runs r JOIN automation_automations a ON a.id = r.automation_id WHERE r.id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
            // Bedingt in einer Anweisung: Nimmt der Verarbeiter sie im selben Augenblick, gewinnt genau einer.
            if (await tx.ExecuteAsync("UPDATE automation_runs SET attempts = attempts WHERE id = @id AND state = 'queued' AND plan_sha256 IS NULL", new { id }) == 0) throw AutomationErrors.WrongState.With(("state", run.State));
            var definition = SetzereiJson.Read<AutomationDefinition>(await tx.FirstAsync<string>("SELECT active FROM automation_automations WHERE id = @AutomationId", new { run.AutomationId })) ?? new AutomationDefinition();
            await runs.FinishAsync(tx, run, new Outcome(RunState.Canceled, 0, null), Runner.Replies(definition, run, RunState.Canceled));
            await RecordAsync(tx, access, "run.canceled", run, new { run = run.Id, number = run.Number });
        }, ct);
    }

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationControl);
        return action switch
        {
            "repeat" => BulkResult.RunAsync(ids, id => RepeatAsync(access, id, ct)),
            "cancel" => BulkResult.RunAsync(ids, id => CancelAsync(access, id, ct)),
            _ => throw BulkInput.UnknownAction(),
        };
    }

    private Task RecordAsync(DbTx tx, IAccess access, string action, RunRow run, object details) =>
        audit.AppendAsync(tx, access.Actor, new AuditEntry("automation", action) { Target = new AuditTarget("automation", run.AutomationId, run.AutomationName), Details = details });

    private async Task<RunRow> FindAsync(string id, CancellationToken ct) =>
        await db.ReadAsync(r => r.FirstAsync<RunRow>("SELECT r.*, a.name AS automation_name FROM automation_runs r JOIN automation_automations a ON a.id = r.automation_id WHERE r.id = @id", new { id }), ct) ?? throw CommonErrors.NotFound.Error();

    private async Task<PrincipalRef?> RunAsAsync(RunRow run, CancellationToken ct)
    {
        if (SetzereiJson.Read<RunAsAccount>(run.RunAs) is not { } account) return null;
        var name = await db.ReadAsync(r => r.FirstAsync<string>(account.Kind == PrincipalKind.User ? "SELECT display_name FROM security_users WHERE id = @Id" : "SELECT name FROM security_api_clients WHERE id = @Id", new { account.Id }), ct);
        return new PrincipalRef(account.Id, name ?? account.Id, account.Kind == PrincipalKind.User ? ActorKind.User : ActorKind.ApiClient);
    }

    /// <summary>Lesbarer Anfang; Steuerzeichen werden sichtbar, damit man ein STX oder einen Tabulator erkennt.</summary>
    internal static string Text(byte[] bytes)
    {
        var text = InputReader.Decode(new FormatDefinition(), bytes.Length > MaxText * 4 ? bytes[..(MaxText * 4)] : bytes);
        var result = new StringBuilder(Math.Min(text.Length, MaxText));
        foreach (var c in text)
        {
            if (result.Length >= MaxText) return result.Append('…').ToString();
            // Die Bildzeichen für Steuerzeichen liegen im selben Abstand wie die Zeichen selbst.
            result.Append(c is '\n' or '\r' or '\t' || !char.IsControl(c) ? c : c < ' ' ? (char)(0x2400 + c) : '\u2426');
        }
        return result.ToString();
    }
}
