// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Security;

namespace Setzerei.Api;

/// <summary>Freigabe: Aufgaben, Entscheidungen, Abläufe und ihre Zuordnung zu Ordnern.</summary>
internal sealed class ApprovalApi : IApiModule
{
    private const string Root = "root";

    public void Map(IEndpointRouteBuilder api)
    {
        var approval = api.MapGroup("/approval").WithTags("Approval").SignedIn();
        approval.MapGet("/summary", (IAccess access, ApprovalService service, CancellationToken ct) => service.SummaryAsync(access, ct)).Require(Permissions.ApprovalView).WithSummary("Numbers of open approvals for the signed-in user");
        approval.MapGet("/tasks", (HttpContext context, IAccess access, ApprovalService service, CancellationToken ct, string? view = null) =>
            service.TasksAsync(access, view is null ? ApprovalView.Mine : EnumText.TryParse<ApprovalView>(view, out var parsed) ? parsed : throw ListRequest.BadParameter("view"), ListRequest.Read(context, "view").Query, ct))
            .Require(Permissions.ApprovalView).WithSummary("Revisions to decide on; `view` is mine, drafts, scheduled or open");
        // Welche Übergänge offenstehen, regeln Rolle und Ordnerrecht; das Recht an der Aufgabenliste braucht es dafür nicht.
        approval.MapGet("/files/{id}", (string id, IAccess access, ApprovalService service, CancellationToken ct) => service.FileAsync(access, id, ct)).WithSummary("Approval of a file: step, possible changes, history");
        approval.MapGet("/revisions/{id}/files", (string id, IAccess access, ApprovedFiles service, CancellationToken ct) => service.GetAsync(access, id, ct))
            .WithSummary("Images and data a template takes from the library, which versions its approval fixed and what has changed since");
        approval.MapPost("/changes", (StepChangeInput input, HttpContext context, IAccess access, ApprovalService service, CancellationToken ct) => service.ChangeAsync(access, input, ConfirmationCookie.Take(context), ct))
            .WithSummary("Move revisions of the same step to another step, now or at a given time");
        approval.MapDelete("/schedules/{id}", async (string id, IAccess access, ApprovalService service, CancellationToken ct) =>
        {
            await service.CancelScheduleAsync(access, id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Cancel a planned change and everything planned to follow it");
        approval.MapGet("/offline", (IAccess access, ApprovalService service, CancellationToken ct, int limit = 500, string? cursor = null) => service.OfflineAsync(access, limit, cursor, ct))
            .Require(Permissions.ClientPrint).WithSummary("Approved templates a workstation may keep for printing without a connection");

        approval.MapGet("/roles", async (IAccess access, WorkflowService service, CancellationToken ct) => new ItemList<WorkflowRole>(await service.RolesAsync(access, ct))).Require(Permissions.ApprovalView).WithSummary("Roles that transitions can be given to");

        approval.MapGet("/recipients", (PrincipalDirectory directory, string? q, int? limit, CancellationToken ct) => limit is < 1 or > 200 ? throw ListRequest.BadParameter("limit") : directory.NamesAsync(q, limit ?? 20, ct))
            .Require(Permissions.ApprovalView).WithSummary("Search users and groups by name to send a mail about a step change to");

        MapFolders(approval.MapGroup("/folders"));
        MapWorkflows(approval.MapGroup("/workflows"));
    }

    private static void MapFolders(RouteGroupBuilder folders)
    {
        folders.MapGet("/{id}", (string id, IAccess access, FolderWorkflowService service, CancellationToken ct) => service.GetAsync(access, Folder(id), ct)).WithSummary("Workflow of a folder; `root` for the library itself");
        folders.MapPost("/{id}/impact", (string id, FolderWorkflowInput input, IAccess access, FolderWorkflowService service, CancellationToken ct) => service.ImpactAsync(access, Folder(id), input, ct))
            .WithSummary("What a different workflow would mean for existing files; changes nothing");
        folders.MapPut("/{id}", (string id, FolderWorkflowInput input, IAccess access, FolderWorkflowService service, CancellationToken ct) => service.SetAsync(access, Folder(id), input, ct))
            .WithSummary("Choose the workflow of a folder: inherited, none or its own");
    }

    private static void MapWorkflows(RouteGroupBuilder workflows)
    {
        workflows.MapGet("", (HttpContext context, ListRequest list, IAccess access, WorkflowService service, CancellationToken ct) => service.ListAsync(access, list.Query, ExportStream.RequestLanguage(context), ct)).Require(Permissions.ApprovalView).WithSummary("List workflows");
        workflows.MapGet("/{id}", async (string id, HttpContext context, IAccess access, WorkflowService service, CancellationToken ct) => Tagged(context, await service.GetAsync(access, id, ct))).Require(Permissions.ApprovalView).WithSummary("Get a workflow");
        workflows.MapPost("", async (WorkflowInput input, HttpContext context, IAccess access, WorkflowService service, CancellationToken ct) =>
        {
            var workflow = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/approval/workflows/{workflow.Id}", workflow, workflow.Version);
        }).Require(Permissions.ApprovalManage).WithSummary("Create a workflow");
        workflows.MapPost("/{id}/copy", async (string id, WorkflowCopy input, HttpContext context, IAccess access, WorkflowService service, CancellationToken ct) =>
        {
            var workflow = await service.CopyAsync(access, id, input.Name, ct);
            return Versions.Created(context, $"/approval/workflows/{workflow.Id}", workflow, workflow.Version);
        }).Require(Permissions.ApprovalManage).WithSummary("Copy a workflow");
        workflows.MapPatch("/{id}", async (string id, WorkflowInput input, HttpContext context, IAccess access, WorkflowService service, CancellationToken ct) =>
            Tagged(context, await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct))).Require(Permissions.ApprovalManage).WithSummary("Change a workflow; approvals in progress continue in the new one");
        workflows.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, WorkflowService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).Require(Permissions.ApprovalManage).WithSummary("Delete a workflow nothing uses");
    }

    private static string? Folder(string id) => id == Root ? null : id;

    private static Microsoft.AspNetCore.Http.HttpResults.Ok<WorkflowItem> Tagged(HttpContext context, WorkflowItem workflow) => Versions.Ok(context, workflow, workflow.Version);
}

/// <summary>Name der Kopie; leer für einen Namen mit laufender Nummer.</summary>
internal sealed record WorkflowCopy(string? Name);
