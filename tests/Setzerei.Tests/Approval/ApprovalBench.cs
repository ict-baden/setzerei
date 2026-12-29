// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Tests.Library;

namespace Setzerei.Tests.Approval;

/// <summary>Server mit Personen in den mitgelieferten Rollen und kurzen Wegen zu den Diensten der Freigabe.</summary>
internal sealed class ApprovalBench : IAsyncDisposable
{
    private ApprovalBench(SetzereiFixture server) => Server = server;

    public SetzereiFixture Server { get; }

    public ApprovalService Service => Server.Get<ApprovalService>();

    public WorkflowService Workflows => Server.Get<WorkflowService>();

    public FolderWorkflowService Folders => Server.Get<FolderWorkflowService>();

    public ILibrary Library => Server.Get<ILibrary>();

    public IAccess System => Server.System;

    public IAccess Greta { get; private set; } = null!;

    public IAccess Frank { get; private set; } = null!;

    public IAccess Fiona { get; private set; } = null!;

    public IAccess Pavel { get; private set; } = null!;

    public IAccess Olga { get; private set; } = null!;

    public static async Task<ApprovalBench> StartAsync(DatabaseKind kind = DatabaseKind.Sqlite, Action<IServiceCollection>? services = null)
    {
        var bench = new ApprovalBench(await SetzereiFixture.StartAsync(kind, services: services));
        bench.Greta = await bench.PersonAsync("greta", BuiltInRoles.Designer);
        bench.Frank = await bench.PersonAsync("frank", BuiltInRoles.Approver);
        bench.Fiona = await bench.PersonAsync("fiona", BuiltInRoles.Approver);
        bench.Pavel = await bench.PersonAsync("pavel", BuiltInRoles.Reviewer);
        bench.Olga = await bench.PersonAsync("olga", BuiltInRoles.Operator);
        return bench;
    }

    /// <summary>Konto in mitgelieferten Rollen.</summary>
    public async Task<IAccess> PersonAsync(string name, params string[] roles)
    {
        var ids = new List<string>();
        foreach (var role in roles) ids.Add(await Server.BuiltInRoleAsync(role));
        var user = await Server.Get<UserService>().CreateAsync(System, new UserCreate { UserName = name, DisplayName = char.ToUpperInvariant(name[0]) + name[1..], Email = $"{name}@example.com", Password = SetzereiFixture.Password, PasswordChangeRequired = false, RoleIds = ids });
        return await AccessAsync(user.Id);
    }

    public async Task<IAccess> AccessAsync(string userId) => (await Server.Get<IAccessFactory>().ForUserAsync(userId))!;

    /// <summary>Mitgelieferter Ablauf.</summary>
    public async Task<WorkflowItem> WorkflowAsync(string builtIn) =>
        await Workflows.GetAsync(System, (await Server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT id FROM approval_workflows WHERE built_in = @builtIn", new { builtIn })))!);

    /// <summary>Ordner mit einem Ablauf.</summary>
    public async Task<(string FolderId, WorkflowItem Workflow)> FolderAsync(string path, string builtIn = BuiltInWorkflows.Simple)
    {
        var (folder, workflow) = (await Server.FolderAsync(path), await WorkflowAsync(builtIn));
        await Folders.SetAsync(System, folder, new FolderWorkflowInput { Mode = FolderWorkflowMode.Own, WorkflowId = workflow.Id });
        await RefreshAsync();
        return (folder, workflow);
    }

    /// <summary>Lädt die Rechte neu: Ein Zugriff kennt nur die Ordner, die es bei seiner Anmeldung gab.</summary>
    public async Task RefreshAsync()
    {
        Greta = await AccessAsync(Greta.Actor.Id!);
        Frank = await AccessAsync(Frank.Actor.Id!);
        Fiona = await AccessAsync(Fiona.Actor.Id!);
        Pavel = await AccessAsync(Pavel.Actor.Id!);
        Olga = await AccessAsync(Olga.Actor.Id!);
    }

    public Task<FileDetail> FileAsync(string id, IAccess? access = null) => Server.Files().GetAsync(access ?? System, id);

    /// <summary>Bringt die neueste (oder mit <paramref name="released"/> die freigegebene) Fassung in einen Schritt; ein Fehler wird geworfen.</summary>
    public async Task MoveAsync(IAccess access, string fileId, string stepKey, string? comment = "Kommentar", bool released = false, Func<StepChangeInput, StepChangeInput>? change = null, string? confirmation = null)
    {
        var approval = await Service.FileAsync(System, fileId);
        var now = (released ? approval.Released : approval.Draft ?? approval.Released)!;
        var input = new StepChangeInput { Items = [new StepChangeItem(fileId, now.RevisionId, now.Step.Id)], To = now.Steps.Single(s => s.NameKey == "approval.builtIn.step." + stepKey || s.Name == stepKey).Id, Comment = comment, WorkflowVersion = now.Workflow.Version };
        var result = Assert.Single((await Service.ChangeAsync(access, change?.Invoke(input) ?? input, confirmation)).Results);
        if (result.Error is { } error) throw new ApiException(409, error.Code, error.Key, error.Args);
    }

    /// <summary>Vorlage, die schon freigegeben ist.</summary>
    public async Task<FileDetail> ReleasedAsync(string path, string text = "Freigegeben")
    {
        var file = await Server.PutAsync(path, Samples.Template(text), Greta);
        await MoveAsync(Greta, file.Id, "approval");
        await MoveAsync(Frank, file.Id, "released");
        return await FileAsync(file.Id);
    }

    public async Task<string?> StepAsync(string fileId, bool released = false)
    {
        var approval = await Service.FileAsync(System, fileId);
        return (released ? approval.Released : approval.Draft)?.Step.NameKey?["approval.builtIn.step.".Length..];
    }

    public ValueTask DisposeAsync() => Server.DisposeAsync();
}
