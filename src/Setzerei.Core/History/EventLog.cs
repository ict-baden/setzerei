// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.History;

/// <summary>Speichert Betriebsereignisse, schließt beendete Zustände ab und reicht jedes Ereignis an die Alarme weiter.</summary>
internal sealed class EventLog(Db db, ISettings settings, IEventHub events, IHistoryNumbers numbers, Clock clock, IEnumerable<IEventSink> sinks, ILogger<EventLog> log) : IEventLog
{
    private readonly IReadOnlyList<IEventSink> _sinks = [.. sinks];

    public Task<string> WriteAsync(OperationalEvent entry, CancellationToken ct = default) => db.WriteAsync(tx => AppendAsync(tx, entry), ct);

    public async Task<string> AppendAsync(DbTx tx, OperationalEvent entry) => (await AppendAsync(tx, entry, null, null)).Id;

    /// <summary>Speichert; <paramref name="externalKey"/> macht die Meldung eines Programms wiederholbar.</summary>
    public async Task<EventRow> AppendAsync(DbTx tx, OperationalEvent entry, string? message, string? externalKey)
    {
        var now = clock.Now;
        var at = entry.OccurredAt is { } occurred && occurred < now ? occurred : now;
        var persons = entry.Actor is { } actor && (actor.Kind is not ActorKind.User || (await settings.GetAsync<HistoryRecordingSettings>(tx)).RecordPersons);
        var open = !entry.Resolved && entry.Severity >= EventSeverity.Warning;
        var row = new EventRow
        {
            Id = Ids.New(at), At = at, ReceivedAt = now, Source = entry.Source, Type = entry.Type, Severity = EnumText.Of(entry.Severity), ErrorKey = entry.Error?.Key,
            Error = entry.Error is null ? null : SetzereiJson.Write(entry.Error), Args = SetzereiJson.Write(entry.Args), Message = HistoryRules.Cut(message, 255), Detail = HistoryRules.Cut(entry.Detail, 20_000),
            PersonKind = persons ? EnumText.Of(entry.Actor!.Kind) : null, PersonId = persons ? entry.Actor!.Id : null, PersonName = persons ? entry.Actor!.Name : null,
            PrinterId = entry.Printer?.Id, PrinterName = entry.Printer?.Name, PrinterGroupId = entry.PrinterGroupId, FileId = entry.File?.Id, FileName = entry.File?.Name, JobId = entry.JobId,
            ParentId = entry.ParentId, OriginId = entry.Origin?.Id, OriginName = entry.Origin?.Name, Computer = HistoryRules.Cut(entry.Computer, 200), ConditionKey = entry.ConditionKey,
            Status = EnumText.Of(open ? EventStatus.Open : EventStatus.Closed), ExternalKey = externalKey,
        };
        await tx.ExecuteAsync(
            """
            INSERT INTO history_events (id, at, received_at, source, type, severity, error_key, error, args, message, detail, person_kind, person_id, person_name, printer_id, printer_name,
                printer_group_id, file_id, file_name, job_id, parent_id, origin_id, origin_name, computer, condition_key, status, external_key)
            VALUES (@Id, @At, @ReceivedAt, @Source, @Type, @Severity, @ErrorKey, @Error, @Args, @Message, @Detail, @PersonKind, @PersonId, @PersonName, @PrinterId, @PrinterName,
                @PrinterGroupId, @FileId, @FileName, @JobId, @ParentId, @OriginId, @OriginName, @Computer, @ConditionKey, @Status, @ExternalKey)
            """, row);
        if (entry is { Resolved: true, ConditionKey: { } key })
        {
            await tx.ExecuteAsync("UPDATE history_events SET status = 'resolved', resolved_at = @at WHERE condition_key = @key AND status = 'open' AND id <> @Id", new { at, key, row.Id });
        }
        if (entry.Severity >= EventSeverity.Error && !entry.Resolved)
        {
            if (entry.JobId is { } job) await tx.ExecuteAsync("UPDATE history_jobs SET errors = errors + 1 WHERE id = @job", new { job });
            await numbers.ErrorAsync(tx, row);
        }
        var stored = message is null || entry.Args.ContainsKey("message") ? entry : entry with { Args = new Dictionary<string, object?>(entry.Args) { ["message"] = row.Message } };
        foreach (var sink in _sinks) await sink.HandleAsync(tx, row.Id, stored);
        events.PublishAfter(tx, "history", new { @event = row.Id, severity = row.Severity }, ScopeOf(row));
        if (entry.Severity >= EventSeverity.Error) log.LogWarning("Ereignis {Type} aus {Source}, Drucker {Printer}: {Reason}", entry.Type, entry.Source, row.PrinterName ?? "–", entry.Error?.Code ?? row.Detail ?? ReasonsOf(entry));
        return row;
    }

    /// <summary>Gründe eines Druckers als Schlüssel, für das Protokoll.</summary>
    private static string ReasonsOf(OperationalEvent entry) => entry.Args.GetValueOrDefault("reasons") is IEnumerable<LocalizedText> reasons ? string.Join(", ", reasons.Select(r => r.Key)) : "–";

    /// <summary>Wer ein Ereignis sieht: mit Drucker nur, wer dessen Gruppe sieht.</summary>
    public static EventScope ScopeOf(EventRow row) =>
        new() { Permission = Permissions.HistoryViewAlerts, PrinterGroupId = row.PrinterId is null ? null : row.PrinterGroupId ?? "" };
}
