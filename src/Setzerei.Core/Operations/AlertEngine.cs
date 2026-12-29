// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.Operations;

/// <summary>Art eines Alarms.</summary>
public enum AlertKind
{
    /// <summary>Etwas ist geschehen.</summary>
    Alert,

    /// <summary>Entwarnung.</summary>
    Recovery,

    /// <summary>Probe.</summary>
    Test,
}

/// <summary>Auslöser eines Alarms.</summary>
public enum AlertCause
{
    /// <summary>Ereignis.</summary>
    Event,

    /// <summary>Drucker steht.</summary>
    PrinterDown,

    /// <summary>Warteschlange staut sich.</summary>
    Queue,

    /// <summary>Aufgabe gescheitert.</summary>
    Task,

    /// <summary>Speicherplatz knapp.</summary>
    Storage,
}

/// <summary>Eingeschaltete Regel.</summary>
internal sealed record ActiveRule(string Id, string Name, AlertDefinition Definition);

/// <summary>
/// Angaben zum Anlass, wie sie in Texte, Verlauf und Webhook eingehen. <see cref="Message"/> ist ein Text aus Schlüssel und Werten, damit jeder
/// Empfänger ihn in seiner Sprache bekommt.
/// </summary>
internal sealed record AlertContext
{
    public required AlertCause Cause { get; init; }
    public required LocalizedText Message { get; init; }
    public required EventSeverity Severity { get; init; }
    public required DateTimeOffset At { get; init; }
    public string? EventId { get; init; }
    public string? Type { get; init; }
    public string? Source { get; init; }
    public ErrorInfo? Error { get; init; }
    public string? Detail { get; init; }
    public NamedRef? Printer { get; init; }
    public string? PrinterGroupId { get; init; }
    public NamedRef? File { get; init; }
    public string? JobId { get; init; }
    public string? User { get; init; }
    public string? Computer { get; init; }
}

/// <summary>
/// Leitet aus Ereignissen und Zuständen Alarme ab. Läuft in der Transaktion des Anlasses und reiht nur ein. Was beim Versand geschieht, wird
/// nirgends als Ereignis gemeldet – sonst löste ein ausgefallener Mailserver Alarm über Alarm aus.
/// </summary>
internal sealed class AlertEngine(ISettings settings, MailQueue mails, OutboxSignal signal, ITexts texts, IEventHub events, IEnumerable<IHierarchySource> hierarchies, Clock clock) : IEventSink
{
    /// <summary>Platzhalter für Betreff und Text.</summary>
    public static readonly IReadOnlyList<string> Placeholders =
        ["message", "detail", "code", "type", "severity", "time", "source", "printer", "template", "user", "computer", "job", "suppressed", "rule", "server", "link"];

    public static async Task<IReadOnlyList<ActiveRule>> RulesAsync(DbSession session) =>
        [.. (await session.QueryAsync<RuleRow>("SELECT id, name, definition FROM alert_rules WHERE enabled = 1 ORDER BY id")).Select(r => new ActiveRule(r.Id, r.Name, SetzereiJson.Read<AlertDefinition>(r.Definition)!))];

    public async Task HandleAsync(DbTx tx, string eventId, OperationalEvent entry)
    {
        var rules = await RulesAsync(tx);
        if (rules.Count == 0) return;
        var context = new AlertContext
        {
            Cause = entry.Type == "task.failed" ? AlertCause.Task : AlertCause.Event, Message = new LocalizedText($"event.{entry.Type}", entry.Args), Severity = entry.Severity, At = entry.OccurredAt ?? clock.Now, EventId = eventId,
            Type = entry.Type, Source = entry.Source, Error = entry.Error, Detail = entry.Detail, Printer = entry.Printer, PrinterGroupId = entry.PrinterGroupId, File = entry.File, JobId = entry.JobId, User = entry.Actor?.Name,
            Computer = entry.Computer,
        };
        var key = entry.ConditionKey is { } condition ? $"condition:{condition}" : $"event:{entry.Type}|{entry.Printer?.Id}|{entry.File?.Id ?? entry.File?.Name}";
        foreach (var rule in rules)
        {
            if (entry.Resolved) await ResolveAsync(tx, rule, key, context.At);
            else if (Matches(rule.Definition, entry) && await InScopeAsync(tx, rule.Definition, entry.Printer?.Id, entry.PrinterGroupId, entry.Computer, entry.Printer is null && entry.Type == "task.failed"))
            {
                await RaiseAsync(tx, rule, key, context, holds: entry.ConditionKey is not null);
            }
        }
    }

    /// <summary>
    /// Meldet einen Anlass, wenn die Wiederholsperre es zulässt; sonst wird nur gezählt. Bei <paramref name="once"/> kommt nichts mehr, solange der
    /// Zustand andauert.
    /// </summary>
    public async Task RaiseAsync(DbTx tx, ActiveRule rule, string key, AlertContext context, bool holds, bool once = false)
    {
        var now = clock.Now;
        var args = new { rule = rule.Id, key, now, before = now.AddMinutes(-rule.Definition.CooldownMinutes), active = holds, context = SetzereiJson.Write(context) };
        // Erst anlegen, dann mit Bedingung ändern: Von zwei gleichzeitigen Anlässen meldet so genau einer.
        await tx.ExecuteAsync("INSERT INTO alert_states (rule_id, key, active, sent_at, suppressed, context) VALUES (@rule, @key, 0, 0, 0, @context) ON CONFLICT DO NOTHING", args);
        var suppressed = await tx.ScalarAsync<int>("SELECT suppressed FROM alert_states WHERE rule_id = @rule AND key = @key", args);
        var due = await tx.ExecuteAsync(
            $"UPDATE alert_states SET active = @active, sent_at = @now, suppressed = 0, context = @context WHERE rule_id = @rule AND key = @key AND sent_at <= @before{(once ? " AND active = 0" : "")}", args);
        if (due == 1) await SendAsync(tx, rule, AlertKind.Alert, context, suppressed);
        else if (!once) await tx.ExecuteAsync("UPDATE alert_states SET suppressed = suppressed + 1, active = @active WHERE rule_id = @rule AND key = @key", args);
    }

    /// <summary>Beendet einen Zustand; meldet Entwarnung, wenn er gemeldet worden war und die Regel es will.</summary>
    public async Task ResolveAsync(DbTx tx, ActiveRule rule, string key, DateTimeOffset at)
    {
        var state = await tx.FirstAsync<StateRow>("SELECT * FROM alert_states WHERE rule_id = @rule AND key = @key AND active = 1", new { rule = rule.Id, key });
        if (state is null || await tx.ExecuteAsync("UPDATE alert_states SET active = 0, suppressed = 0 WHERE rule_id = @rule AND key = @key AND active = 1", new { rule = rule.Id, key }) == 0 || !rule.Definition.Recovery) return;
        var context = SetzereiJson.Read<AlertContext>(state.Context)!;
        await SendAsync(tx, rule, AlertKind.Recovery, context with { Message = new LocalizedText("alerts.recovered", new Dictionary<string, object?> { ["message"] = context.Message }), Severity = EventSeverity.Info, At = at, Error = null, Detail = null }, 0);
    }

    public Task<string> TestAsync(DbTx tx, ActiveRule rule, Actor actor) => SendAsync(tx, rule, AlertKind.Test, new AlertContext
    {
        Cause = AlertCause.Event, Message = new LocalizedText("alerts.sample.message"), Severity = EventSeverity.Error, At = clock.Now, Type = "printer.error", Source = "printers", Detail = "Sample 0x01",
        Error = new ErrorInfo("SET-0000", "alerts.sample.message"), Printer = new NamedRef("", "ZT-01"), File = new NamedRef("", "Sample.plk"), User = actor.DisplayName, Computer = "PC-01",
    }, 0);

    private async Task<string> SendAsync(DbTx tx, ActiveRule rule, AlertKind kind, AlertContext context, int suppressed)
    {
        var now = clock.Now;
        var id = Ids.New(now);
        await tx.ExecuteAsync(
            """
            INSERT INTO alerts (id, at, rule_id, rule_name, kind, cause, severity, context, event_id, printer_id, printer_name, printer_group_id, suppressed)
            VALUES (@id, @now, @Id2, @Name, @kind, @cause, @severity, @context, @EventId, @printerId, @printerName, @PrinterGroupId, @suppressed)
            """,
            new
            {
                id, now, Id2 = rule.Id, rule.Name, kind = EnumText.Of(kind), cause = EnumText.Of(context.Cause), severity = EnumText.Of(context.Severity), context = SetzereiJson.Write(context), context.EventId,
                printerId = context.Printer?.Id, printerName = context.Printer?.Name, context.PrinterGroupId, suppressed,
            });
        var general = await settings.GetAsync<GeneralSettings>(tx);
        var link = context.EventId is { } eventId ? $"#/verlauf/ereignisse/{eventId}" : $"#/verlauf/alarme/{id}";
        var args = ArgsOf(rule, kind, context, suppressed, general, Outbox.LinkOf(general, link)?.ToString());
        var definition = rule.Definition;
        if (definition.Recipients.Count > 0)
        {
            await mails.EnqueueAsync(tx, new MailMessage
            {
                Kind = "alert", To = definition.Recipients, Args = args, Link = definition.Body?.Contains("{link}", StringComparison.Ordinal) == true ? null : link, SenderName = definition.SenderName, SubjectKey = $"alerts.mail.subject.{EnumText.Of(kind)}", BodyKey = "alerts.mail.body",
                Subject = definition.Subject is null ? null : Prefix(kind, general) + SmtpSender.SingleLine(Fill(definition.Subject, args, general)), Body = definition.Body is null ? null : Fill(definition.Body, args, general),
            }, id);
        }
        foreach (var webhook in await tx.QueryAsync<WebhookName>("SELECT id, name FROM webhooks WHERE id {IN ids} AND enabled = 1 ORDER BY name_key", new { ids = JsonList.Of(definition.WebhookIds) }))
        {
            await tx.ExecuteAsync("INSERT INTO webhook_deliveries (id, alert_id, webhook_id, name, payload, status, attempts, next_at) VALUES (@delivery, @id, @webhook, @Name, @payload, 'pending', 0, @now)",
                new { delivery = Ids.New(now), id, webhook = webhook.Id, webhook.Name, payload = Payload(id, rule, kind, context, suppressed, general, link), now });
        }
        tx.AfterCommit(signal.Wake);
        events.PublishAfter(tx, "alerts", new { alert = id }, context.Printer is null ? null : new EventScope { PrinterGroupId = context.PrinterGroupId ?? "" });
        return id;
    }

    /// <summary>Kennzeichnet Probe und Entwarnung auch dann, wenn der Betreff selbst geschrieben ist.</summary>
    private string Prefix(AlertKind kind, GeneralSettings general) => kind == AlertKind.Alert ? "" : $"[{texts.Get(general.DefaultLanguage, $"alerts.kind.{EnumText.Of(kind)}")}] ";

    private static Dictionary<string, object?> ArgsOf(ActiveRule rule, AlertKind kind, AlertContext context, int suppressed, GeneralSettings general, string? link)
    {
        var values = new Dictionary<string, object?>
        {
            ["message"] = context.Message, ["detail"] = context.Detail, ["code"] = context.Error?.Code, ["type"] = context.Type, ["severity"] = new LocalizedText($"history.severity.{EnumText.Of(context.Severity)}"),
            ["time"] = new { time = context.At }, ["source"] = context.Source is null ? null : new LocalizedText($"history.source.{context.Source}"), ["printer"] = context.Printer?.Name, ["template"] = context.File?.Name,
            ["user"] = context.User, ["computer"] = context.Computer, ["job"] = context.JobId, ["suppressed"] = suppressed, ["rule"] = rule.Name, ["server"] = general.InstanceName, ["link"] = link,
        };
        object? Line(string name, object? value) => value is null or "" ? null : new { key = $"alerts.mail.{name}", args = new { value } };
        values["lines"] = new
        {
            lines = new[]
            {
                context.Error is { } error && kind == AlertKind.Alert ? Line("error", new LocalizedText(error.Key, error.Args)) : null, Line("detail", context.Detail), Line("time", values["time"]), Line("printer", context.Printer?.Name),
                Line("template", context.File?.Name), Line("computer", context.Computer), Line("job", context.JobId), suppressed > 0 ? Line("suppressed", suppressed) : null, Line("rule", rule.Name),
            }.OfType<object>(),
        };
        return values;
    }

    /// <summary>Setzt Platzhalter in selbst geschriebene Texte ein, in der Sprache des Servers; Leeres wird „–“.</summary>
    private string Fill(string template, Dictionary<string, object?> args, GeneralSettings general) => AlertRules.PlaceholderPattern().Replace(template, match =>
        args.TryGetValue(match.Groups[1].Value, out var value) ? TextArgs.Text(texts, general.DefaultLanguage, value, general.Zone()) : match.Value);

    /// <summary>Inhalt des Webhooks. Ohne Namen von Personen: Das Ziel steht oft außer Haus.</summary>
    private string Payload(string id, ActiveRule rule, AlertKind kind, AlertContext context, int suppressed, GeneralSettings general, string link) => SetzereiJson.Write(new
    {
        id, kind, rule = new NamedRef(rule.Id, rule.Name), server = general.InstanceName, environment = new ServerEnvironment(general.EnvironmentKind, general.EnvironmentName, general.EnvironmentColor), at = context.At, cause = context.Cause, severity = context.Severity, type = context.Type, source = context.Source,
        message = TextArgs.Text(texts, general.DefaultLanguage, context.Message, general.Zone()), context.Detail, context.Error, context.Printer, template = context.File, job = context.JobId, context.Computer, suppressed,
        @event = context.EventId, link = Outbox.LinkOf(general, link)?.ToString(),
    });

    private static bool Matches(AlertDefinition rule, OperationalEvent entry) =>
        (rule.TaskFailed && entry.Type == "task.failed")
        || (rule.Events is { } trigger && entry.Severity >= trigger.MinSeverity && (trigger.Types.Count == 0 || trigger.Types.Contains(entry.Type)) && (trigger.Sources.Count == 0 || trigger.Sources.Contains(entry.Source)));

    /// <summary>Drucker, Gruppe und Rechner passen zur Regel. Aufgaben des Servers gehören zu keinem davon.</summary>
    public async Task<bool> InScopeAsync(DbSession session, AlertDefinition rule, string? printerId, string? groupId, string? computer, bool serverOnly = false)
    {
        if (serverOnly) return true;
        if (rule.Computers.Count > 0 && (computer is null || !rule.Computers.Contains(computer, StringComparer.OrdinalIgnoreCase))) return false;
        if (rule.PrinterIds.Count == 0 && rule.PrinterGroupIds.Count == 0) return true;
        // Ein Computer hat keinen Drucker im Ereignis, aber eine Gruppe.
        if (printerId is not null && rule.PrinterIds.Contains(printerId)) return true;
        if (groupId is null || rule.PrinterGroupIds.Count == 0) return false;
        if (rule.PrinterGroupIds.Contains(groupId)) return true;
        var tree = hierarchies.FirstOrDefault(h => h.Kind == HierarchyKind.PrinterGroup);
        if (tree is null) return false;
        var parents = (await tree.LoadAsync(session)).ToDictionary(n => n.Id, n => n.ParentId);
        var current = groupId;
        for (var steps = 0; current is not null && steps < 100; steps++)
        {
            if (rule.PrinterGroupIds.Contains(current)) return true;
            current = parents.GetValueOrDefault(current);
        }
        return false;
    }

    internal sealed class StateRow
    {
        public string RuleId { get; set; } = "";
        public string Key { get; set; } = "";
        public bool Active { get; set; }
        public string Context { get; set; } = "";
    }

    private sealed class RuleRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Definition { get; set; } = "";
    }

    private sealed class WebhookName
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }
}

/// <summary>Sieht jede Minute nach Zuständen, die erst mit der Zeit zum Alarm werden: stehende Drucker, stauende Warteschlangen, voller Datenträger.</summary>
internal sealed class AlertWatchTask(Db db, AlertEngine engine, DataFolder folder, Clock clock, IPrinterDirectory? printers = null, IPrinterStatusSource? status = null) : IScheduledTask
{
    private const string Waiting = "j.state IN ('queued', 'waiting') AND j.incomplete = 0 AND j.external_key IS NULL AND j.archive_id IS NULL";

    public string Name => "operations.alerts.watch";

    public TimeSpan Interval => TimeSpan.FromMinutes(1);

    /// <summary>Freier Platz am Datenordner; Tests setzen einen eigenen Wert.</summary>
    internal Func<long?> FreeBytes { get; set; } = () => FoundationNotices.FreeBytes(folder.Root);

    public async Task RunAsync(CancellationToken ct)
    {
        var rules = (await db.ReadAsync(AlertEngine.RulesAsync, ct)).Where(r => r.Definition is { PrinterDownMinutes: not null } or { QueueMinutes: not null } or { StorageBelowGigabytes: not null }).ToList();
        if (rules.Count == 0) return;
        var now = clock.Now;
        var known = printers is null ? [] : await db.ReadAsync(printers.QueuesAsync, ct);
        var states = status is null || known.Count == 0 ? new Dictionary<string, PrinterStatusInfo>() : await status.GetAsync([.. known.Select(p => p.Id)], ct);
        var free = FreeBytes();
        foreach (var rule in rules)
        {
            await db.WriteAsync(async tx =>
            {
                var current = new HashSet<string>(StringComparer.Ordinal);
                if (rule.Definition.PrinterDownMinutes is { } minutes)
                {
                    var away = new Dictionary<string, List<DateTimeOffset>>(StringComparer.Ordinal);
                    foreach (var printer in known.Where(p => p.Enabled))
                    {
                        if (states.GetValueOrDefault(printer.Id) is not { Health: PrinterHealth.Offline or PrinterHealth.Error, Since: { } since } state || since > now.AddMinutes(-minutes)) continue;
                        if (!await engine.InScopeAsync(tx, rule.Definition with { Computers = [] }, printer.Id, printer.GroupId, null)) continue;
                        // Steht nur der Computer, sagen alle seine Drucker dasselbe: ein Alarm statt vieler.
                        if (printer.ComputerId is not null && state.Reasons.Contains(PrinterReasons.ComputerOffline))
                        {
                            if (!away.TryGetValue(printer.ComputerId, out var list)) away[printer.ComputerId] = list = [];
                            list.Add(since);
                            continue;
                        }
                        current.Add($"printer:{printer.Id}");
                        await engine.RaiseAsync(tx, rule, $"printer:{printer.Id}", new AlertContext
                        {
                            Cause = AlertCause.PrinterDown, Severity = EventSeverity.Error, At = now, Source = "printers", Printer = new NamedRef(printer.Id, printer.Name), PrinterGroupId = printer.GroupId,
                            Message = new LocalizedText("alerts.message.printerDown", new Dictionary<string, object?> { ["printer"] = printer.Name, ["minutes"] = (long)(now - since).TotalMinutes }),
                            Error = state.Reasons.Count > 0 ? new ErrorInfo("", state.Reasons[0]) : null,
                        }, holds: true, once: true);
                    }
                    foreach (var (id, since) in away)
                    {
                        if (await tx.FirstAsync<ComputerRow>("SELECT name, group_id FROM computers WHERE id = @id", new { id }) is not { } computer) continue;
                        current.Add($"printer:computer:{id}");
                        await engine.RaiseAsync(tx, rule, $"printer:computer:{id}", new AlertContext
                        {
                            Cause = AlertCause.PrinterDown, Severity = EventSeverity.Error, At = now, Source = "computers", Computer = computer.Name, PrinterGroupId = computer.GroupId,
                            Message = new LocalizedText("alerts.message.computerDown", new Dictionary<string, object?> { ["computer"] = computer.Name, ["count"] = since.Count, ["minutes"] = (long)(now - since.Min()).TotalMinutes }),
                        }, holds: true, once: true);
                    }
                }
                if (rule.Definition.QueueMinutes is { } wait)
                {
                    foreach (var queue in await tx.QueryAsync<QueueRow>($"SELECT j.printer_id, MAX(j.printer_name) AS printer_name, MAX(j.printer_group_id) AS printer_group_id, COUNT(*) AS jobs, MIN(j.created_at) AS oldest FROM history_jobs j WHERE {Waiting} GROUP BY j.printer_id"))
                    {
                        if (queue.Oldest > now.AddMinutes(-wait) || !await engine.InScopeAsync(tx, rule.Definition with { Computers = [] }, queue.PrinterId, queue.PrinterGroupId, null)) continue;
                        current.Add($"queue:{queue.PrinterId}");
                        await engine.RaiseAsync(tx, rule, $"queue:{queue.PrinterId}", new AlertContext
                        {
                            Cause = AlertCause.Queue, Severity = EventSeverity.Warning, At = now, Source = "printing", Printer = new NamedRef(queue.PrinterId, queue.PrinterName), PrinterGroupId = queue.PrinterGroupId,
                            Message = new LocalizedText("alerts.message.queue", new Dictionary<string, object?> { ["printer"] = queue.PrinterName, ["count"] = queue.Jobs, ["minutes"] = (long)(now - queue.Oldest).TotalMinutes }),
                        }, holds: true, once: true);
                    }
                }
                if (rule.Definition.StorageBelowGigabytes is { } limit && free < limit * 1024L * 1024 * 1024)
                {
                    current.Add("storage:");
                    await engine.RaiseAsync(tx, rule, "storage:", new AlertContext
                    {
                        Cause = AlertCause.Storage, Severity = EventSeverity.Critical, At = now, Source = "operations",
                        Message = new LocalizedText("alerts.message.storage", new Dictionary<string, object?> { ["megabytes"] = free.Value / 1024 / 1024 }),
                    }, holds: true, once: true);
                }
                var active = await tx.QueryAsync<string>("SELECT key FROM alert_states WHERE rule_id = @Id AND active = 1 AND (key LIKE 'printer:%' OR key LIKE 'queue:%' OR key LIKE 'storage:%')", new { rule.Id });
                foreach (var key in active.Where(k => !current.Contains(k))) await engine.ResolveAsync(tx, rule, key, now);
            }, ct);
        }
    }

    private sealed class ComputerRow
    {
        public string Name { get; set; } = "";
        public string? GroupId { get; set; }
    }

    private sealed class QueueRow
    {
        public string PrinterId { get; set; } = "";
        public string PrinterName { get; set; } = "";
        public string? PrinterGroupId { get; set; }
        public long Jobs { get; set; }
        public DateTimeOffset Oldest { get; set; }
    }
}
