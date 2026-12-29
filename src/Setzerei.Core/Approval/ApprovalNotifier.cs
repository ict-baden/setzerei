// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Approval;

/// <summary>Eine Fassung hat einen Schritt erreicht; <paramref name="Recipients"/> ersetzt die eingestellten Empfänger der Mail.</summary>
internal sealed record StepReached(FileRow File, string Path, string Revision, StateRow State, Workflow Workflow, WorkflowStep Step, PrincipalRef By, string? Comment, IReadOnlyList<MailRecipient>? Recipients = null);

/// <summary>Der Server hat etwas Vorgemerktes gestrichen; <paramref name="By"/> hat den Ablauf geändert oder ist der Server selbst.</summary>
internal sealed record PlanDropped(FileRow File, string Path, string Revision, StateRow State, Workflow Workflow, CanceledPlan Plan, PrincipalRef By);

/// <summary>
/// Benachrichtigt nach einem Wechsel. Mehrere Dateien auf einmal ergeben je Person eine Mail. Ein Fehler hier ändert am Wechsel nichts.
/// </summary>
internal sealed class ApprovalNotifier(Db db, IMailQueue mails, IPrincipalDirectory directory, IAccessFactory accounts, ILogger<ApprovalNotifier> log)
{
    /// <summary>So viele Personen mit passender Rolle werden höchstens geprüft.</summary>
    private const int MaxPeople = 200;

    private const int MaxListed = 20;

    /// <summary>Schickt die Mails zu einem Wechsel.</summary>
    public async Task SendAsync(IReadOnlyList<StepReached> reached)
    {
        if (reached.Count == 0) return;
        try
        {
            if (!await mails.IsConfiguredAsync()) return;
            foreach (var group in reached.GroupBy(r => (r.Workflow.Id, r.Step.Id, r.By.Id, r.Recipients is null ? null : SetzereiJson.Write(r.Recipients))))
            {
                var items = group.ToList();
                foreach (var (to, files) in await RecipientsAsync(items)) await db.WriteAsync(tx => mails.EnqueueAsync(tx, Message(to, files)));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Benachrichtigung zur Freigabe von {Count} Dateien gescheitert.", reached.Count);
        }
    }

    /// <summary>
    /// Sagt dem, der etwas vorgemerkt hat, dass es nicht stattfindet. Kann er sich nicht mehr anmelden, erfahren es die, die jetzt entscheiden
    /// können; sonst fiele erst am Drucker auf, dass die Freigabe fehlt.
    /// </summary>
    public async Task SendAsync(IReadOnlyList<PlanDropped> dropped)
    {
        if (dropped.Count == 0) return;
        try
        {
            if (!await mails.IsConfiguredAsync()) return;
            foreach (var group in dropped.GroupBy(d => (d.Plan.Row.CreatedBy, d.Plan.Row.TransitionId, d.Plan.Reason)))
            {
                var people = new Dictionary<string, List<PlanDropped>>(StringComparer.Ordinal);
                var planner = PrincipalRef.FromColumn(group.Key.CreatedBy);
                var active = planner is { Kind: ActorKind.User, Id: { } id } && await accounts.ForUserAsync(id) is not null;
                foreach (var item in group)
                {
                    foreach (var person in active ? [planner!.Id!] : await InsteadAsync(item))
                    {
                        if (person == item.By.Id) continue;
                        if (!people.TryGetValue(person, out var list)) people[person] = list = [];
                        list.Add(item);
                    }
                }
                foreach (var same in people.GroupBy(p => string.Join('|', p.Value.Select(i => i.Plan.Row.Id))))
                {
                    var message = Message([.. same.Select(p => new MailRecipient { UserId = p.Key })], same.First().Value, planner);
                    await db.WriteAsync(tx => mails.EnqueueAsync(tx, message));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Benachrichtigung zu {Count} gestrichenen Wechseln gescheitert.", dropped.Count);
        }
    }

    private async Task<IReadOnlyList<string>> InsteadAsync(PlanDropped item)
    {
        if (item.Workflow.Step(item.State.StepId) is not { } step) return [];
        var participants = await db.ReadAsync(r => ApprovalEngine.ParticipantsAsync(r, item.State.RevisionId));
        return [.. (await NextAsync(item.Workflow, step, item.File.FolderId, item.State, participants, MaxPeople)).Select(p => p.Id)];
    }

    /// <summary>Personen, die eine Fassung aus ihrem jetzigen Schritt voranbringen können. Administratoren stehen nur darin, wenn sie auch eine der Rollen haben.</summary>
    public async Task<IReadOnlyList<PrincipalInfo>> NextAsync(Workflow workflow, WorkflowStep step, string? folderId, StateRow state, IReadOnlyList<NamedRef> participants, int max, CancellationToken ct = default)
    {
        var forward = ApprovalRules.Forward(workflow, step);
        var roles = forward.SelectMany(t => t.RoleIds).Distinct().ToList();
        if (roles.Count == 0) return [];
        var found = new List<PrincipalInfo>();
        foreach (var person in (await directory.UsersInRolesAsync(roles, ct)).Take(MaxPeople))
        {
            if (found.Count >= max) break;
            if (await accounts.ForUserAsync(person.Id, ct) is not { } access) continue;
            if (forward.Any(t => t.RoleIds.Any(access.RoleIds.Contains) && ApprovalRules.Refusal(access, t, folderId, state, participants) is null)) found.Add(person);
        }
        return found;
    }

    private async Task<IReadOnlyList<(IReadOnlyList<MailRecipient> To, IReadOnlyList<StepReached> Files)>> RecipientsAsync(IReadOnlyList<StepReached> items)
    {
        var step = items[0].Step;
        if (items[0].Recipients is { Count: > 0 } chosen) return [(chosen, items)];
        if (step.Notify == StepNotification.None) return [];
        if (step.Notify == StepNotification.List) return step.Recipients.Count == 0 ? [] : [(step.Recipients, items)];

        // Jede Person bekommt nur, was sie angeht; wer dasselbe bekommt, teilt sich eine Mail.
        var files = new Dictionary<string, List<StepReached>>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            IEnumerable<string> people;
            if (item.Workflow.Waits(step))
            {
                var participants = await db.ReadAsync(r => ApprovalEngine.ParticipantsAsync(r, item.State.RevisionId));
                people = (await NextAsync(item.Workflow, step, item.File.FolderId, item.State, participants, MaxPeople)).Select(p => p.Id);
            }
            else people = item.State.AuthorId is { } author ? [author] : [];
            foreach (var person in people.Where(p => p != item.By.Id))
            {
                if (!files.TryGetValue(person, out var list)) files[person] = list = [];
                list.Add(item);
            }
        }
        return [.. files.GroupBy(f => string.Join('|', f.Value.Select(i => i.State.RevisionId))).Select(g => ((IReadOnlyList<MailRecipient>)[.. g.Select(f => new MailRecipient { UserId = f.Key })], (IReadOnlyList<StepReached>)g.First().Value))];
    }

    private static MailMessage Message(IReadOnlyList<MailRecipient> to, IReadOnlyList<StepReached> files)
    {
        var first = files[0];
        var kind = first.Step.Status switch { ApprovalStatus.Published => "released", ApprovalStatus.InWork => "returned", _ => first.Workflow.Waits(first.Step) ? "waiting" : "withdrawn" };
        var listed = Listed([.. files.Select(f => (f.Path, f.Revision))]);
        return new MailMessage
        {
            Kind = $"approval.{kind}", To = to, SubjectKey = $"mail.approval.{kind}.subject", BodyKey = first.Comment is null ? $"mail.approval.{kind}.body" : $"mail.approval.{kind}.commented",
            Args = new Dictionary<string, object?>
            {
                ["count"] = files.Count, ["name"] = first.File.Name, ["files"] = listed, ["by"] = first.By.Name, ["comment"] = first.Comment,
                ["step"] = ApprovalGate.StepText(first.Step), ["workflow"] = ApprovalGate.NameText(first.Workflow.Name, first.Workflow.NameKey),
            },
            Link = (kind == "waiting", files.Count > 1) switch { (true, true) => "#/aufgaben", (true, false) => $"#/aufgaben/{first.File.Id}", (false, true) => "#/vorlagen", _ => $"#/vorlagen/datei/{first.File.Id}" },
        };
    }

    private static MailMessage Message(IReadOnlyList<MailRecipient> to, IReadOnlyList<PlanDropped> dropped, PrincipalRef? planner)
    {
        var first = dropped[0];
        return new MailMessage
        {
            Kind = "approval.canceled", To = to, SubjectKey = "mail.approval.canceled.subject", BodyKey = "mail.approval.canceled.body",
            Args = new Dictionary<string, object?>
            {
                ["count"] = dropped.Count, ["name"] = first.File.Name, ["files"] = Listed([.. dropped.Select(f => (f.Path, f.Revision))]), ["reason"] = new LocalizedText(first.Plan.Reason), ["by"] = planner?.Name ?? "",
                ["action"] = first.Plan.Transition is { } transition ? ApprovalGate.NameText(transition.Name, transition.NameKey) : new LocalizedText("approval.canceled.gone"),
            },
            Link = dropped.Count > 1 ? "#/aufgaben" : first.State.StepId == first.Workflow.Initial.Id || first.File.PublishedId == first.State.RevisionId ? $"#/vorlagen/datei/{first.File.Id}" : $"#/aufgaben/{first.File.Id}",
        };
    }

    private static string Listed(IReadOnlyList<(string Path, string Revision)> files) =>
        string.Join("\n", files.Take(MaxListed).Select(f => $"{f.Path} ({f.Revision})")) + (files.Count > MaxListed ? $"\n… (+{files.Count - MaxListed})" : "");
}
