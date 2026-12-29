// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Tests.History;
using Setzerei.Tests.Library;

namespace Setzerei.Tests.Approval;

/// <summary>Weg einer Fassung vom Entwurf bis zur Freigabe und zurück.</summary>
public sealed class ApprovalTests
{
    [DbTheory]
    public async Task A_template_is_printable_only_after_someone_else_approved_it(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Versand");
        var file = await bench.Server.PutAsync("Versand/a.plakette", Samples.Template("Eins"), bench.Greta);
        Assert.Equal((ApprovalStatus.InWork, "approval.builtIn.step.draft"), (file.State!.Status, file.State.StepNameKey));
        await bench.Library.GetForPrintAsync(bench.Greta, file.Id, "latest").Throws(ApprovalErrors.NotReleased);
        await bench.Library.GetForPrintAsync(bench.System, file.Id, "latest").Throws(ApprovalErrors.NotReleased);
        await bench.Library.GetForPrintAsync(bench.Olga, file.Id).Throws(CommonErrors.NotFound);

        await bench.MoveAsync(bench.Greta, file.Id, "approval", null);
        await bench.Server.Files().CheckOutAsync(bench.Greta, file.Id).Throws(ApprovalErrors.InReview);
        await bench.Server.Files().SaveAsync(bench.Greta, file.Id, Samples.Template("X"), null, null).Throws(ApprovalErrors.InReview);
        await bench.MoveAsync(bench.Greta, file.Id, "released").Throws(ApprovalErrors.RoleMissing);
        await bench.MoveAsync(bench.Frank, file.Id, "released", "In Ordnung");

        var released = await bench.FileAsync(file.Id, bench.Olga);
        Assert.Equal(("1.0", "1.0", ApprovalStatus.Published), (released.Revision, released.PublishedRevision, released.State!.Status));
        await bench.Library.GetForPrintAsync(bench.Olga, file.Id);

        // Der nächste Entwurf ändert nichts daran, was gedruckt wird.
        await bench.Server.Files().SaveAsync(bench.Greta, file.Id, Samples.Template("Zwei"), null, null);
        Assert.Equal(("1.1", "1.0"), ((await bench.FileAsync(file.Id)).Revision, (await bench.Library.GetForPrintAsync(bench.Olga, file.Id)).Revision));
        var first = (await bench.Server.Files().RevisionsAsync(bench.System, file.Id)).Single(r => r.Number == "1.0").Id;
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        await bench.MoveAsync(bench.Frank, file.Id, "released");
        Assert.Equal("2.0", (await bench.Library.GetForPrintAsync(bench.Olga, file.Id)).Revision);
        await bench.Library.GetForPrintAsync(bench.Greta, file.Id, first).Throws(ApprovalErrors.Superseded);
        await bench.Library.GetForPrintAsync(bench.Olga, file.Id, first).Throws(LibraryErrors.DraftsForbidden);

        var history = (await bench.Service.FileAsync(bench.System, file.Id)).History;
        Assert.Equal(["changed", "changed", "changed", "changed", "started", "started", "superseded"], history.Select(h => EnumText.Of(h.Kind)).Order());
        Assert.Contains(history, h => h is { Comment: "In Ordnung", By.Name: "Frank", ToStatus: ApprovalStatus.Published, Revision: "1.0" });
        // Bediener sehen nur, dass und wann freigegeben wurde.
        var seen = await bench.Service.FileAsync(bench.Olga, file.Id);
        Assert.Null(seen.Draft);
        Assert.Equal([ApprovalEventKind.Changed], seen.History.Select(h => h.Kind));
    }

    [DbTheory]
    public async Task Everyone_involved_is_excluded_from_approving(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Produktion", BuiltInWorkflows.Review);
        var file = await bench.Server.PutAsync("Produktion/a.plakette", Samples.Template("Eins"), bench.Greta);
        await bench.MoveAsync(bench.Greta, file.Id, "review");
        await bench.MoveAsync(bench.Fiona, file.Id, "approval");
        await bench.MoveAsync(bench.Fiona, file.Id, "released").Throws(ApprovalErrors.OtherPerson); // hat schon geprüft
        Assert.Equal((0, 1), ((await bench.Service.SummaryAsync(bench.Fiona)).Mine, (await bench.Service.SummaryAsync(bench.Frank)).Mine));
        Assert.Equal(["Frank"], (await bench.Service.FileAsync(bench.System, file.Id)).Draft!.Next.Select(n => n.Name));

        // Nach der Rückgabe beginnt der Durchlauf neu; wer eine Fassung beiträgt, darf sie auch als Administrator nicht freigeben.
        await bench.MoveAsync(bench.Frank, file.Id, "draft", null).Throws(CommonErrors.Invalid);
        await bench.MoveAsync(bench.Frank, file.Id, "draft", "Bitte Schrift größer");
        Assert.Equal("Bitte Schrift größer", (await bench.Service.FileAsync(bench.Greta, file.Id)).Draft!.Comment);
        var boss = await bench.PersonAsync("boss", BuiltInRoles.Administrator);
        await bench.Server.Files().SaveAsync(boss, file.Id, Samples.Template("Zwei"), null, null);
        await bench.Server.Files().SaveAsync(bench.Greta, file.Id, Samples.Template("Drei"), null, null);
        await bench.MoveAsync(bench.Greta, file.Id, "review");
        await bench.MoveAsync(bench.Pavel, file.Id, "approval");
        await bench.MoveAsync(boss, file.Id, "released").Throws(ApprovalErrors.OtherPerson);
        await bench.MoveAsync(bench.Pavel, file.Id, "released").Throws(ApprovalErrors.RoleMissing);
        await bench.MoveAsync(bench.Fiona, file.Id, "released"); // die Prüfung von vorhin zählt nicht mehr
        Assert.Equal("released", await bench.StepAsync(file.Id, released: true));
    }

    [DbTheory]
    public async Task The_other_person_rule_can_look_at_the_last_change_only_or_be_off(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (_, workflow) = await bench.FolderAsync("Versand");
        var both = await bench.PersonAsync("beide", BuiltInRoles.Designer, BuiltInRoles.Approver);
        var file = await bench.Server.PutAsync("Versand/a.plakette", Samples.Template(), bench.Greta);
        await bench.MoveAsync(both, file.Id, "approval");
        await bench.MoveAsync(both, file.Id, "released").Throws(ApprovalErrors.OtherPerson);
        await SetRuleAsync(OtherPersonRule.LastChange);
        await bench.MoveAsync(both, file.Id, "released").Throws(ApprovalErrors.OtherPerson);
        Assert.Equal(0, (await bench.Service.SummaryAsync(both)).Mine);
        await SetRuleAsync(OtherPersonRule.None);
        Assert.Equal(1, (await bench.Service.SummaryAsync(both)).Mine);
        await bench.MoveAsync(both, file.Id, "released");

        async Task SetRuleAsync(OtherPersonRule rule)
        {
            workflow = await bench.Workflows.GetAsync(bench.System, workflow.Id);
            workflow = await bench.Workflows.UpdateAsync(bench.System, workflow.Id, new WorkflowInput { Transitions = new Optional<IReadOnlyList<WorkflowTransition>?>([.. workflow.Transitions.Select(t => t with { OtherPerson = rule })], true) }, workflow.Version);
        }
    }

    [DbTheory]
    public async Task Lists_show_what_each_person_can_do(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (folder, _) = await bench.FolderAsync("Versand", BuiltInWorkflows.Withdrawal);
        var ids = new List<string>();
        foreach (var name in new[] { "a", "b", "c" }) ids.Add((await bench.Server.PutAsync($"Versand/{name}.plakette", Samples.Template(name), bench.Greta, comment: $"Notiz {name}")).Id);
        Assert.Equal((0, 3, 0, 0), Numbers(await bench.Service.SummaryAsync(bench.Greta)));
        await bench.MoveAsync(bench.Greta, ids[0], "approval", "Eilt");
        await bench.MoveAsync(bench.Greta, ids[1], "approval");
        Assert.Equal((0, 1, 0, 2), Numbers(await bench.Service.SummaryAsync(bench.Greta)));
        Assert.Equal((2, 0, 0, 2), Numbers(await bench.Service.SummaryAsync(bench.Frank)));
        Assert.Equal((0, 0, 0, 0), Numbers(await bench.Service.SummaryAsync(bench.Olga)));

        var tasks = (await bench.Service.TasksAsync(bench.Frank, ApprovalView.Mine, new ListQuery())).Items;
        Assert.Equal(["Versand/a.plakette", "Versand/b.plakette"], tasks.Select(t => t.Path));
        Assert.Equal(("Eilt", "Greta", "Notiz a", null), (tasks[0].Comment, tasks[0].Author!.Name, tasks[0].RevisionComment, tasks[0].ReleasedRevision));
        Assert.Equal(["go.approve", "go.return"], tasks[0].Transitions.Select(t => t.NameKey!["approval.builtIn.".Length..]).Order());
        Assert.Single((await bench.Service.TasksAsync(bench.Frank, ApprovalView.Mine, new ListQuery { Text = "eilt" })).Items);
        Assert.Equal(2, (await bench.Service.TasksAsync(bench.Greta, ApprovalView.Open, new ListQuery())).Items.Count);

        // Sammelfreigabe: Was sich seit dem Öffnen geändert hat, wird ausgelassen, der Rest geht weiter.
        await bench.MoveAsync(bench.Greta, ids[1], "draft", "Doch noch nicht");
        var bulk = await bench.Service.ChangeAsync(bench.Frank, new StepChangeInput { Items = [.. tasks.Select(t => new StepChangeItem(t.FileId, t.RevisionId, t.Step.Id))], To = tasks[0].Transitions.Single(t => t.Step.Status == ApprovalStatus.Published).To });
        Assert.Equal([true, false], bulk.Results.Select(r => r.Ok));
        Assert.Equal(ApprovalErrors.StateChanged.Code, bulk.Results[1].Error!.Code);
        await bench.Service.ChangeAsync(bench.Frank, new StepChangeInput { Items = [new(ids[0], tasks[0].RevisionId, tasks[0].Step.Id), new(ids[1], tasks[1].RevisionId, tasks[0].Transitions[0].To)], To = tasks[0].Transitions[0].To }).Throws(CommonErrors.Invalid);

        // Wer den Ordner nicht mehr sieht, sieht auch seine Aufgaben nicht.
        var role = await bench.Server.BuiltInRoleAsync(BuiltInRoles.Approver);
        await bench.MoveAsync(bench.Greta, ids[1], "approval");
        await bench.Server.Get<RoleService>().SetFolderRolesAsync(bench.System, folder, [new TargetRoleInput<FolderRight>(role, 1, [])]);
        Assert.Equal(0, (await bench.Service.SummaryAsync(await bench.AccessAsync(bench.Frank.Actor.Id!))).Mine);

        static (int, int, int, int) Numbers(ApprovalSummary s) => (s.Mine, s.Drafts, s.Scheduled, s.Open);
    }

    [DbTheory]
    public async Task Release_and_withdrawal_can_be_planned(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Aktion", BuiltInWorkflows.Withdrawal);
        var file = await bench.Server.PutAsync("Aktion/a.plakette", Samples.Template(), bench.Greta);
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        var (now, withdrawn) = (bench.Server.Time.GetUtcNow(), (await bench.WorkflowAsync(BuiltInWorkflows.Withdrawal)).Steps.Single(s => s.Name == "Withdrawn").Id);
        await bench.MoveAsync(bench.Frank, file.Id, "released", change: i => i with { DueAt = now.AddDays(-1) }).Throws(CommonErrors.Invalid);
        await bench.MoveAsync(bench.Frank, file.Id, "released", change: i => i with { DueAt = now.AddDays(2), Follow = [new(withdrawn, now.AddDays(1))] }).Throws(CommonErrors.Invalid);
        await bench.MoveAsync(bench.Frank, file.Id, "released", change: i => i with { DueAt = now.AddDays(1), Follow = [new(withdrawn, now.AddDays(5))] });
        Assert.Equal("approval", await bench.StepAsync(file.Id));
        Assert.Equal((0, 1), ((await bench.Service.SummaryAsync(bench.Fiona)).Mine, (await bench.Service.SummaryAsync(bench.Fiona)).Scheduled));
        Assert.Equal(2, (await bench.Service.FileAsync(bench.Frank, file.Id)).Draft!.Schedules.Count);
        Assert.Equal(0, await bench.Service.RunDueAsync());

        bench.Server.Time.Advance(TimeSpan.FromDays(1) + TimeSpan.FromSeconds(30));
        Assert.Equal(1, await bench.Service.RunDueAsync());
        await bench.Library.GetForPrintAsync(bench.Olga, file.Id);
        var entry = (await bench.Service.FileAsync(bench.Frank, file.Id)).History.First(h => h.Kind == ApprovalEventKind.Changed);
        Assert.Equal((false, "Frank", ActorKind.System), (entry.Late, entry.PlannedBy!.Name, entry.By!.Kind));

        // Die Rücknahme gilt ab ihrer Zeit, auch wenn der Server sie noch nicht ausgeführt hat.
        bench.Server.Time.Advance(TimeSpan.FromDays(4));
        await bench.Library.GetForPrintAsync(bench.Olga, file.Id).Throws(ApprovalErrors.Withdrawn);
        bench.Server.Time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await bench.Service.RunDueAsync());
        Assert.True((await bench.Service.FileAsync(bench.Frank, file.Id)).History.First(h => h.Kind == ApprovalEventKind.Changed).Late);
        Assert.Equal("withdrawn", await bench.StepAsync(file.Id));
        Assert.Equal((0, 0), ((await bench.Service.SummaryAsync(bench.Fiona)).Mine, (await bench.Service.SummaryAsync(bench.Fiona)).Open)); // Zurückgenommenes wartet auf niemanden
        Assert.Null((await bench.FileAsync(file.Id)).PublishedRevision);
    }

    [DbTheory]
    public async Task Planned_changes_end_with_a_new_revision_or_when_canceled(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Aktion", BuiltInWorkflows.Withdrawal);
        var file = await bench.Server.PutAsync("Aktion/a.plakette", Samples.Template(), bench.Greta);
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        await bench.MoveAsync(bench.Frank, file.Id, "released", change: i => i with { DueAt = bench.Server.Time.GetUtcNow().AddHours(1) });
        var schedule = (await bench.Service.FileAsync(bench.Greta, file.Id)).Draft!.Schedules.Single();
        Assert.False(schedule.CanCancel);
        await bench.Service.CancelScheduleAsync(bench.Greta, schedule.Id).Throws(ApprovalErrors.RoleMissing);
        await bench.Service.CancelScheduleAsync(bench.Fiona, schedule.Id);
        await bench.Service.CancelScheduleAsync(bench.Fiona, schedule.Id).Throws(CommonErrors.NotFound);

        // Zurück in den Entwurf: Was vorgemerkt war, passt nicht mehr und entfällt.
        await bench.MoveAsync(bench.Frank, file.Id, "released", change: i => i with { DueAt = bench.Server.Time.GetUtcNow().AddHours(1) });
        await bench.MoveAsync(bench.Greta, file.Id, "draft", "Fehler gefunden");
        bench.Server.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(0, await bench.Service.RunDueAsync());
        Assert.Equal("draft", await bench.StepAsync(file.Id));
        Assert.Equal(2, (await bench.Service.FileAsync(bench.Greta, file.Id)).History.Count(h => h.Kind == ApprovalEventKind.ScheduleCanceled));
    }

    [DbTheory]
    public async Task Withdrawing_works_while_someone_edits_the_next_revision(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Aktion", BuiltInWorkflows.Withdrawal);
        var file = await bench.ReleasedAsync("Aktion/a.plakette");
        await bench.Server.Files().SaveAsync(bench.Greta, file.Id, Samples.Template("Neu"), null, null);
        await bench.Server.Files().CheckOutAsync(bench.Greta, file.Id);
        await bench.MoveAsync(bench.Frank, file.Id, "withdrawn", "Rückruf", released: true);
        await bench.Library.GetForPrintAsync(bench.Greta, file.Id).Throws(ApprovalErrors.Withdrawn);
        await bench.Library.GetForPrintAsync(bench.Greta, file.Id, file.RevisionId).Throws(ApprovalErrors.Withdrawn);
        var approval = await bench.Service.FileAsync(bench.Greta, file.Id);
        Assert.Null(approval.Released);
        Assert.Equal("approval.builtIn.step.draft", approval.Draft!.Step.NameKey);
        await bench.MoveAsync(bench.Greta, file.Id, "approval").Throws(LibraryErrors.CheckedOut);
    }

    [DbTheory]
    public async Task Retiring_works_in_every_step_and_hides_the_file_from_readers(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Versand");
        var file = await bench.ReleasedAsync("Versand/a.plakette");
        await bench.Server.Files().SaveAsync(bench.Greta, file.Id, Samples.Template("Neu"), null, null);
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        await bench.Server.Files().UpdateAsync(bench.System, file.Id, new FileInput { Retired = true, Comment = "Produkt eingestellt" }, null);
        Assert.Empty((await bench.Server.Files().ListAsync(bench.Olga, new ListQuery(), new FileScope(null, true, false))).Items);
        await bench.Library.GetForPrintAsync(bench.Olga, file.Id).Throws(LibraryErrors.Retired);
        Assert.Equal(0, (await bench.Service.SummaryAsync(bench.Frank)).Mine);
        await bench.MoveAsync(bench.Frank, file.Id, "released").Throws(LibraryErrors.Retired);
        Assert.Contains("Produkt eingestellt", (await bench.Server.Files().HistoryAsync(bench.Greta, file.Id, 5)).First(e => e.Action == "file.retired").Details!.ToJsonString());
        await bench.Server.Files().UpdateAsync(bench.System, file.Id, new FileInput { Retired = false }, null);
        await bench.MoveAsync(bench.Frank, file.Id, "released");
    }

    [DbTheory]
    public async Task Switched_off_everything_new_is_released_and_open_approvals_can_be_finished(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Versand");
        var open = await bench.Server.PutAsync("Versand/offen.plakette", Samples.Template("offen"), bench.Greta);
        await bench.MoveAsync(bench.Greta, open.Id, "approval");
        await HistoryTests.SetAsync(bench.Server, "approval.general", v => v["enabled"] = false);
        var free = await bench.Server.PutAsync("Versand/frei.plakette", Samples.Template("frei"), bench.Greta);
        Assert.Equal(("1.0", null), (free.PublishedRevision, free.State));
        await bench.Library.GetForPrintAsync(bench.Greta, open.Id, "latest").Throws(ApprovalErrors.NotReleased);
        await bench.MoveAsync(bench.Frank, open.Id, "released");
        await bench.Library.GetForPrintAsync(bench.Olga, open.Id);

        // Wieder eingeschaltet gilt weiter, was inzwischen druckbar wurde; der nächste Entwurf braucht eine Freigabe.
        await HistoryTests.SetAsync(bench.Server, "approval.general", v => v["enabled"] = true);
        await bench.Server.Services.GetServices<IScheduledTask>().Single(t => t.Name == "approval.repair").RunAsync(default);
        Assert.Equal("released", await bench.StepAsync(free.Id, released: true));
        await bench.Library.GetForPrintAsync(bench.Olga, free.Id);
        await bench.Server.Files().SaveAsync(bench.Greta, free.Id, Samples.Template("neu"), null, null);
        Assert.Equal("draft", await bench.StepAsync(free.Id));
    }

    [Fact]
    public async Task Drafts_can_be_printed_for_a_trial_only_when_allowed()
    {
        await using var bench = await ApprovalBench.StartAsync();
        await bench.FolderAsync("Versand");
        var file = await bench.Server.PutAsync("Versand/a.plakette", Samples.Template(), bench.Greta);
        await HistoryTests.SetAsync(bench.Server, "approval.general", v => v["draftPrints"] = true);
        Assert.False((await bench.Library.GetForPrintAsync(bench.Greta, file.Id, "latest")).Published);
        await bench.Library.GetForPrintAsync(bench.Olga, file.Id, "latest").Throws(CommonErrors.NotFound);
        await bench.Server.Files().SaveAsync(bench.Greta, file.Id, Samples.Template("neu"), null, null);
        await bench.Library.GetForPrintAsync(bench.Greta, file.Id, file.RevisionId).Throws(ApprovalErrors.NotReleased); // nur der neueste
    }

    [Fact]
    public async Task Workstations_learn_how_long_they_may_print_without_the_server()
    {
        await using var bench = await ApprovalBench.StartAsync();
        await bench.FolderAsync("Aktion", BuiltInWorkflows.Withdrawal);
        var file = await bench.ReleasedAsync("Aktion/a.plakette");
        await bench.Server.PutAsync("Aktion/entwurf.plakette", Samples.Template(), bench.Greta);
        await HistoryTests.SetAsync(bench.Server, "approval.offline", v => v["days"] = 7);
        var now = bench.Server.Time.GetUtcNow();
        var item = Assert.Single((await bench.Service.OfflineAsync(bench.Olga, 100, null)).Items);
        Assert.Equal((file.Id, "1.0"), (item.FileId, item.Revision));
        Assert.Equal(7, (item.ValidUntil - now).TotalDays, 0.01);
        await bench.MoveAsync(bench.Frank, file.Id, "withdrawn", released: true, change: i => i with { DueAt = now.AddDays(2) });
        Assert.Equal(2, (Assert.Single((await bench.Service.OfflineAsync(bench.Olga, 100, null)).Items).ValidUntil - now).TotalDays, 0.01);
        await HistoryTests.SetAsync(bench.Server, "approval.offline", v => v["enabled"] = false);
        Assert.False((await bench.Service.OfflineAsync(bench.Olga, 100, null)).Enabled);
    }

    [Fact]
    public async Task After_a_restore_overdue_releases_are_not_made_up_for()
    {
        await using var bench = await ApprovalBench.StartAsync();
        await bench.FolderAsync("Aktion", BuiltInWorkflows.Withdrawal);
        var withdraw = await bench.ReleasedAsync("Aktion/weg.plakette");
        var release = await bench.Server.PutAsync("Aktion/neu.plakette", Samples.Template(), bench.Greta);
        await bench.MoveAsync(bench.Greta, release.Id, "approval");
        var due = bench.Server.Time.GetUtcNow().AddHours(1);
        await bench.MoveAsync(bench.Frank, release.Id, "released", change: i => i with { DueAt = due });
        await bench.MoveAsync(bench.Frank, withdraw.Id, "withdrawn", released: true, change: i => i with { DueAt = due });
        bench.Server.Time.Advance(TimeSpan.FromDays(3));
        await bench.Server.Db.WriteAsync(async tx =>
        {
            foreach (var cleanup in bench.Server.Services.GetServices<IRestoreCleanup>().Where(c => c.GetType().Name == "ApprovalRestoreCleanup")) await cleanup.RunAsync(tx, default);
        });
        Assert.Equal(1, await bench.Service.RunDueAsync());
        Assert.Equal(("approval", "withdrawn"), (await bench.StepAsync(release.Id), await bench.StepAsync(withdraw.Id)));
    }
}
