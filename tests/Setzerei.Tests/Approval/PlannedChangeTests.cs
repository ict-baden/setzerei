// SPDX-License-Identifier: MIT
using MimeKit;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Tests.Library;
using Setzerei.Tests.Operations;

namespace Setzerei.Tests.Approval;

/// <summary>Vorgemerktes gilt nur, solange es heute noch jemand so vormerken dürfte.</summary>
public sealed class PlannedChangeTests
{
    private static Optional<T?> Some<T>(T value) => new(value, true);

    /// <summary>Vorlage, deren Freigabe Frank für in einem Tag vorgemerkt hat; auf Wunsch samt Rücknahme nach fünf Tagen.</summary>
    private static async Task<(FileDetail File, WorkflowItem Workflow)> PlannedAsync(ApprovalBench bench, bool withdrawal = false)
    {
        var (_, workflow) = await bench.FolderAsync("Aktion", BuiltInWorkflows.Withdrawal);
        var file = await bench.Server.PutAsync("Aktion/Preis.plakette", Samples.Template("Neu"), bench.Greta);
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        var now = bench.Server.Time.GetUtcNow();
        await bench.MoveAsync(bench.Frank, file.Id, "released", change: i => i with { DueAt = now.AddDays(1), Follow = withdrawal ? [new(Step(workflow, "withdrawn").Id, now.AddDays(5))] : [] });
        return (file, await bench.Workflows.GetAsync(bench.System, workflow.Id));
    }

    private static WorkflowStep Step(WorkflowItem workflow, string key) => workflow.Steps.Single(s => s.NameKey == "approval.builtIn.step." + key);

    private static WorkflowInput Steps(WorkflowItem workflow, Func<WorkflowStep, WorkflowStep> change) => new() { Steps = Some<IReadOnlyList<WorkflowStep>>([.. workflow.Steps.Select(change)]) };

    private static WorkflowInput Transitions(WorkflowItem workflow, Func<WorkflowTransition, WorkflowTransition> change) => new() { Transitions = Some<IReadOnlyList<WorkflowTransition>>([.. workflow.Transitions.Select(change)]) };

    private static async Task LockAsync(ApprovalBench bench, IAccess person)
    {
        var users = bench.Server.Get<UserService>();
        var user = await users.GetAsync(bench.System, person.Actor.Id!);
        await users.UpdateAsync(bench.System, user.Id, new UserUpdate { Status = new Optional<string>("locked", true) }, user.Version);
    }

    private static async Task<IReadOnlyList<(string Kind, string? Reason)>> HistoryAsync(ApprovalBench bench, string fileId) =>
        [.. (await bench.Service.FileAsync(bench.System, fileId)).History.Select(h => (EnumText.Of(h.Kind), h.Reason))];

    private static async Task AssertCanceledAsync(ApprovalBench bench, string fileId, string reason, int count = 1)
    {
        Assert.Equal(Enumerable.Repeat("scheduleCanceled", count), (await HistoryAsync(bench, fileId)).Take(count).Select(h => h.Kind));
        Assert.Contains(await HistoryAsync(bench, fileId), h => h.Reason == reason);
        bench.Server.Time.Advance(TimeSpan.FromDays(2));
        Assert.Equal(0, await bench.Service.RunDueAsync());
        Assert.Null((await bench.FileAsync(fileId)).PublishedRevision);
        Assert.Equal("approval", await bench.StepAsync(fileId));
        await bench.Library.GetForPrintAsync(bench.Olga, fileId).Throws(CommonErrors.NotFound); // für Olga gibt es sie noch gar nicht
    }

    [DbTheory]
    public async Task A_signature_required_later_cancels_what_was_planned_without_one(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (file, workflow) = await PlannedAsync(bench, withdrawal: true);
        var changed = await bench.Workflows.UpdateAsync(bench.System, workflow.Id, Steps(workflow, s => s.Status == ApprovalStatus.Published ? s with { Signature = true, Meaning = "Geprüft." } : s), workflow.Version);
        Assert.Contains(await HistoryAsync(bench, file.Id), h => h.Reason == "approval.canceled.before"); // auch die Rücknahme, die darauf folgen sollte
        Assert.Contains((await (await bench.Server.SignInAsync()).GetAsync("/audit?filter.area=approval").Ok())["items"]!.AsArray(), a => (string)a!["action"]! == "approval.scheduleCanceled");
        await AssertCanceledAsync(bench, file.Id, "approval.canceled.signature", 2);

        // Mit Unterschrift vorgemerkt bleibt es stehen, bis sich der Satz ändert.
        await bench.MoveAsync(bench.Frank, file.Id, "released", change: i => i with { DueAt = bench.Server.Time.GetUtcNow().AddDays(1), Password = SetzereiFixture.Password });
        changed = await bench.Workflows.UpdateAsync(bench.System, workflow.Id, new WorkflowInput { Description = Some("Nur eine Bemerkung") }, changed.Version);
        Assert.Single((await bench.Service.FileAsync(bench.System, file.Id)).Draft!.Schedules);
        await bench.Workflows.UpdateAsync(bench.System, workflow.Id, Steps(changed, s => s.Status == ApprovalStatus.Published ? s with { Meaning = "Text und Codes geprüft." } : s), changed.Version);
        await AssertCanceledAsync(bench, file.Id, "approval.canceled.signature");
    }

    [DbTheory]
    public async Task Other_roles_or_a_stricter_four_eyes_rule_cancel_a_plan(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (file, workflow) = await PlannedAsync(bench);
        var reviewer = await bench.Server.BuiltInRoleAsync(BuiltInRoles.Reviewer);
        var approval = Step(workflow, "approval").Id;
        var changed = await bench.Workflows.UpdateAsync(bench.System, workflow.Id, Transitions(workflow, t => t.From == approval && t.To == Step(workflow, "released").Id ? t with { RoleIds = [reviewer] } : t), workflow.Version);
        await AssertCanceledAsync(bench, file.Id, "approval.canceled.rules");

        // Nora hat selbst gestaltet und merkt ohne Vier-Augen-Regel vor; danach kommt die Regel.
        var nora = await bench.PersonAsync("nora", BuiltInRoles.Approver, BuiltInRoles.Designer, BuiltInRoles.Reviewer);
        changed = await bench.Workflows.UpdateAsync(bench.System, workflow.Id, Transitions(changed, t => t with { OtherPerson = OtherPersonRule.None }), changed.Version);
        var own = await bench.Server.PutAsync("Aktion/Eigen.plakette", Samples.Template("Nora"), nora);
        await bench.MoveAsync(nora, own.Id, "approval");
        await bench.MoveAsync(nora, own.Id, "released", change: i => i with { DueAt = bench.Server.Time.GetUtcNow().AddDays(1) });
        await bench.Workflows.UpdateAsync(bench.System, workflow.Id, Transitions(changed, t => t.From == approval ? t with { OtherPerson = OtherPersonRule.WholeRun } : t), changed.Version);
        await AssertCanceledAsync(bench, own.Id, "approval.canceled.rules");
    }

    [DbTheory]
    public async Task What_a_locked_account_planned_is_not_carried_out_and_the_next_in_line_are_told(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (file, _) = await PlannedAsync(bench);
        await using var smtp = new FakeSmtp();
        await MailTests.ConfigureAsync(bench.Server, smtp);
        await LockAsync(bench, bench.Frank);
        bench.Server.Time.Advance(TimeSpan.FromDays(1.1));
        Assert.Equal(0, await bench.Service.RunDueAsync());
        Assert.Equal(("scheduleCanceled", "approval.canceled.planner"), (await HistoryAsync(bench, file.Id))[0]);
        Assert.Equal("approval", await bench.StepAsync(file.Id));
        await MailTests.UntilAsync(() => smtp.Received.Count >= 1);
        var (to, mail) = Assert.Single(smtp.Received.Select(m => (m.Item1, (MimeMessage)m.Item2)));
        Assert.Equal("fiona@example.com", to);
        Assert.Contains("Aktion/Preis.plakette", mail.TextBody);
        Assert.Contains("Frank", mail.TextBody);
        Assert.DoesNotContain("{", mail.TextBody + mail.Subject);
    }

    [DbTheory]
    public async Task The_planner_is_told_and_a_withdrawal_takes_place_whatever_happens(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (file, workflow) = await PlannedAsync(bench, withdrawal: true);
        bench.Server.Time.Advance(TimeSpan.FromDays(1.1));
        Assert.Equal(1, await bench.Service.RunDueAsync());
        var next = await bench.Server.PutAsync("Aktion/Zwei.plakette", Samples.Template("Zwei"), bench.Greta);
        await bench.MoveAsync(bench.Greta, next.Id, "approval");
        await bench.MoveAsync(bench.Frank, next.Id, "released", change: i => i with { DueAt = bench.Server.Time.GetUtcNow().AddDays(1) });

        await using var smtp = new FakeSmtp();
        await MailTests.ConfigureAsync(bench.Server, smtp);
        var reviewer = await bench.Server.BuiltInRoleAsync(BuiltInRoles.Reviewer);
        await bench.Workflows.UpdateAsync(bench.System, workflow.Id, new WorkflowInput
        {
            Steps = Steps(workflow, s => s.Initial ? s : s with { Signature = true }).Steps, Transitions = Transitions(workflow, t => t with { RoleIds = [reviewer], OtherPerson = OtherPersonRule.WholeRun }).Transitions,
        }, workflow.Version);
        await MailTests.UntilAsync(() => smtp.Received.Count >= 1);
        Assert.Equal("frank@example.com", Assert.Single(smtp.Received).Item1);
        Assert.Contains("Zwei.plakette", smtp.Received.First().Item2.Subject);

        // Die Rücknahme steht noch und kommt, obwohl Frank sie so nicht mehr vormerken dürfte und gesperrt ist.
        await LockAsync(bench, bench.Frank);
        bench.Server.Time.Advance(TimeSpan.FromDays(5));
        Assert.Equal(1, await bench.Service.RunDueAsync());
        Assert.Null((await bench.FileAsync(file.Id)).PublishedRevision);
    }

    [DbTheory]
    public async Task A_step_removed_while_others_decide_never_leaves_a_file_without_a_step(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (_, workflow) = await bench.FolderAsync("Versand", BuiltInWorkflows.Review);
        workflow = await bench.Workflows.GetAsync(bench.System, workflow.Id);
        var files = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            var file = await bench.Server.PutAsync($"Versand/{i}.plakette", Samples.Template($"{i}"), bench.Greta);
            files.Add(file.Id);
        }
        var approver = await bench.Server.BuiltInRoleAsync(BuiltInRoles.Approver);
        var (draft, review, approval, released) = (Step(workflow, "draft"), Step(workflow, "review"), Step(workflow, "approval"), Step(workflow, "released"));
        for (var round = 0; round < 12; round++)
        {
            var step = round == 0 ? "review" : "Prüfung";
            var changes = files.Select(id => Task.Run(async () =>
            {
                try
                {
                    await bench.MoveAsync(bench.Greta, id, step);
                }
                catch (Exception ex) when (ex is ApiException or InvalidOperationException)
                {
                    // Den Schritt gibt es dann schon nicht mehr; hier zählt nur, dass nichts dazwischen hängen bleibt.
                }
            })).ToList();
            var rebuild = Task.Run(() => bench.Workflows.UpdateAsync(bench.System, workflow.Id, new WorkflowInput
            {
                Steps = Some<IReadOnlyList<WorkflowStep>>([draft, approval, released]),
                Transitions = Some<IReadOnlyList<WorkflowTransition>>(
                    [new WorkflowTransition { From = draft.Id, To = approval.Id, Name = "Vorlegen", RoleIds = [approver] }, new WorkflowTransition { From = approval.Id, To = released.Id, Name = "Freigeben", RoleIds = [approver] }]),
                Replacements = new Dictionary<string, string> { [review.Id] = draft.Id },
            }, workflow.Version));
            await Task.WhenAll([rebuild, .. changes]);

            Assert.Equal(0, await bench.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM approval_states s WHERE NOT EXISTS (SELECT 1 FROM approval_steps x WHERE x.id = s.step_id)")));
            foreach (var id in files) Assert.Equal("draft", await bench.StepAsync(id));

            // Zurück auf Anfang mit dem alten Schritt unter neuer Kennung.
            var restored = new WorkflowStep { Id = "neu", Name = "Prüfung", Status = ApprovalStatus.Locked };
            workflow = await bench.Workflows.UpdateAsync(bench.System, workflow.Id, new WorkflowInput
            {
                Steps = Some<IReadOnlyList<WorkflowStep>>([draft, restored, approval, released]),
                Transitions = Some<IReadOnlyList<WorkflowTransition>>(
                [
                    new WorkflowTransition { From = draft.Id, To = "neu", Name = "Prüfen", RoleIds = [approver, await bench.Server.BuiltInRoleAsync(BuiltInRoles.Designer)] }, new WorkflowTransition { From = "neu", To = approval.Id, Name = "Weiter", RoleIds = [approver] },
                    new WorkflowTransition { From = approval.Id, To = released.Id, Name = "Freigeben", RoleIds = [approver] },
                ]),
            }, rebuild.Result.Version);
            review = workflow.Steps.Single(s => s.Name == "Prüfung");
        }
    }
}
