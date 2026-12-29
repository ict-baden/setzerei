// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Tests.Library;

namespace Setzerei.Tests.Approval;

/// <summary>Durch Verschieben, Zurückholen oder Kopieren entsteht nichts Druckbares, das niemand freigegeben hat.</summary>
public sealed class FolderRuleTests
{
    private static Task<TransferResult> MoveAsync(ApprovalBench bench, IAccess access, string folderId, string? targetId) =>
        bench.Server.Get<TransferService>().MoveAsync(access, new TransferInput { FolderIds = [folderId], TargetFolderId = targetId });

    private static Task<TransferResult> CopyAsync(ApprovalBench bench, IAccess access, string? targetId, string[]? folders = null, string[]? files = null) =>
        bench.Server.Get<TransferService>().CopyAsync(access, new TransferInput { FolderIds = folders ?? [], FileIds = files ?? [], TargetFolderId = targetId });

    private static string? CodeOf(TransferResult result) => result.Results.Single().Error?.Code;

    private static Task SetAsync(ApprovalBench bench, string folderId, FolderWorkflowMode mode, string? workflowId = null) =>
        bench.Folders.SetAsync(bench.System, folderId, new FolderWorkflowInput { Mode = mode, WorkflowId = workflowId });

    private static async Task<FolderWorkflow> SettingAsync(ApprovalBench bench, string path) => await bench.Folders.GetAsync(bench.System, await bench.Server.FolderAsync(path));

    [DbTheory]
    public async Task A_folder_with_its_own_setting_does_not_open_a_gap_under_a_workflow(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (strict, review) = await bench.FolderAsync("Pharma", BuiltInWorkflows.Review);
        var simple = await bench.WorkflowAsync(BuiltInWorkflows.Simple);
        var (none, lax, nested, plain) = (await bench.Server.FolderAsync("Offen/Frei"), await bench.Server.FolderAsync("Offen/Einfach"), await bench.Server.FolderAsync("Offen/Außen/Innen"), await bench.Server.FolderAsync("Offen/Ohne"));
        var outer = await bench.Server.FolderAsync("Offen/Außen");
        await SetAsync(bench, none, FolderWorkflowMode.None);
        await SetAsync(bench, lax, FolderWorkflowMode.Own, simple.Id);
        await SetAsync(bench, nested, FolderWorkflowMode.None);
        await bench.RefreshAsync();

        // Alle drei sind noch leer; ein Verbot, das nur Dateien prüft, griffe hier nicht.
        foreach (var folder in new[] { none, lax, outer }) Assert.Equal(ApprovalErrors.SettingForbidden.Code, CodeOf(await MoveAsync(bench, bench.Greta, folder, strict)));
        Assert.Null(CodeOf(await MoveAsync(bench, bench.Greta, plain, strict)));
        Assert.Equal(review.Id, (await SettingAsync(bench, "Pharma/Ohne")).Workflow?.Id);

        // Gleiche Einstellung wie am Ziel stört nicht, und wer das Ziel verwaltet, darf entscheiden.
        await SetAsync(bench, none, FolderWorkflowMode.Own, review.Id);
        Assert.Null(CodeOf(await MoveAsync(bench, bench.Greta, none, strict)));
        Assert.Null(CodeOf(await MoveAsync(bench, bench.System, lax, strict)));
        Assert.Equal(simple.Id, (await SettingAsync(bench, "Pharma/Einfach")).Workflow?.Id);
    }

    [DbTheory]
    public async Task The_trash_is_no_way_around_the_rule(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (strict, _) = await bench.FolderAsync("Pharma");
        var (free, parent) = (await bench.Server.FolderAsync("Offen/Frei"), await bench.Server.FolderAsync("Offen/Mappe"));
        var inner = await bench.Server.FolderAsync("Offen/Mappe/Innen");
        await SetAsync(bench, free, FolderWorkflowMode.None);
        await SetAsync(bench, inner, FolderWorkflowMode.None);
        await bench.RefreshAsync();
        var trash = bench.Server.Get<TrashService>();
        async Task<string> DeleteAsync(string folderId)
        {
            Assert.True(Assert.Single((await trash.DeleteAsync(bench.Greta, [], [folderId])).Results).Ok);
            return await bench.Server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT id FROM library_trash WHERE item_id = @folderId", new { folderId })) ?? "";
        }

        // An einen anderen Ort zurückgeholt gilt dasselbe wie beim Verschieben, am alten Ort nicht.
        var entry = await DeleteAsync(free);
        Assert.Equal(ApprovalErrors.SettingForbidden.Code, CodeOf(await trash.RestoreAsync(bench.Greta, [entry], new Optional<string?>(strict, true))));
        Assert.Null(CodeOf(await trash.RestoreAsync(bench.Greta, [entry], default)));

        // Ein gelöschter Unterordner wandert mit seinem Ordner mit und käme sonst dort ungeprüft zurück.
        await DeleteAsync(inner);
        Assert.Equal(ApprovalErrors.SettingForbidden.Code, CodeOf(await MoveAsync(bench, bench.Greta, parent, strict)));

        // Ebenso ein gelöschter Entwurf aus einem Ordner mit Ablauf.
        var folder = await bench.Server.FolderAsync("Pharma/Entwürfe");
        await bench.RefreshAsync();
        var file = await bench.Server.PutAsync("Pharma/Entwürfe/Neu.plakette", Samples.Template(), bench.Greta);
        Assert.True(Assert.Single((await trash.DeleteAsync(bench.Greta, [file.Id], [])).Results).Ok);
        Assert.Equal(ApprovalErrors.LeaveForbidden.Code, CodeOf(await MoveAsync(bench, bench.Greta, folder, await bench.Server.FolderAsync("Offen"))));
    }

    [DbTheory]
    public async Task Copying_a_folder_takes_its_workflow_along(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (source, simple) = await bench.FolderAsync("Etiketten");
        await bench.FolderAsync("Etiketten/Pharma", BuiltInWorkflows.Review);
        var open = await bench.Server.FolderAsync("Offen");
        await bench.RefreshAsync();
        await bench.ReleasedAsync("Etiketten/Fertig.plakette");
        await bench.Server.PutAsync("Etiketten/Entwurf.plakette", Samples.Template(), bench.Greta);

        Assert.Null(CodeOf(await CopyAsync(bench, bench.Greta, open, [source])));
        Assert.Equal((FolderWorkflowMode.Own, simple.Id), ((await SettingAsync(bench, "Offen/Etiketten")).Mode, (await SettingAsync(bench, "Offen/Etiketten")).Workflow?.Id));
        Assert.Equal((await bench.WorkflowAsync(BuiltInWorkflows.Review)).Id, (await SettingAsync(bench, "Offen/Etiketten/Pharma")).Workflow?.Id);
        foreach (var name in new[] { "Fertig", "Entwurf" })
        {
            var copy = await bench.Library.FindAsync(bench.System, $"Offen/Etiketten/{name}.plakette");
            Assert.Equal((null, "draft"), (copy.PublishedRevision, await bench.StepAsync(copy.Id)));
        }

        // Unter einem anderen Ablauf erbt die Kopie, außer der Handelnde verwaltet das Ziel.
        var (strict, review) = await bench.FolderAsync("Streng", BuiltInWorkflows.Review);
        await bench.Folders.SetAsync(bench.System, await bench.Server.FolderAsync("Etiketten/Frei"), new FolderWorkflowInput { Mode = FolderWorkflowMode.None });
        await bench.RefreshAsync();
        Assert.Null(CodeOf(await CopyAsync(bench, bench.Greta, strict, [source])));
        Assert.Equal((FolderWorkflowMode.Inherit, review.Id), ((await SettingAsync(bench, "Streng/Etiketten/Frei")).Mode, (await SettingAsync(bench, "Streng/Etiketten/Frei")).Workflow?.Id));
        Assert.Null(CodeOf(await CopyAsync(bench, bench.System, strict, [source])));
        Assert.Equal(FolderWorkflowMode.None, (await SettingAsync(bench, "Streng/Etiketten (2)/Frei")).Mode);
    }

    [DbTheory]
    public async Task A_draft_is_copied_out_of_its_workflow_only_by_someone_who_manages_its_folder(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Geregelt");
        var (sub, open) = (await bench.Server.FolderAsync("Geregelt/Unterordner"), await bench.Server.FolderAsync("Offen"));
        await bench.RefreshAsync();
        var draft = await bench.Server.PutAsync("Geregelt/Unterordner/Entwurf.plakette", Samples.Template(), bench.Greta);
        var released = await bench.ReleasedAsync("Geregelt/Fertig.plakette");

        Assert.Equal(ApprovalErrors.CopyForbidden.Code, CodeOf(await CopyAsync(bench, bench.Greta, open, files: [draft.Id])));
        Assert.Null(CodeOf(await CopyAsync(bench, bench.Greta, open, files: [released.Id])));
        Assert.Null(CodeOf(await CopyAsync(bench, bench.Greta, sub, files: [draft.Id])));

        // Der Unterordner erbt nur; seine Kopie stünde ohne Ablauf da. Dann entsteht gar nichts, auch kein leerer Ordner.
        Assert.Equal(ApprovalErrors.CopyForbidden.Code, CodeOf(await CopyAsync(bench, bench.Greta, open, [sub])));
        await bench.Library.FindAsync(bench.System, "Offen/Unterordner/Entwurf.plakette").Throws(CommonErrors.NotFound);
        Assert.Equal(0, await bench.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM library_folders WHERE name = 'Unterordner' AND parent_id = @open", new { open })));

        Assert.Null(CodeOf(await CopyAsync(bench, bench.System, open, files: [draft.Id])));
        Assert.Equal("1.0", (await bench.Library.FindAsync(bench.System, "Offen/Entwurf.plakette")).PublishedRevision);
    }
}
