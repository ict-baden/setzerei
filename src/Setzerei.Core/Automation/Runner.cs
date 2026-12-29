// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Net.Http;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Core.Automation;

/// <summary>
/// Verarbeitet eine Eingabe: lesen, planen, prüfen, einreichen. Der Plan wird gespeichert, bevor der erste Auftrag entsteht, und jeder Auftrag
/// hat einen festen Schlüssel – nach einem Absturz geht es genau dort weiter, ohne etwas zweimal zu drucken. Wiederholt wird nur, solange der
/// Druck noch nicht angenommen ist; danach entscheidet die Warteschlange des Druckers.
/// </summary>
internal sealed class Runner(
    Db db, RunStore runs, ActiveStore active, Planner planner, PrintJobService prints, IContentStore content, IAccessFactory accounts, ISettings settings, WorkAttempts attempts, Clock clock, ILogger<Runner> log, LibraryService? library = null)
{
    /// <summary>Lesen und Rechnen je Eingabe.</summary>
    public static readonly TimeSpan PlanTime = TimeSpan.FromSeconds(60);

    /// <summary>
    /// So lange erkennt der Druck einen Schlüssel sicher wieder (dort 24 Stunden). War der Server länger weg, lässt sich nicht mehr sagen, ob ein
    /// Auftrag schon eingereicht war.
    /// </summary>
    private static readonly TimeSpan KeyTime = TimeSpan.FromHours(23);

    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(5)];

    /// <summary>Nach so vielen Ausfällen beim Lesen oder Einreichen derselben Eingabe gilt sie als Ursache und wird abgelegt.</summary>
    public const int MaxCrashes = WorkAttempts.MaxCrashes;

    /// <summary>Schlüssel eines Auftrags.</summary>
    public static string KeyOf(string runId, int number) => $"automation:{runId}:{number}";

    /// <summary>
    /// Aktueller Zugang des Kontos; wirft SET-6104, wenn es gesperrt oder gelöscht ist.
    /// </summary>
    public async Task<IAccess> AccessAsync(RunAsAccount? account, CancellationToken ct) => (account switch
    {
        { Kind: PrincipalKind.User } => await accounts.ForUserAsync(account.Id, ct),
        { Kind: PrincipalKind.ApiClient } => await accounts.ForApiClientAsync(account.Id, ct),
        _ => null,
    }) ?? throw AutomationErrors.AccountUnavailable.Error();

    /// <summary>
    /// Bringt eine Ausführung so weit, wie es ohne den Drucker geht. Wirft SET-6104, wenn das Konto fehlt: Dafür kann die Eingabe nichts, sie wartet.
    /// </summary>
    public Task ProcessAsync(ILease lease, ActiveAutomation automation, RunRow run, CancellationToken ct) => run.Begun == 0
        ? AdvanceAsync(lease, automation, run, ct)
        // War sie schon bei einem Ausfall dabei, läuft sie allein: Sonst zählte der nächste auch für Unbeteiligte.
        : attempts.AloneAsync(async () => { await AdvanceAsync(lease, automation, run, ct); return true; }, ct);

    private async Task AdvanceAsync(ILease lease, ActiveAutomation automation, RunRow run, CancellationToken ct)
    {
        // Texte in Fehlern stehen später bei der Ausführung und in Rückmeldungen: Ohne Anfrage gilt die Sprache des Servers.
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo((await settings.GetAsync<GeneralSettings>(ct)).DefaultLanguage);
        // Ein angefangener Druck behält sein Konto: Der Schlüssel eines Auftrags gilt nur für den, der ihn eingereicht hat.
        var account = run.RunAs is { } used ? SetzereiJson.Read<RunAsAccount>(used) : automation.Definition.RunAs;
        var access = await AccessAsync(account, ct);
        var submitted = new List<(int, PrintJobInfo?, RunError?)>();
        var accepted = run.Accepted;
        var submitting = false;
        try
        {
            PrintPlan plan;
            var open = new HashSet<int>();
            if (run.PlanSha256 is null)
            {
                if (run.Begun >= MaxCrashes)
                {
                    log.LogError("Ausführung {Run} der Automatik {Automation} wird abgelegt: Beim Lesen ihrer Eingabe ist der Server {Count}-mal ausgefallen.", run.Id, automation.Name, run.Begun);
                    throw AutomationErrors.InputCrashed.With(("count", run.Begun));
                }
                await runs.BeginAsync(lease, run, ct);
                plan = await ReadAsync(access, automation, run, ct);
                if (plan.Jobs.Count == 0)
                {
                    run.Definition = automation.Number;
                    await runs.PlanAsync(lease, run, plan, automation.Number, SetzereiJson.Write(account), automation.Trial, ct);
                    await FinishAsync(lease, automation, run, new Outcome(RunState.Empty, 0, null), ct);
                    return;
                }
                if (automation.Trial || plan.Jobs.Count > 1) await CheckAsync(access, automation, plan, ct);
                await runs.PlanAsync(lease, run, plan, automation.Number, SetzereiJson.Write(account), automation.Trial, ct);
                if (automation.Trial)
                {
                    await FinishAsync(lease, automation, run, new Outcome(RunState.Done, 0, null), ct);
                    return;
                }
                open.UnionWith(Enumerable.Range(1, plan.Jobs.Count));
            }
            else
            {
                plan = await runs.PlanOfAsync(run, ct) ?? throw AutomationErrors.InputGone.Error();
                open.UnionWith((await runs.JobsAsync(run.Id, ct)).Where(j => j is { JobId: null, State: "planned" }).Select(j => j.Number));
                if (open.Count > 0 && clock.Now - run.StartedAt > KeyTime)
                {
                    await FinishAsync(lease, automation, run, new Outcome(RunState.Unclear, 0, RunError.Of(AutomationErrors.Unclear.Error())), ct);
                    return;
                }
                if (open.Count > 0 && run.Begun >= MaxCrashes)
                {
                    await GiveUpAsync(lease, automation, run, access, open, ct);
                    return;
                }
                await runs.BeginAsync(lease, run, ct);
            }

            submitting = true;
            var single = plan.Jobs.Count == 1;
            for (var number = 1; number <= plan.Jobs.Count; number++)
            {
                if (!open.Contains(number)) continue;
                try
                {
                    // Der Name steht im Plan: Wird die Automatik mittendrin umbenannt, bleibt es derselbe Auftrag.
                    var request = plan.Jobs[number - 1].ToRequest(automation.Ref with { Name = plan.Automation ?? automation.Name }, KeyOf(run.Id, number), run.Sender);
                    submitted.Add((number, await SubmitAsync(access, request, ct), null));
                    accepted++;
                }
                // Der erste und einzige Auftrag entscheidet über die ganze Eingabe; bei mehreren hat die Prüfung vorher schon alles gesehen, und
                // was jetzt noch scheitert, hält die übrigen nicht auf.
                catch (ApiException ex) when (!single && !IsTransient(ex))
                {
                    submitted.Add((number, null, RunError.Of(plan.Jobs[number - 1].Locate(ex)[0].Error)));
                }
                catch (ApiException ex) when (single && !IsTransient(ex))
                {
                    throw plan.Jobs[0].Locate(ex)[0].Error;
                }
                if (submitted.Count < 50) continue;
                await runs.SubmittedAsync(lease, run, submitted, complete: false, ct);
                submitted.Clear();
            }
            await runs.SubmittedAsync(lease, run, submitted, complete: true, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && submitting)
        {
            await InterruptedAsync(run);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not LeaseLostException && !(ex is OperationCanceledException && ct.IsCancellationRequested) && !db.IsUnavailable(ex))
        {
            await FailedAsync(lease, automation, run, submitted, accepted, ex, ct);
        }
    }

    /// <summary>
    /// Reicht einen Auftrag ein. Den Schlüssel vergibt nur diese Automatik: Gibt es ihn schon mit anderem Inhalt, etwa weil eine neue Fassung des
    /// Servers eine Angabe anders schreibt, ist es trotzdem dieser Auftrag, und er wird übernommen statt noch einmal gedruckt.
    /// </summary>
    private async Task<PrintJobInfo> SubmitAsync(IAccess access, PrintRequest request, CancellationToken ct)
    {
        try
        {
            return await prints.SubmitAsync(access, request, ct);
        }
        catch (ApiException ex) when (ex.Code == PrintingErrors.KeyReused.Code)
        {
            if (await prints.FindByKeyAsync(access, request.IdempotencyKey!, ct) is { } known) return known;
            throw;
        }
        // Zwischen Planen und Einreichen kann die Freigabe zurückgenommen worden sein.
        catch (ApiException ex) when (ex.Code == CommonErrors.NotFound.Code && library is not null)
        {
            if (await library.HiddenProblemAsync(access, request.Template, ct) is { } problem) throw problem;
            throw;
        }
    }

    private async Task FailedAsync(ILease lease, ActiveAutomation automation, RunRow run, List<(int, PrintJobInfo?, RunError?)> submitted, int accepted, Exception exception, CancellationToken ct)
    {
        var error = exception as ApiException;
        if (error is null)
        {
            log.LogError(exception, "Ausführung {Run} der Automatik {Automation} ist unerwartet gescheitert.", run.Id, automation.Name);
            error = AutomationErrors.Unexpected.Error();
        }
        if (submitted.Count > 0) await runs.SubmittedAsync(lease, run, submitted, complete: false, ct);
        // Den Versuch, in dem der Plan entstand, hat schon dieser gezählt.
        var counted = run.PlanSha256 is null && run.RunState == RunState.Running;
        var attempts = counted ? run.Attempts : run.Attempts + 1;
        if (IsTransient(exception) && (attempts < Math.Max(1, automation.Definition.Attempts) || accepted > 0))
        {
            // Ist ein Teil schon angenommen, gibt es kein Zurück: Der Rest folgt, sobald es wieder geht.
            await runs.RetryAsync(lease, run, RunError.Of(error), clock.Now + Backoff[Math.Clamp(attempts - 1, 0, Backoff.Length - 1)], count: !counted, ct);
            return;
        }
        if (accepted == 0)
        {
            await FinishAsync(lease, automation, run, new Outcome(RunState.Failed, 0, RunError.Of(error)), ct);
            return;
        }
        var open = (await runs.JobsAsync(run.Id, ct)).Where(j => j is { JobId: null, State: "planned" }).Select(j => (j.Number, (PrintJobInfo?)null, (RunError?)RunError.Of(error))).ToList();
        await runs.SubmittedAsync(lease, run, open, complete: true, ct);
    }

    /// <summary>Kann ohne Zutun wieder gehen.</summary>
    private static bool IsTransient(Exception exception) => exception switch
    {
        ApiException api => api.Status is 429 or >= 500 && api.Code != AutomationErrors.Unexpected.Code || api.Code == VariablesErrors.ConnectionFailed.Code,
        IOException or TimeoutException or SocketException or HttpRequestException => true,
        _ => false,
    };

    /// <summary>Liest und plant die Eingabe einer Ausführung.</summary>
    private async Task<PrintPlan> ReadAsync(IAccess access, ActiveAutomation automation, RunRow run, CancellationToken ct)
    {
        try
        {
            return await PlanAsync(access, automation, run, ct) with { Automation = automation.Name };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await InterruptedAsync(run);
            throw;
        }
    }

    /// <summary>Der Server hält an; für diesen Abbruch kann die Eingabe nichts.</summary>
    private async Task InterruptedAsync(RunRow run)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await runs.InterruptedAsync(run, limit.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException || db.IsUnavailable(ex))
        {
            // Dann zählt der Abbruch als Ausfall; erst mehrere hintereinander legen die Eingabe ab.
        }
    }

    /// <summary>
    /// Beim Einreichen ist der Server mehrmals ausgefallen. Was die Warteschlange schon angenommen hatte, wird übernommen und gedruckt; alles andere
    /// scheitert sichtbar, statt noch einmal versucht zu werden.
    /// </summary>
    private async Task GiveUpAsync(ILease lease, ActiveAutomation automation, RunRow run, IAccess access, HashSet<int> open, CancellationToken ct)
    {
        log.LogError("Ausführung {Run} der Automatik {Automation} wird beendet: Beim Einreichen ihrer Aufträge ist der Server {Count}-mal ausgefallen.", run.Id, automation.Name, run.Begun);
        var error = RunError.Of(AutomationErrors.InputCrashed.With(("count", run.Begun)));
        var result = new List<(int, PrintJobInfo?, RunError?)>();
        foreach (var number in open.Order())
        {
            var known = await prints.FindByKeyAsync(access, KeyOf(run.Id, number), ct);
            result.Add((number, known, known is null ? error : null));
        }
        await runs.SubmittedAsync(lease, run, result, complete: true, ct);
    }

    /// <summary>Liest und plant mit Zeitlimit.</summary>
    private async Task<PrintPlan> PlanAsync(IAccess access, ActiveAutomation automation, RunRow run, CancellationToken ct)
    {
        var bytes = run.InputSha256 is { } sha ? await content.GetAsync(sha, ct) ?? throw AutomationErrors.InputGone.Error() : [];
        var facts = new InputFacts
        {
            FileName = run.InputName, Sender = run.Sender, Subject = run.Subject, ReceivedAt = run.ReceivedAt, RunId = run.Id, Automation = automation.Ref, Extra = SetzereiJson.Read<Dictionary<string, string>>(run.Extra) ?? [],
        };
        return await PlanAsync(access, automation.Definition, bytes, facts, ct);
    }

    /// <summary>Liest und plant mit Zeitlimit; für Ausführung und Vorschau gleich.</summary>
    public async Task<PrintPlan> PlanAsync(IAccess access, AutomationDefinition definition, byte[] bytes, InputFacts facts, CancellationToken ct, List<RecordError>? errors = null, Action<InputData>? read = null, int? limit = null)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(PlanTime);
        try
        {
            var input = await Task.Run(() => InputReader.Read(FormatOf(definition), bytes, facts.FileName, time.Token, limit), time.Token);
            read?.Invoke(input);
            return await Task.Run(() => planner.PlanAsync(access, definition, input, facts, time.Token, errors), time.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw AutomationErrors.TooSlow.With(("seconds", (int)PlanTime.TotalSeconds));
        }
    }

    /// <summary>Aufbau der Eingabe. Zeilen einer Datenbank legt der Server selbst als JSON ab, da gibt es nichts einzustellen.</summary>
    public static FormatDefinition FormatOf(AutomationDefinition definition) => definition.Source switch
    {
        { Kind: SourceKind.Database } or { Kind: SourceKind.Schedule, Schedule.ConnectionId: not null } => new FormatDefinition { Kind = InputFormat.Json },
        { Kind: SourceKind.Schedule } => new FormatDefinition { Kind = InputFormat.None },
        _ => definition.Format,
    };

    /// <summary>
    /// Prüft alle Aufträge, bevor der erste gedruckt wird: Ein Fehler im letzten soll nicht erst auffallen, wenn die anderen schon draußen sind.
    /// </summary>
    private async Task CheckAsync(IAccess access, ActiveAutomation automation, PrintPlan plan, CancellationToken ct)
    {
        for (var i = 0; i < plan.Jobs.Count; i++)
        {
            try
            {
                await prints.CheckAsync(access, plan.Jobs[i].ToRequest(automation.Ref, "", null) with { IdempotencyKey = null }, ct);
            }
            catch (ApiException ex)
            {
                throw plan.Jobs[i].Locate(ex)[0].Error;
            }
        }
    }

    /// <summary>Schließt Ausführungen ab, deren Aufträge fertig sind.</summary>
    public async Task FinishPrintedAsync(ILease lease, ActiveAutomation automation, RunRow run, CancellationToken ct)
    {
        var jobs = await runs.JobsAsync(run.Id, ct);
        await FinishAsync(lease, automation, run, Result(jobs), ct);
    }

    /// <summary>Ergebnis aus den Zuständen der Aufträge.</summary>
    public static Outcome Result(IReadOnlyList<RunJobRow> jobs)
    {
        var done = jobs.Where(j => j.State is "sent" or "printed" or "checked").ToList();
        var printed = done.Where(j => j.State != "checked").Sum(j => (long)j.Labels);
        if (jobs.Any(j => j.State == "unclear")) return new Outcome(RunState.Unclear, printed, RunError.Of(AutomationErrors.Unclear.Error()));
        if (done.Count == jobs.Count) return new Outcome(RunState.Done, printed, null);
        var first = jobs.FirstOrDefault(j => j.Error is not null);
        var cause = first is null ? null : SetzereiJson.Read<RunError>(first.Error);
        // Scheitert alles aus demselben Grund, ist der Grund die bessere Auskunft als „nicht gedruckt“.
        if (done.Count == 0 && cause is not null) return new Outcome(RunState.Failed, 0, cause);
        return new Outcome(RunState.Failed, printed, NotPrinted(jobs.Count - done.Count, jobs.Count, cause?.Reason() ?? new LocalizedText("automation.notPrinted.canceled"), (first ?? jobs.FirstOrDefault(j => j.State == "canceled"))?.JobId));
    }

    /// <summary>Nicht alles gedruckt: wie viel, warum der erste Auftrag scheiterte und welcher das ist.</summary>
    internal static RunError NotPrinted(int missing, int jobs, LocalizedText reason, string? job) => new()
    {
        Error = new ErrorInfo(AutomationErrors.NotPrinted.Code, "automation.notPrintedBecause", new Dictionary<string, object?> { ["missing"] = missing, ["jobs"] = jobs, ["reason"] = reason, ["job"] = job }),
    };

    private async Task FinishAsync(ILease lease, ActiveAutomation automation, RunRow run, Outcome outcome, CancellationToken ct)
    {
        var definition = await active.DefinitionAsync(automation, run.Definition, ct);
        await runs.FinishAsync(lease, run, outcome, Replies(definition, run, outcome.State), ct);
    }

    /// <summary>Rückmeldungen, die zu diesem Ergebnis gehören.</summary>
    public static IReadOnlyList<string> Replies(AutomationDefinition definition, RunRow run, RunState state)
    {
        var replies = new List<string>();
        if (SettlesSource(definition, run)) replies.Add(ReplyKinds.Source);
        // Der Probebetrieb darf nach außen nichts bewirken, sonst glaubte das andere System, es sei gedruckt.
        if (run.Trial || state is RunState.Duplicate) return replies;
        var success = state is RunState.Done or RunState.Empty;
        if (definition.Reply.File is { } file && Wants(file.On)) replies.Add(ReplyKinds.File);
        if (definition.Reply.Database is { } database && Wants(database.On)) replies.Add(ReplyKinds.Database);
        if (definition.Reply.Webhook is { } webhook && Wants(webhook.On)) replies.Add(ReplyKinds.Webhook);
        if (definition.Reply.Log is { } entry && Wants(entry.On)) replies.Add(ReplyKinds.Log);
        return replies;

        bool Wants(ReplyOn on) => on == ReplyOn.Always || on == ReplyOn.Success == success;
    }

    /// <summary>Die Quelle muss erfahren, dass die Eingabe erledigt ist, sonst gäbe sie sie wieder ab.</summary>
    private static bool SettlesSource(AutomationDefinition definition, RunRow run) => definition.Source.Kind switch
    {
        // Eine von Hand wiederholte Datei liegt schon im Fehlerordner; dort bleibt sie als Beleg.
        SourceKind.Folder or SourceKind.Mail => run.RepeatOf is null,
        SourceKind.Database => definition.Source.Database?.Selection is RowSelection.Flag or RowSelection.Delete,
        _ => false,
    };
}
