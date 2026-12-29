// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;
using System.Collections;
using System.Globalization;
using System.Text;
using MailKit;
using Microsoft.Extensions.Logging;
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Core.Automation;

/// <summary>
/// Sagt der Quelle und dem anderen System, was herauskam. Die Quelle wird versucht, bis es gelingt; die übrigen Rückmeldungen höchstens
/// <see cref="MaxAttempts"/>-mal. Eine Rückmeldung kann nach einem Absturz zweimal kommen, ein Druck nicht.
/// </summary>
internal sealed class Replier(
    RunStore runs, ActiveStore active, InputFiles files, ISettings settings, ITexts texts, WebhookSender webhooks, WebhookService targets, IEventLog eventLog, ISecretProtector secrets, IDataConnections? connections, Db db, Clock clock, EngineTimes times, ILogger<Replier> log)
{
    /// <summary>Versuche für Datei, Datenbank und Webhook.</summary>
    public const int MaxAttempts = 10;

    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)];

    /// <summary>Führt eine fällige Rückmeldung aus und hält das Ergebnis fest.</summary>
    public async Task SendAsync(ILease lease, ActiveAutomation automation, ReplyRow reply, CancellationToken ct)
    {
        if (await runs.FindAsync(reply.RunId, ct) is not { } run) return;
        var definition = await active.DefinitionAsync(automation, run.Definition, ct);
        ApiException? error = null;
        var acknowledge = reply.Kind == ReplyKinds.Source;
        var permanent = false;
        try
        {
            switch (reply.Kind)
            {
                case ReplyKinds.Source:
                    acknowledge = await SettleAsync(automation, definition, run, ct);
                    break;
                case ReplyKinds.File when definition.Reply.File is { } file:
                    await WriteFileAsync(file, await ReportAsync(automation, run, ct), ct);
                    break;
                case ReplyKinds.Database when definition.Reply.Database is { } database:
                    await WriteDatabaseAsync(database, await ReportAsync(automation, run, ct), ct);
                    break;
                case ReplyKinds.Webhook when definition.Reply.Webhook is { } webhook:
                    var row = await targets.RowAsync(webhook.WebhookId, $"{run.Id}", (await ReportAsync(automation, run, ct)).Json, ct);
                    if (await webhooks.SendAsync(row, ct) is { } failure) (error, permanent) = (failure.Error, failure.Permanent);
                    break;
                case ReplyKinds.Log when definition.Reply.Log is { } entry:
                    await WriteLogAsync(automation, entry, await ReportAsync(automation, run, ct), ct);
                    break;
            }
        }
        catch (ApiException ex)
        {
            // Eine fehlende Spalte oder ein nicht mehr erlaubter Ordner wird durch Warten nicht besser – außer jemand ändert die Einstellung.
            (error, permanent) = (ex, ex.Code == VariablesErrors.ColumnMissing.Code || ex.Code == VariablesErrors.ColumnValue.Code);
        }
        catch (Exception ex) when (reply.Kind == ReplyKinds.Source && definition.Source is { Kind: SourceKind.Mail, Mail: { } mail } && Mailbox.IsFailure(ex, ct))
        {
            error = Mailbox.Translate(ex, mail, mail.MoveTo ?? "", times.Mail, log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            error = AutomationErrors.FolderUnavailable.With(("path", definition.Source.Folder?.Path ?? definition.Reply.File?.Path ?? ""), ("detail", InputFiles.Reason(ex)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException && !db.IsUnavailable(ex))
        {
            // Eine einzelne Rückmeldung darf die Automatik nicht anhalten.
            log.LogError(ex, "Rückmeldung {Kind} der Ausführung {Run} ist unerwartet gescheitert.", reply.Kind, run.Id);
            error = AutomationErrors.Unexpected.Error();
        }
        if (error is not null) log.LogInformation("Rückmeldung {Kind} der Ausführung {Run} ist gescheitert: {Code}", reply.Kind, run.Id, error.Code);
        var attempts = reply.Attempts + 1;
        var next = error is null || (reply.Kind != ReplyKinds.Source && (permanent || attempts >= MaxAttempts)) ? (DateTimeOffset?)null : clock.Now + Backoff[Math.Clamp(attempts - 1, 0, error is not null && RunStore.HoldsRows(error.Code) ? 2 : Backoff.Length - 1)];
        await runs.RepliedAsync(lease, run, reply, error, next, acknowledge && error is null, ct);
    }

    // ---- Quelle ----

    /// <summary>Liefert <c>true</c>, wenn die Quelle diese Eingabe nicht noch einmal abgibt.</summary>
    private async Task<bool> SettleAsync(ActiveAutomation automation, AutomationDefinition definition, RunRow run, CancellationToken ct)
    {
        var success = run.RunState is RunState.Done or RunState.Empty or RunState.Duplicate;
        switch (definition.Source.Kind)
        {
            case SourceKind.Folder when run.SourceRef is { } file:
                await files.SettleAsync(definition.Source.Folder ?? new FolderSource(), file, run.InputName, success, success ? null : Describe(run, await settings.GetAsync<GeneralSettings>(ct)), ct);
                return true;
            case SourceKind.Database when definition.Source.Database is { } table && run.SourceRef is { } reference && DatabaseReader.KeyOf(table, reference) is { } key && connections is not null:
                var row = new Dictionary<string, string> { [table.KeyColumn] = key };
                if (table.Selection == RowSelection.Flag)
                {
                    await SettleRowAsync(connections, table, key, new DataWrite { Kind = DataWriteKind.Update, Table = table.Table, Key = row, Values = new Dictionary<string, string> { [table.FlagColumn] = success ? table.FlagDone : table.FlagFailed } }, ct);
                    return true;
                }
                // Eine gescheiterte Zeile bleibt stehen und gilt als abgegeben, sonst käme sie sofort wieder.
                if (table.Selection != RowSelection.Delete || !success) return table.Selection != RowSelection.Delete;
                await SettleRowAsync(connections, table, key, new DataWrite { Kind = DataWriteKind.Delete, Table = table.Table, Key = row }, ct);
                return true;
            case SourceKind.Mail when definition.Source.Mail is { } mail && MailReader.UidOf(run.SourceRef) is { } message:
                return await SettleMailAsync(automation, mail, run, message, success, ct);
            default:
                return true;
        }
    }

    /// <summary>
    /// Kennzeichnet oder löscht genau eine Zeile. Wird sie nicht gefunden, ist sie nur dann erledigt, wenn die Tabelle sie auch nicht mehr abgibt;
    /// sonst bleibt sie gesperrt, und die Störung sagt warum.
    /// </summary>
    private static async Task SettleRowAsync(IDataConnections connections, DatabaseTableSource table, string key, DataWrite write, CancellationToken ct)
    {
        var count = await connections.WriteAsync(table.ConnectionId, write with { Single = true }, ct);
        if (count > 1 || (count != 1 && await DatabaseReader.IsOfferedAsync(connections, table, key, ct))) throw DatabaseReader.NotSingle(table, key, count);
    }

    private async Task<bool> SettleMailAsync(ActiveAutomation automation, MailSource mail, RunRow run, (uint Validity, uint Uid) message, bool success, CancellationToken ct)
    {
        // Mehrere Anhänge sind mehrere Ausführungen; erst die letzte räumt die Mail weg.
        var others = await runs.SiblingsAsync(run, ct);
        if (others.Any(o => o.IsOpen)) return false;
        await using var session = await Mailbox.OpenAsync(await settings.GetAsync<AutomationAccessSettings>(ct), mail, automation.Password is { } cipher ? secrets.Unprotect(ActiveStore.PasswordPurpose, cipher) : null, write: true, times.Mail, log, ct);
        if (session.Folder.UidValidity == message.Validity) await session.SettleAsync(new UniqueId(message.Validity, message.Uid), mail, success && others.All(o => o.RunState is RunState.Done or RunState.Empty or RunState.Duplicate), ct);
        return true;
    }

    // ---- Bericht ----

    /// <summary>Was die Rückmeldung sagen kann.</summary>
    public sealed record Report(IReadOnlyDictionary<string, string> Values, string Json, RunState State)
    {
        public string Render(string text) => FieldText.Render(text, Values);
    }

    /// <summary>Stellt den Bericht einer Ausführung zusammen.</summary>
    public async Task<Report> ReportAsync(ActiveAutomation automation, RunRow run, CancellationToken ct)
    {
        var general = await settings.GetAsync<GeneralSettings>(ct);
        var culture = general.LabelCulture();
        var plan = await runs.PlanOfAsync(run, ct);
        var jobs = await runs.JobsAsync(run.Id, ct);
        var facts = new InputFacts
        {
            FileName = run.InputName, Sender = run.Sender, Subject = run.Subject, ReceivedAt = run.ReceivedAt, RunId = run.Id, Automation = automation.Ref, Extra = SetzereiJson.Read<Dictionary<string, string>>(run.Extra) ?? [],
        };
        var error = SetzereiJson.Read<RunError>(run.Error);
        var values = Planner.System(facts, general, culture, run.Records);
        values[SystemFields.Result] = run.State;
        values[SystemFields.Labels] = (run.RunState == RunState.Printing ? run.Labels : run.Printed).ToString(CultureInfo.InvariantCulture);
        values[SystemFields.Jobs] = run.Jobs.ToString(CultureInfo.InvariantCulture);
        values[SystemFields.Error] = error is null ? "" : Describe(error, general);
        values[SystemFields.ErrorCode] = error?.Error.Code ?? "";
        return new Report(new Tolerant(new LayeredValues(plan?.First ?? new Dictionary<string, string>(), values)), ReportJson(automation, run, jobs, error is null ? null : values[SystemFields.Error]), run.RunState);
    }

    /// <summary>Bericht als JSON; Aufbau in <c>docs/automation.md</c>.</summary>
    private static string ReportJson(ActiveAutomation automation, RunRow run, IReadOnlyList<RunJobRow> jobs, string? message) => SetzereiJson.Write(new
    {
        automation = automation.Ref, run = run.Id, run.Number, state = run.State, run.Trial, input = run.InputName, run.Records, run.Skipped, labels = run.Labels, run.Printed, run.ReceivedAt, run.FinishedAt,
        jobs = jobs.Take(1000).Select(j => new { id = j.JobId, template = j.TemplateName, printer = j.PrinterName, j.State, j.Labels }),
        error = SetzereiJson.Read<RunError>(run.Error) is { } error ? new { error.Error.Code, error.Error.Key, error.Error.Args, message, Fields = error.WithoutLanguages() } : null,
    });

    private string Describe(RunRow run, GeneralSettings general) => SetzereiJson.Read<RunError>(run.Error) is { } error ? $"{Describe(error, general)} [{error.Error.Code}]" : texts.Get(general.DefaultLanguage, $"automation.run.state.{run.State}");

    private string Describe(RunError error, GeneralSettings general)
    {
        var text = texts.Get(general.DefaultLanguage, error.Error.Key, error.Error.Args);
        if (error.Fields is null) return text;
        var fields = error.Fields.SelectMany(f => f.Value.Select(e => $"{f.Key}: {texts.Get(general.DefaultLanguage, e.Key, e.Args)}")).Take(5);
        return $"{text} {string.Join(" ", fields)}".Trim();
    }

    // ---- Ziele ----

    private async Task WriteFileAsync(FileReply reply, Report report, CancellationToken ct)
    {
        var access = await settings.GetAsync<AutomationAccessSettings>(ct);
        var folder = ServerFolders.Resolve(access.Folders, reply.Root, reply.Path);
        if (!Directory.Exists(reply.Root)) throw new DirectoryNotFoundException(reply.Root);
        ServerFolders.RequireNoEscape(reply.Root, folder);
        Directory.CreateDirectory(folder);
        var name = ServerFolders.SafeName(report.Render(reply.Name));
        var text = string.IsNullOrEmpty(reply.Content) ? report.Json : report.Render(reply.Content);
        // Erst unter fremdem Namen schreiben: Der Empfänger soll nie eine halbe Datei sehen.
        var temporary = Path.Combine(folder, $".{Ids.New()}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
            File.Move(temporary, files.FreePath(folder, name));
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private async Task WriteDatabaseAsync(DatabaseReply reply, Report report, CancellationToken ct)
    {
        if (connections is null) throw VariablesErrors.ConnectionUnknown.With(("name", reply.ConnectionId));
        var values = reply.Values.ToDictionary(v => v.Key, v => report.Render(v.Value), StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(reply.KeyColumn))
        {
            await connections.WriteAsync(reply.ConnectionId, new DataWrite { Kind = DataWriteKind.Insert, Table = reply.Table, Values = values }, ct);
            return;
        }
        var key = report.Render(reply.KeyValue ?? "");
        // Mehrere Zeilen können gemeint sein, z. B. alle Positionen einer Bestellung; gar keine nie.
        if (await connections.WriteAsync(reply.ConnectionId, new DataWrite { Kind = DataWriteKind.Update, Table = reply.Table, Values = values, Key = new Dictionary<string, string> { [reply.KeyColumn] = key } }, ct) == 0)
        {
            throw AutomationErrors.RowNotFound.With(("column", reply.KeyColumn), ("value", key));
        }
    }

    private Task<string> WriteLogAsync(ActiveAutomation automation, LogReply reply, Report report, CancellationToken ct) => eventLog.WriteAsync(new OperationalEvent("automation", "log.entry", report.State is RunState.Failed or RunState.Unclear ? EventSeverity.Warning : EventSeverity.Info)
    {
        Origin = automation.Ref, Args = new Dictionary<string, object?> { ["message"] = HistoryRules.Cut(report.Render(reply.Text), 500) }, Detail = reply.Details is null ? null : report.Render(reply.Details),
    }, ct);

    /// <summary>In einer Rückmeldung ist ein unbekanntes Feld leer: Eine unlesbare Eingabe hat keine Felder und soll trotzdem gemeldet werden.</summary>
    private sealed class Tolerant(IReadOnlyDictionary<string, string> inner) : IReadOnlyDictionary<string, string>
    {
        public IEnumerable<string> Keys => inner.Keys;
        public IEnumerable<string> Values => inner.Values;
        public int Count => inner.Count;
        public string this[string key] => inner.TryGetValue(key, out var value) ? value : "";
        public bool ContainsKey(string key) => true;

        public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value)
        {
            value = this[key];
            return true;
        }

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => inner.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
