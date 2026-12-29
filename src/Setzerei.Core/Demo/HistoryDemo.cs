// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Core.Demo;

/// <summary>
/// Was zum Druckverlauf aus <see cref="PrintingDemo"/> dazukommt: vergangene Störungen der Drucker, erledigte Fehler, Prüfergebnisse, gespeicherte
/// Ansichten, Alarmregeln und ein Webhook-Ziel.
/// </summary>
public sealed class HistoryDemo : IDemoSeeder
{
    /// <inheritdoc/>
    public int Order => 910;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var random = new Random(17); // gleicher Verlauf bei jedem Start
        var now = context.Get<Clock>().Now;
        var printers = (await context.Get<IPrinterDirectory>().ListAsync(context.System, PrinterRight.See, ct)).ToDictionary(p => p.Name, StringComparer.Ordinal);
        await OutagesAsync(context, random, printers, now, ct);
        await ResolveAsync(context, random, now, ct);
        await InspectAsync(context, random, ct);
        await ViewsAsync(context, ct);
        await AlertsAsync(context, printers, ct);
    }

    /// <summary>Störungen der Drucker, die wieder vorbei sind.</summary>
    private static async Task OutagesAsync(DemoContext context, Random random, Dictionary<string, PrinterInfo> printers, DateTimeOffset now, CancellationToken ct)
    {
        var log = context.Get<IEventLog>();
        var devices = printers.Values.Where(p => p.Connection != PrinterConnection.Group).OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
        string[] faults = ["printers.reason.paperOut", "printers.reason.headOpen", "printers.reason.ribbonOut"];
        await context.Get<Db>().WriteAsync(async tx =>
        {
            for (var back = PrintingDemo.Days - 1; back > 0; back -= 2 + random.Next(4))
            {
                var printer = devices[random.Next(devices.Length)];
                var at = now.AddDays(-back).AddMinutes(-random.Next(360));
                var offline = random.Next(3) == 0;
                var entry = new OperationalEvent("printers", offline ? "printer.offline" : "printer.error", EventSeverity.Error)
                {
                    Args = new Dictionary<string, object?> { ["printer"] = printer.Name, ["reasons"] = new[] { new LocalizedText(offline ? PrinterReasons.NoAnswer : faults[random.Next(faults.Length)]) } },
                    Printer = new NamedRef(printer.Id, printer.Name), PrinterGroupId = printer.GroupId, OccurredAt = at, ConditionKey = $"demo.printer:{printer.Id}",
                };
                await log.AppendAsync(tx, entry);
                await log.AppendAsync(tx, entry with
                {
                    Type = offline ? "printer.online" : "printer.recovered", Severity = EventSeverity.Info, Resolved = true, OccurredAt = at.AddMinutes(4 + random.Next(50)),
                    Args = new Dictionary<string, object?> { ["printer"] = printer.Name },
                });
            }
            await log.AppendAsync(tx, new OperationalEvent("client", "log.entry", EventSeverity.Warning)
            {
                Args = new Dictionary<string, object?> { ["message"] = "Das Farbband von „Linie 1 Typenschild“ reicht noch für etwa 200 Etiketten." }, Computer = "LINIE-1", OccurredAt = now.AddHours(-3),
            });
        }, ct);
    }

    /// <summary>Ältere Fehler sind schon erledigt.</summary>
    private static async Task ResolveAsync(DemoContext context, Random random, DateTimeOffset now, CancellationToken ct)
    {
        var anna = await context.AsAsync(DemoAccounts.Administrator, ct);
        var history = context.Get<EventHistory>();
        var old = await context.Get<Db>().ReadAsync(r => r.QueryAsync<string>("SELECT id FROM history_events WHERE status = 'open' AND at < @limit AND source = 'printing' ORDER BY id", new { limit = now.AddDays(-3) }), ct);
        foreach (var id in old) await history.ResolveAsync(anna, id, random.Next(2) == 0 ? "Netzwerkkabel getauscht, danach neu gedruckt" : null, ct);
    }

    /// <summary>Die Prüfplaketten hat ein Prüfgerät gelesen.</summary>
    private static async Task InspectAsync(DemoContext context, Random random, CancellationToken ct)
    {
        var jobs = await context.Get<Db>().ReadAsync(r => r.QueryAsync<string>(
            "SELECT id FROM history_jobs WHERE template_name = 'Prüfplakette' AND state IN ('sent', 'printed') AND labels <= 20 ORDER BY id DESC LIMIT 12"), ct);
        foreach (var id in jobs)
        {
            var bad = random.Next(6) == 0 ? 1 : 0;
            var labels = (await context.Get<JobHistory>().LabelsAsync(context.System, id, 1, 20, ct)).Items.Count;
            if (labels > 0) await context.Get<JobHistory>().InspectAsync(context.System, id, [.. Enumerable.Range(1, labels).Select(i => new InspectionInput(i, i != bad, i != bad ? "A" : "D", i != bad ? null : "Kontrast zu gering"))], ct);
        }
    }

    private static async Task ViewsAsync(DemoContext context, CancellationToken ct)
    {
        var admin = await context.AsAsync(DemoAccounts.Administrator, ct);
        var views = context.Get<HistoryViews>();
        await views.CreateAsync(admin, new HistoryViewInput { List = "history.jobs", Name = "Gescheitert, letzte 30 Tage", Shared = true, Query = new Dictionary<string, string> { ["createdAt"] = "last30d", ["state"] = "failed,unclear" } }, ct);
        await views.CreateAsync(admin, new HistoryViewInput { List = "reports", Name = "Druckmengen Vormonat", Shared = true, Query = new Dictionary<string, string> { ["by"] = "printer", ["period"] = "lastMonth", ["chart"] = "rank" } }, ct);
    }

    private static async Task AlertsAsync(DemoContext context, IReadOnlyDictionary<string, PrinterInfo> printers, CancellationToken ct)
    {
        var admin = await context.AsAsync(DemoAccounts.Administrator, ct);
        var rules = context.Get<AlertRules>();
        var dispatch = new MailRecipient { GroupId = context.GroupIds["Versand"] };
        await rules.CreateAsync(admin, new AlertRuleInput
        {
            Name = "Drucker steht", Definition = new AlertDefinition { PrinterDownMinutes = 10, QueueMinutes = 30, Recipients = [dispatch, new MailRecipient { Address = "werkstatt@example.com" }] },
        }, ct);
        await rules.CreateAsync(admin, new AlertRuleInput
        {
            Name = "Fehler beim Drucken", Definition = new AlertDefinition { Events = new AlertEventTrigger { MinSeverity = EventSeverity.Error, Types = ["job.failed", "job.unclear", "printer.error"] }, CooldownMinutes = 60, Recipients = [new MailRecipient { UserId = context.UserIds[DemoAccounts.Administrator] }] },
        }, ct);
        await rules.CreateAsync(admin, new AlertRuleInput
        {
            Name = "Server braucht Hilfe", Definition = new AlertDefinition { TaskFailed = true, StorageBelowGigabytes = 5, Recipients = [new MailRecipient { UserId = context.UserIds[DemoAccounts.Administrator] }] },
        }, ct);
        await rules.CreateAsync(admin, new AlertRuleInput
        {
            Name = "Linie 1, Nachtschicht", Enabled = false, Definition = new AlertDefinition { PrinterDownMinutes = 5, PrinterIds = [printers["Linie 1 Typenschild"].Id], Recipients = [new MailRecipient { Address = "nachtschicht@example.com" }] },
        }, ct);
        // Ausgeschaltet: Die Demo schickt nichts nach draußen
        await context.Get<WebhookService>().CreateAsync(admin, new WebhookInput("Ticketsystem", "https://tickets.example.com/setzerei", Enabled: false), ct);
    }
}
