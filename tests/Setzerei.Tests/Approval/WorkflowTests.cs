// SPDX-License-Identifier: MIT
using System.Net;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Tests.Library;

namespace Setzerei.Tests.Approval;

/// <summary>Abläufe einrichten, ändern und Ordnern zuordnen; Verschieben zwischen Ordnern.</summary>
public sealed class WorkflowTests
{
    private static Optional<T?> Some<T>(T value) => new(value, true);

    private static WorkflowInput Two(string name, string role, params WorkflowStep[] more) => new()
    {
        Name = Some(name),
        Steps = Some<IReadOnlyList<WorkflowStep>>([new WorkflowStep { Id = "a", Name = "Arbeit", Status = ApprovalStatus.InWork, Initial = true }, new WorkflowStep { Id = "b", Name = "Fertig", Status = ApprovalStatus.Published }, .. more]),
        Transitions = Some<IReadOnlyList<WorkflowTransition>>([new WorkflowTransition { From = "a", To = "b", Name = "Freigeben", RoleIds = [role], OtherPerson = OtherPersonRule.None }]),
    };

    [DbTheory]
    public async Task Workflows_are_created_copied_changed_and_deleted_over_the_api(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var list = await admin.GetAsync("/approval/workflows").Ok();
        Assert.Equal(["Approval with withdrawal", "Review and approval", "Simple approval"], list["items"]!.AsArray().Select(w => (string)w!["name"]!));
        // Sortiert und gesucht wird nach den Namen, wie sie in der Sprache des Lesers heißen.
        var german = await admin.GetAsync("/approval/workflows?sort=name", ("Accept-Language", "de")).Ok();
        Assert.Equal(["approval.builtIn.simple", "approval.builtIn.withdrawal", "approval.builtIn.review"], german["items"]!.AsArray().Select(w => (string)w!["nameKey"]!));
        Assert.Equal("approval.builtIn.withdrawal", (string)Assert.Single((await admin.GetAsync("/approval/workflows?q=Rücknahme", ("Accept-Language", "de")).Ok())["items"]!.AsArray())!["nameKey"]!);
        Assert.Empty((await admin.GetAsync("/approval/workflows?q=Rücknahme", ("Accept-Language", "en")).Ok())["items"]!.AsArray());
        var roles = (await admin.GetAsync("/approval/roles").Ok())["items"]!.AsArray();
        Assert.Contains(roles, r => (string?)r!["nameKey"] == "security.role.reviewer" && (bool)r["active"]! && (int)r["members"]! == 0);

        var simple = list["items"]!.AsArray().Single(w => (string)w!["nameKey"]! == "approval.builtIn.simple")!;
        await admin.DeleteAsync($"/approval/workflows/{simple["id"]}", ("If-Match", $"\"{simple["version"]}\"")).Fails(ApprovalErrors.BuiltInWorkflow);

        var copy = await admin.PostAsync($"/approval/workflows/{simple["id"]}/copy", new { name = "Etiketten Export" }).Ok(HttpStatusCode.Created);
        var id = (string)copy["id"]!;
        Assert.False((bool)copy["builtIn"]!);
        Assert.Equal(3, copy["transitions"]!.AsArray().Count);
        await admin.PostAsync($"/approval/workflows/{simple["id"]}/copy", new { name = "etiketten export" }).Fails(CommonErrors.NameTaken);
        await admin.PatchAsync($"/approval/workflows/{id}", new { name = "Export" }).Fails(CommonErrors.VersionRequired);
        var changed = await admin.PatchAsync($"/approval/workflows/{id}", new { name = "Export", description = "Für Ausfuhr" }, ("If-Match", "\"1\"")).Ok();
        Assert.Equal(("Export", "Für Ausfuhr", 2), ((string)changed["name"]!, (string)changed["description"]!, (int)changed["version"]!));
        await admin.PatchAsync($"/approval/workflows/{id}", new { name = "Zu spät" }, ("If-Match", "\"1\"")).Fails(CommonErrors.Changed);
        await admin.DeleteAsync($"/approval/workflows/{id}", ("If-Match", "\"2\"")).Ok(HttpStatusCode.NoContent);
        await admin.GetAsync($"/approval/workflows/{id}").Fails(CommonErrors.NotFound);
        Assert.Equal(["approval.workflowDeleted", "approval.workflowUpdated", "approval.workflowCreated"],
            (await admin.GetAsync("/audit?filter.area=approval").Ok())["items"]!.AsArray().Select(a => (string)a!["action"]!));

        // Wer Abläufe nur sieht, ändert keine; wer sie nicht sieht, bekommt keine Aufgabenliste.
        var approver = await server.SignInWithAsync(Permissions.ApprovalView);
        await approver.GetAsync("/approval/workflows").Ok();
        await approver.PostAsync("/approval/workflows", new { name = "X" }).Fails(CommonErrors.Forbidden);
        // Empfänger wählt auch, wer keine Konten sehen darf; er bekommt nur die Namen.
        await approver.GetAsync("/principals?q=a").Fails(CommonErrors.Forbidden);
        var people = (await approver.GetAsync("/approval/recipients").Ok())["items"]!.AsArray();
        Assert.NotEmpty(people);
        Assert.All(people, p => Assert.True(p!["email"] is null && p["detail"] is null));
        var operators = await server.SignInWithAsync(Permissions.PrintSubmit);
        await operators.GetAsync("/approval/recipients").Fails(CommonErrors.Forbidden);
        await operators.GetAsync("/approval/tasks").Fails(CommonErrors.Forbidden);
        await operators.GetAsync("/approval/roles").Fails(CommonErrors.Forbidden);
        await approver.GetAsync("/approval/tasks?view=quer").Fails(CommonErrors.BadRequest);
    }

    [Fact]
    public async Task A_workflow_has_to_make_sense()
    {
        await using var bench = await ApprovalBench.StartAsync();
        var role = await bench.Server.BuiltInRoleAsync(BuiltInRoles.Approver);
        async Task<IReadOnlyDictionary<string, IReadOnlyList<FieldError>>> Problems(WorkflowInput input) => (await bench.Workflows.CreateAsync(bench.System, input).Throws(CommonErrors.Invalid)).Fields!;
        void Has(IReadOnlyDictionary<string, IReadOnlyList<FieldError>> fields, string field, string key) => Assert.Contains(fields.GetValueOrDefault(field) ?? [], e => e.Key == key);

        Has(await Problems(new WorkflowInput { Name = Some("Leer") }), "steps", "approval.check.initial");
        Has(await Problems(new WorkflowInput { Name = Some("Leer") }), "steps", "approval.check.published");
        Has(await Problems(Two("Rolle", "00000000000000000000000000000000")), "transitions.0.roleIds", "approval.check.roleUnknown");
        Has(await Problems(Two("Insel", role, new WorkflowStep { Id = "c", Name = "Insel", Status = ApprovalStatus.InWork })), "steps.2", "approval.check.unreachable");
        Has(await Problems(Two("Sackgasse", role, new WorkflowStep { Id = "c", Name = "Prüfung", Status = ApprovalStatus.Locked })), "steps.2", "approval.check.deadEnd");
        Has(await Problems(Two("Doppelt", role, new WorkflowStep { Id = "c", Name = "FERTIG", Status = ApprovalStatus.InWork })), "steps.2.name", "approval.check.stepName");
        Has(await Problems(Two("Liste", role) with { Transitions = Some<IReadOnlyList<WorkflowTransition>>([new WorkflowTransition { From = "a", To = "a", Name = "x", RoleIds = [role] }]) }), "transitions.0.to", "approval.check.transitionSelf");

        var made = await bench.Workflows.CreateAsync(bench.System, Two("Gut", role));
        Assert.Equal([ApprovalStatus.InWork, ApprovalStatus.Published], made.Steps.Select(s => s.Status));
        Assert.Equal((made.Steps[0].Id, made.Steps[1].Id), (made.Transitions[0].From, made.Transitions[0].To));
    }

    [DbTheory]
    public async Task Changing_a_workflow_takes_running_approvals_along(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (_, workflow) = await bench.FolderAsync("Versand", BuiltInWorkflows.Review);
        var file = await bench.Server.PutAsync("Versand/a.plakette", Samples.Template(), bench.Greta);
        await bench.MoveAsync(bench.Greta, file.Id, "review");
        var released = await bench.Server.PutAsync("Versand/b.plakette", Samples.Template(), bench.Greta);
        await bench.MoveAsync(bench.Greta, released.Id, "review");
        await bench.MoveAsync(bench.Pavel, released.Id, "approval");
        await bench.MoveAsync(bench.Frank, released.Id, "released");

        WorkflowStep Step(string key) => workflow.Steps.Single(s => s.NameKey == "approval.builtIn.step." + key);
        workflow = await bench.Workflows.GetAsync(bench.System, workflow.Id);
        Assert.Equal(1, workflow.FileCounts[Step("review").Id]);
        var approve = workflow.Transitions.Where(t => t.From != Step("review").Id && t.To != Step("review").Id).ToList();
        var without = new WorkflowInput
        {
            Steps = Some<IReadOnlyList<WorkflowStep>>([.. workflow.Steps.Where(s => s.Id != Step("review").Id)]),
            Transitions = Some<IReadOnlyList<WorkflowTransition>>([.. approve, new WorkflowTransition { From = Step("draft").Id, To = Step("approval").Id, Name = "Einreichen", RoleIds = [await bench.Server.BuiltInRoleAsync(BuiltInRoles.Designer)], OtherPerson = OtherPersonRule.None }]),
        };
        var refused = await bench.Workflows.UpdateAsync(bench.System, workflow.Id, without, workflow.Version).Throws(ApprovalErrors.StepInUse);
        Assert.Equal((Step("review").Id, 1), ((string)refused.Args!["stepId"]!, (int)refused.Args["count"]!));
        // Ein Umbau macht nichts druckbar.
        await bench.Workflows.UpdateAsync(bench.System, workflow.Id, without with { Replacements = new Dictionary<string, string> { [Step("review").Id] = Step("released").Id } }, workflow.Version).Throws(ApprovalErrors.StepInUse);
        var updated = await bench.Workflows.UpdateAsync(bench.System, workflow.Id, without with { Replacements = new Dictionary<string, string> { [Step("review").Id] = Step("approval").Id } }, workflow.Version);
        Assert.Equal(3, updated.Steps.Count);
        Assert.Equal("approval", await bench.StepAsync(file.Id));
        Assert.Equal(ApprovalEventKind.Moved, (await bench.Service.FileAsync(bench.System, file.Id)).History[0].Kind);
        await bench.MoveAsync(bench.Frank, file.Id, "released");
        await bench.Library.GetForPrintAsync(bench.Olga, released.Id);
        await bench.Workflows.DeleteAsync(bench.System, (await bench.Workflows.CopyAsync(bench.System, workflow.Id, null)).Id, 1);
    }

    [DbTheory]
    public async Task Folders_inherit_choose_or_switch_off_a_workflow(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (versand, simple) = await bench.FolderAsync("Versand");
        var deep = await bench.Server.FolderAsync("Versand/International/Zoll");
        var free = await bench.Server.FolderAsync("Versand/Notizen");
        var found = await bench.Folders.GetAsync(bench.System, deep);
        Assert.Equal((FolderWorkflowMode.Inherit, simple.Id, versand), (found.Mode, found.Workflow!.Id, found.InheritedFrom!.Id));
        var draft = await bench.Server.PutAsync("Versand/Notizen/a.plakette", Samples.Template(), bench.System);
        Assert.Null(draft.PublishedRevision);

        await bench.RefreshAsync();

        // „Keiner“ macht offene Entwürfe druckbar, und das steht vorher da.
        var none = new FolderWorkflowInput { Mode = FolderWorkflowMode.None };
        Assert.Equal(new FolderWorkflowImpact(1, 1, 0, 1), await bench.Folders.ImpactAsync(bench.System, free, none));
        await bench.Folders.SetAsync(bench.Greta, free, none).Throws(CommonErrors.Forbidden);
        await bench.Folders.SetAsync(bench.System, free, none);
        Assert.Equal(("1.0", null), ((await bench.FileAsync(draft.Id)).PublishedRevision, (await bench.FileAsync(draft.Id)).State));

        // Zurück zum Geerbten: Freigegebenes bleibt es, oder alles beginnt von vorn.
        await bench.Folders.SetAsync(bench.System, free, new FolderWorkflowInput { Mode = FolderWorkflowMode.Inherit });
        Assert.Equal("released", await bench.StepAsync(draft.Id, released: true));
        Assert.Equal(ApprovalEventKind.Adopted, (await bench.Service.FileAsync(bench.System, draft.Id)).History[0].Kind);
        var review = await bench.WorkflowAsync(BuiltInWorkflows.Review);
        await bench.Folders.SetAsync(bench.System, free, new FolderWorkflowInput { Mode = FolderWorkflowMode.Own, WorkflowId = review.Id, Existing = ExistingFiles.Restart, Comment = "Neue Regel" });
        Assert.Equal("draft", await bench.StepAsync(draft.Id));
        await bench.Library.GetForPrintAsync(bench.System, draft.Id).Throws(ApprovalErrors.Withdrawn);
        await bench.Workflows.DeleteAsync(bench.System, review.Id, null).Throws(ApprovalErrors.BuiltInWorkflow);
    }

    [DbTheory]
    public async Task Moving_a_file_does_not_get_around_the_approval(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Geregelt");
        var (_, review) = await bench.FolderAsync("Streng", BuiltInWorkflows.Review);
        var open = await bench.Server.FolderAsync("Offen");
        var under = await bench.Server.FolderAsync("Geregelt/Unterordner");
        await bench.RefreshAsync();
        var strict = await bench.Server.FolderAsync("Streng");
        var file = await bench.Server.PutAsync("Geregelt/a.plakette", Samples.Template(), bench.Greta);
        var transfer = bench.Server.Get<TransferService>();
        Task<TransferResult> Move(IAccess access, string id, string target) => transfer.MoveAsync(access, new TransferInput { FileIds = [id], TargetFolderId = target });

        // Der Entwurf käme sonst ohne Freigabe zum Drucken.
        Assert.Equal(ApprovalErrors.LeaveForbidden.Code, (await Move(bench.Greta, file.Id, open)).Results.Single().Error!.Code);
        Assert.True((await Move(bench.Greta, file.Id, under)).Results.Single().Ok); // derselbe Ablauf
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        Assert.Equal(ApprovalErrors.InReview.Code, (await Move(bench.Greta, file.Id, strict)).Results.Single().Error!.Code);
        await bench.MoveAsync(bench.Greta, file.Id, "draft");
        Assert.True((await Move(bench.Greta, file.Id, strict)).Results.Single().Ok); // beginnt dort von vorn
        Assert.Equal(("draft", review.Id), (await bench.StepAsync(file.Id), (await bench.Service.FileAsync(bench.System, file.Id)).Draft!.Workflow.Id));

        // Freigegebenes gilt in einem Ordner mit anderem Ablauf nur, wenn dessen Verwalter es holt.
        var released = await bench.ReleasedAsync("Geregelt/b.plakette");
        Assert.Equal(ApprovalErrors.EnterForbidden.Code, (await Move(bench.Greta, released.Id, strict)).Results.Single().Error!.Code);
        Assert.True((await Move(bench.System, released.Id, strict)).Results.Single().Ok);
        Assert.Equal("released", await bench.StepAsync(released.Id, released: true));

        // Eine Kopie bringt keine Freigabe mit.
        var copied = await transfer.CopyAsync(bench.Greta, new TransferInput { FileIds = [released.Id], TargetFolderId = strict });
        var copy = (await bench.Server.Files().ListAsync(bench.Greta, new ListQuery(), new FileScope(strict, false, false))).Items.Single(f => f.Id != released.Id && f.Id != file.Id);
        Assert.True(copied.Results.Single().Ok);
        Assert.Equal((null, "draft"), (copy.PublishedRevision, await bench.StepAsync(copy.Id)));
    }

    [DbTheory]
    public async Task Moving_a_folder_and_restoring_from_the_trash_apply_the_workflow_there(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Geregelt");
        var target = await bench.Server.FolderAsync("Geregelt");
        var free = await bench.Server.FolderAsync("Frei/Etiketten");
        var file = await bench.Server.PutAsync("Frei/Etiketten/a.plakette", Samples.Template());
        var transfer = bench.Server.Get<TransferService>();
        Assert.True((await transfer.MoveAsync(bench.System, new TransferInput { FolderIds = [free], TargetFolderId = target })).Results.Single().Ok);
        Assert.Equal("released", await bench.StepAsync(file.Id, released: true));

        await bench.Server.Files().SaveAsync(bench.System, file.Id, Samples.Template("neu"), null, null);
        Assert.Equal("draft", await bench.StepAsync(file.Id));
        await bench.Server.Get<TrashService>().DeleteAsync(bench.System, [file.Id], []);
        await bench.Folders.SetAsync(bench.System, target, new FolderWorkflowInput { Mode = FolderWorkflowMode.Own, WorkflowId = (await bench.WorkflowAsync(BuiltInWorkflows.Review)).Id });
        var trashed = (await bench.Server.Get<TrashService>().ListAsync(bench.System, new ListQuery())).Items.Single();
        Assert.True((await bench.Server.Get<TrashService>().RestoreAsync(bench.System, [trashed.Id], default)).Results.Single().Ok);
        Assert.Equal((await bench.WorkflowAsync(BuiltInWorkflows.Review)).Id, (await bench.Service.FileAsync(bench.System, file.Id)).Draft!.Workflow.Id);
        await bench.RefreshAsync();
        await bench.Library.GetForPrintAsync(bench.Olga, file.Id);
    }
}
