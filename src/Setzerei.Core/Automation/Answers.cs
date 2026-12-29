// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Automation;

/// <summary>Direkte Antwort an den, der eine Eingabe geschickt hat.</summary>
/// <param name="Status">HTTP-Status; bei TCP ohne Bedeutung.</param>
/// <param name="Text">Inhalt.</param>
/// <param name="IsJson">Der Inhalt ist der Bericht als JSON, sonst der eigene Text der Automatik.</param>
/// <param name="RunId">Ausführung.</param>
public sealed record InputAnswer(int Status, string Text, bool IsJson, string? RunId);

/// <summary>Weckt, wer auf das Ergebnis einer Ausführung wartet.</summary>
internal sealed class RunSignals
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _waiting = new(StringComparer.Ordinal);

    /// <summary>Wird bei der nächsten Änderung der Ausführung fertig. Vor dem Blick in die Datenbank holen, sonst geht eine Änderung dazwischen verloren.</summary>
    public Task Next(string runId) => _waiting.GetOrAdd(runId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    /// <summary>Etwas hat sich geändert.</summary>
    public void Pulse(string runId)
    {
        if (_waiting.TryRemove(runId, out var waiting)) waiting.TrySetResult();
    }

    /// <summary>Niemand wartet mehr.</summary>
    public void Forget(string runId) => Pulse(runId);
}

/// <summary>Stellt direkte Antworten zusammen und wartet dafür auf den Druck, wenn die Automatik es so will.</summary>
internal sealed class Answers(RunStore runs, Replier replier, RunSignals signals, Clock clock)
{
    /// <summary>Meldungen können verloren gehen und kommen von anderen Knoten später; so oft wird zusätzlich nachgesehen.</summary>
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(500);

    /// <summary>Wartet auf das Ergebnis und liefert die Antwort.</summary>
    /// <param name="automation">Automatik.</param>
    /// <param name="runId">Ausführung; <c>null</c>, wenn die Eingabe gar nicht angenommen wurde.</param>
    /// <param name="refused">Warum nicht.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<InputAnswer> AnswerAsync(ActiveAutomation automation, string? runId, ApiException? refused, CancellationToken ct)
    {
        var reply = automation.Definition.Reply;
        if (runId is null || await SettledAsync(automation, runId, ct) is not { } run)
        {
            var error = refused ?? CommonErrors.NotFound.Error();
            var refusedRun = new RunRow { AutomationId = automation.Id, State = EnumText.Of(RunState.Failed), ReceivedAt = clock.Now, Error = SetzereiJson.Write(RunError.Of(error)) };
            var refusal = await replier.ReportAsync(automation, refusedRun, ct);
            return new InputAnswer(error.Status, reply.Text is null ? refusal.Json : refusal.Render(reply.Text.Failure), reply.Text is null, null);
        }
        var report = await replier.ReportAsync(automation, run, ct);
        var failed = run.RunState is RunState.Failed or RunState.Unclear or RunState.Canceled;
        var status = run.RunState switch
        {
            RunState.Failed => 422,
            RunState.Unclear or RunState.Canceled => 409,
            _ => run.IsOpen ? 202 : 200,
        };
        return new InputAnswer(status, reply.Text is null ? report.Json : report.Render(failed ? reply.Text.Failure : reply.Text.Success), reply.Text is null, run.Id);
    }

    /// <summary>Stand, sobald er für die Antwort genügt oder die Zeit um ist. Eine Wiederholung antwortet mit dem Ergebnis der ursprünglichen Eingabe.</summary>
    private async Task<RunRow?> SettledAsync(ActiveAutomation automation, string runId, CancellationToken ct)
    {
        var started = clock.Time.GetTimestamp();
        var limit = TimeSpan.FromSeconds(Math.Clamp(automation.Definition.Reply.TimeoutSeconds, 1, 300));
        try
        {
            while (true)
            {
                var changed = signals.Next(runId);
                var run = await runs.FindAsync(runId, ct);
                if (run is { RunState: RunState.Duplicate, OriginalId: { } original })
                {
                    signals.Forget(runId);
                    runId = original;
                    continue;
                }
                if (run is null || !run.IsOpen || (automation.Definition.Reply.Answer == AnswerTime.Accepted && run.RunState == RunState.Printing)) return run;
                var left = limit - clock.Time.GetElapsedTime(started);
                if (left <= TimeSpan.Zero) return run;
                await Task.WhenAny(changed, Task.Delay(left < Poll ? left : Poll, ct));
                ct.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            signals.Forget(runId);
        }
    }
}
