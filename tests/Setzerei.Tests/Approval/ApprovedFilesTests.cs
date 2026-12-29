// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Data;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Library;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Tests.Library;
using Setzerei.Tests.Printing;
using SkiaSharp;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.Approval;

/// <summary>Eine Freigabe umfasst auch die Bilder und Daten, die die Vorlage aus der Ablage holt.</summary>
public sealed class ApprovedFilesTests
{
    private const string Logo = "Logos/logo.png";
    private static readonly byte[] Approved = Samples.Png(SKColors.Black);
    private static readonly byte[] Swapped = Samples.Png(SKColors.Black, 40, 4);

    private static byte[] Picture(string path = "../Logos/logo.png") => Samples.Template("Mit Bild", l => Samples.Add(l, new ImageItem { Id = "bild", X = 2, Y = 2, WidthMm = 20, HeightMm = 10, Path = path }));

    private static async Task<string> PrintedAsync(ApprovalBench bench, string fileId, IAccess? access = null)
    {
        var template = await bench.Library.GetForPrintAsync(access ?? bench.Olga, fileId);
        using var guarded = await bench.Server.Get<ITemplateGuard>().OpenAsync(access ?? bench.Olga, template, TemplateUse.Print);
        return string.Join('|', guarded.Document.Assets?.Select(a => a.Data) ?? []) + string.Join('|', ItemTree.All(guarded.Document).Select(i => i.Item).OfType<ImageItem>().Select(i => i.ImageBase64));
    }

    /// <summary>Was die freigegebene Fassung mitbringt.</summary>
    private static async Task<RevisionFiles> FilesAsync(ApprovalBench bench, string fileId) => await bench.Server.Get<ApprovedFiles>().GetAsync(bench.System, (await bench.Service.FileAsync(bench.System, fileId)).Released!.RevisionId);

    [DbTheory]
    public async Task A_picture_replaced_after_the_approval_does_not_reach_the_printer(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind, s => s.AddSingleton(PrintServer.FastTimes));
        await using var device = PrinterSimulator.Start("Lager");
        var printer = await bench.Server.Get<PrinterService>().CreateAsync(bench.System, new PrinterInput { Name = "Lager", Connection = PrinterConnection.Network, Address = new Optional<string?>(device.Address, true), Language = PrinterLanguage.Zpl, Dpi = 203 });
        await bench.FolderAsync("Pharma", BuiltInWorkflows.Withdrawal);
        await bench.Server.PutAsync(Logo, Approved, bench.Greta);
        await bench.RefreshAsync();
        var file = await bench.Server.PutAsync("Pharma/Schild.plakette", Picture(), bench.Greta);
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        await bench.MoveAsync(bench.Frank, file.Id, "released");
        file = await bench.FileAsync(file.Id);

        async Task<byte[]> PrintAsync()
        {
            var before = device.Jobs.Count;
            await bench.Server.Get<IPrintService>().SubmitAsync(bench.System, new PrintRequest { Template = file.Id, Printer = printer.Id, Source = PrintSource.Web });
            for (var i = 0; i < 400 && device.Jobs.Count == before; i++) await Task.Delay(25);
            return device.Jobs.ElementAt(before).Data;
        }

        var (printed, embedded) = (await PrintAsync(), await PrintedAsync(bench, file.Id));
        Assert.NotEmpty(embedded);
        var info = Assert.Single((await FilesAsync(bench, file.Id)).Files);
        Assert.Equal(("1.0", "1.0", false, false), (info.Fixed, info.Current, info.Changed, info.Governed));

        // Ein Bild in einem Ordner ohne Ablauf tauscht eine Person allein.
        await bench.Server.PutAsync(Logo, Swapped, bench.Greta, UploadConflict.Revision);
        Assert.Equal(embedded, await PrintedAsync(bench, file.Id));
        Assert.Equal(printed, await PrintAsync());
        info = Assert.Single((await FilesAsync(bench, file.Id)).Files);
        Assert.Equal(("1.0", "1.1", true), (info.Fixed, info.Current, info.Changed));

        // Auch gelöscht und unter gleichem Namen neu angelegt, und auch wenn der alte Inhalt sonst nirgends mehr gebraucht wird.
        var logo = await bench.Library.FindAsync(bench.System, Logo);
        var trash = bench.Server.Get<TrashService>();
        await trash.DeleteAsync(bench.System, [logo.Id], []);
        await bench.Library.GetForPrintAsync(bench.Olga, file.Id);
        await PrintedAsync(bench, file.Id).Throws(LibraryErrors.TemplateInvalid);
        await trash.EmptyAsync(bench.System);
        await bench.Server.PutAsync(Logo, Swapped, bench.Greta);
        await bench.Server.Get<IContentStore>().CleanupAsync(TimeSpan.Zero);
        Assert.Equal(embedded, await PrintedAsync(bench, file.Id));

        // Zurückgezogen und neu freigegeben gilt das jetzige.
        await bench.MoveAsync(bench.Frank, file.Id, "withdrawn", "Neues Logo", released: true);
        await bench.MoveAsync(bench.Fiona, file.Id, "released");
        Assert.NotEqual(embedded, await PrintedAsync(bench, file.Id));
        Assert.False(Assert.Single((await FilesAsync(bench, file.Id)).Files).Changed);
    }

    [DbTheory]
    public async Task A_planned_release_prints_what_was_there_when_it_was_planned(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Pharma", BuiltInWorkflows.Withdrawal);
        await bench.Server.PutAsync(Logo, Approved, bench.Greta);
        await bench.RefreshAsync();
        var (direct, planned) = (await bench.Server.PutAsync("Pharma/a.plakette", Picture(), bench.Greta), await bench.Server.PutAsync("Pharma/b.plakette", Picture(), bench.Greta));
        foreach (var file in new[] { direct, planned }) await bench.MoveAsync(bench.Greta, file.Id, "approval");
        await bench.MoveAsync(bench.Frank, direct.Id, "released");
        await bench.MoveAsync(bench.Frank, planned.Id, "released", change: i => i with { DueAt = bench.Server.Time.GetUtcNow().AddHours(1) });
        await bench.Server.PutAsync(Logo, Swapped, bench.Greta, UploadConflict.Revision);
        bench.Server.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await bench.Service.RunDueAsync());
        Assert.Equal(await PrintedAsync(bench, direct.Id), await PrintedAsync(bench, planned.Id));
    }

    [DbTheory]
    public async Task What_a_new_workflow_takes_over_is_fixed_as_it_is_then(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.Server.PutAsync(Logo, Approved, bench.System);
        await bench.Server.FolderAsync("Pharma");
        var file = await bench.Server.PutAsync("Pharma/a.plakette", Picture(), bench.System);
        await bench.FolderAsync("Pharma");
        var fill = bench.Server.Get<ApprovedFiles>();
        Assert.Null((await FilesAsync(bench, file.Id)).FixedAt);
        await fill.FillAsync(default);
        await fill.FillAsync(default);
        var embedded = await PrintedAsync(bench, file.Id);
        await bench.Server.PutAsync(Logo, Swapped, bench.System, UploadConflict.Revision);
        await fill.FillAsync(default);
        Assert.Equal(embedded, await PrintedAsync(bench, file.Id));
        Assert.True(Assert.Single((await FilesAsync(bench, file.Id)).Files).Changed);

        // Dieselbe Vorlage noch einmal vorlegen, damit das neue Bild geprüft wird; gedruckt wird bis dahin das alte.
        var revision = (await bench.FileAsync(file.Id)).PublishedRevision!;
        await bench.Server.Files().RollbackAsync(bench.Greta, file.Id, revision, "Neues Logo");
        Assert.Equal("draft", await bench.StepAsync(file.Id));
        Assert.Equal(embedded, await PrintedAsync(bench, file.Id));
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        await bench.MoveAsync(bench.Frank, file.Id, "released");
        Assert.NotEqual(embedded, await PrintedAsync(bench, file.Id));
    }

    [DbTheory]
    public async Task A_file_added_after_the_approval_is_not_printed_unless_it_was_approved_itself(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Pharma");
        await bench.FolderAsync("Geprüft");
        var (loose, governed) = (await bench.Server.PutAsync("Pharma/a.plakette", Picture(), bench.Greta), await bench.Server.PutAsync("Pharma/b.plakette", Picture("../Geprüft/logo.png"), bench.Greta));
        foreach (var file in new[] { loose, governed })
        {
            await bench.MoveAsync(bench.Greta, file.Id, "approval");
            await bench.MoveAsync(bench.Frank, file.Id, "released");
        }
        await bench.Server.PutAsync(Logo, Swapped, bench.System);
        var refused = await PrintedAsync(bench, loose.Id, bench.System).Throws(LibraryErrors.TemplateInvalid);
        Assert.Contains(refused.Fields!["template"], f => f.Key == "library.issue.fileNotApproved");
        var logo = await bench.Server.PutAsync("Geprüft/logo.png", Approved, bench.Greta);
        await PrintedAsync(bench, governed.Id).Throws(LibraryErrors.TemplateInvalid);
        await bench.MoveAsync(bench.Greta, logo.Id, "approval");
        await bench.MoveAsync(bench.Frank, logo.Id, "released");
        Assert.NotEmpty(await PrintedAsync(bench, governed.Id));
    }

    [DbTheory]
    public async Task The_approver_sees_what_the_approval_covers_and_what_not(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Pharma");
        await bench.FolderAsync("Logos");
        await bench.Server.PutAsync("Daten/preise.csv", Samples.Text("Artikel;Preis\nA;1\n"), bench.Greta);
        await bench.RefreshAsync();
        await bench.ReleasedAsync("Logos/x.plakette");
        await bench.Server.PutAsync(Logo, Approved, bench.Greta);
        var content = Samples.Template("{Preis}", l =>
        {
            l.Variables.Add(new PromptVariable { Name = "Land", DefaultValue = "de" });
            Samples.Add(l, new ImageItem { Id = "fest", X = 2, Y = 2, WidthMm = 20, HeightMm = 10, Path = "../Logos/logo.png" });
            Samples.Add(l, new ImageItem { Id = "wert", X = 2, Y = 14, WidthMm = 20, HeightMm = 10, Path = "../Daten/{Land}.png" });
            l.Databases.Add(new DatabaseSource { Name = "Preise", Kind = Plakette.Core.Data.DatabaseKind.Csv, Connection = new DatabaseConnection { FilePath = "../Daten/preise.csv" } });
        });
        var file = await bench.Server.PutAsync("Pharma/a.plakette", content, bench.Greta);
        var seen = await (await bench.Server.SignInAsync("frank")).GetAsync($"/approval/revisions/{file.RevisionId}/files").Ok();
        Assert.Null(seen["fixedAt"]);
        var logo = seen["files"]!.AsArray().Single(f => (string)f!["path"]! == "../Logos/logo.png")!;
        Assert.Equal((null, "1.0", true), ((string?)logo["current"], (string?)logo["draft"], (bool)logo["governed"]!)); // selbst noch nicht freigegeben
        var prices = seen["files"]!.AsArray().Single(f => (string)f!["path"]! == "../Daten/preise.csv")!;
        Assert.Equal(("1.0", false), ((string?)prices["current"], (bool)prices["governed"]!));
        var value = Assert.Single(seen["valuePaths"]!.AsArray())!;
        Assert.Equal(("../Daten/{Land}.png", false), ((string)value["path"]!, (bool)value["governed"]!));
        await (await bench.Server.SignInAsync("olga")).GetAsync($"/approval/revisions/{file.RevisionId}/files").Fails(CommonErrors.NotFound);
    }

    [DbTheory]
    public async Task A_picture_replaced_while_somebody_looks_is_not_approved_unseen(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Pharma");
        await bench.Server.PutAsync(Logo, Approved, bench.Greta);
        await bench.RefreshAsync();
        var file = await bench.Server.PutAsync("Pharma/a.plakette", Picture(), bench.Greta);
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        var frank = await bench.Server.SignInAsync("frank");
        async Task<string> SeenAsync() => (string)(await frank.GetAsync($"/approval/revisions/{file.RevisionId}/files").Ok())["stamp"]!;
        var draft = (await frank.GetAsync($"/approval/files/{file.Id}").Ok())["draft"]!;
        var to = (string)draft["transitions"]!.AsArray().Single(t => (string)t!["step"]!["status"]! == "published")!["to"]!;
        async Task<System.Text.Json.Nodes.JsonNode> ApproveAsync(string filesStamp) =>
            (await frank.PostAsync("/approval/changes", new { items = new[] { new { fileId = file.Id, revisionId = file.RevisionId, stepId = (string)draft["step"]!["id"]!, filesStamp } }, to }).Ok())["results"]![0]!;

        var seen = await SeenAsync();
        await bench.Server.PutAsync(Logo, Swapped, bench.Greta, UploadConflict.Revision);
        Assert.Equal(ApprovalErrors.FilesChanged.Code, (string)(await ApproveAsync(seen))["error"]!["code"]!);
        Assert.Equal("approval", await bench.StepAsync(file.Id));
        Assert.True((bool)(await ApproveAsync(await SeenAsync()))["ok"]!);
    }

    [DbTheory]
    public async Task An_older_database_keeps_its_approvals(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Pharma", BuiltInWorkflows.Withdrawal);
        var file = await bench.Server.PutAsync("Pharma/a.plakette", Samples.Template(), bench.Greta);
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        await bench.MoveAsync(bench.Frank, file.Id, "released", change: i => i with { DueAt = bench.Server.Time.GetUtcNow().AddDays(1) });
        var lost = await bench.Server.PutAsync("Pharma/b.plakette", Samples.Template(), bench.Greta);

        // Zurück auf das Schema davor, mit einem Stand in einem Schritt, den es nicht mehr gibt.
        await bench.Server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("ALTER TABLE approval_states RENAME TO x_states");
            foreach (var table in new[] { "approval_participants", "approval_schedules" }) await tx.ExecuteAsync($"CREATE TABLE x_{table} AS SELECT * FROM {table}");
            foreach (var table in new[] { "approval_participants", "approval_schedules", "approval_files" }) await tx.ExecuteAsync($"DROP TABLE {table}");
            await tx.ExecuteAsync("DROP INDEX approval_states_file");
            await tx.ExecuteAsync("DROP INDEX approval_states_step");
            await tx.ExecuteAsync("ALTER TABLE approval_events DROP COLUMN reason");
            await tx.ExecuteAsync(
                """
                CREATE TABLE approval_states (revision_id TEXT NOT NULL PRIMARY KEY, file_id TEXT NOT NULL, workflow_id TEXT NOT NULL, step_id TEXT NOT NULL, author_id TEXT, since BIGINT NOT NULL, changed_by TEXT NOT NULL, changed_by_id TEXT, comment TEXT);
                CREATE INDEX approval_states_file ON approval_states (file_id);
                CREATE INDEX approval_states_step ON approval_states (step_id);
                CREATE TABLE approval_participants (revision_id TEXT NOT NULL REFERENCES approval_states (revision_id) ON DELETE CASCADE, principal_id TEXT NOT NULL, name TEXT NOT NULL, PRIMARY KEY (revision_id, principal_id));
                CREATE TABLE approval_schedules (id TEXT NOT NULL PRIMARY KEY, file_id TEXT NOT NULL, revision_id TEXT NOT NULL REFERENCES approval_states (revision_id) ON DELETE CASCADE, transition_id TEXT NOT NULL, due_at BIGINT NOT NULL,
                    comment TEXT, signature TEXT, recipients TEXT, created_at BIGINT NOT NULL, created_by TEXT NOT NULL);
                CREATE UNIQUE INDEX approval_schedules_transition ON approval_schedules (revision_id, transition_id);
                CREATE INDEX approval_schedules_due ON approval_schedules (due_at);
                INSERT INTO approval_states SELECT revision_id, file_id, workflow_id, step_id, author_id, since, changed_by, changed_by_id, comment FROM x_states;
                INSERT INTO approval_participants SELECT revision_id, principal_id, name FROM x_approval_participants;
                INSERT INTO approval_schedules SELECT id, file_id, revision_id, transition_id, due_at, comment, signature, recipients, created_at, created_by FROM x_approval_schedules;
                DROP TABLE x_approval_participants;
                DROP TABLE x_approval_schedules;
                DROP TABLE x_states;
                """);
            await tx.ExecuteAsync("UPDATE approval_states SET step_id = 'weg' WHERE file_id = @Id", new { lost.Id });
            await tx.ExecuteAsync("DELETE FROM schema_migrations WHERE module = 'approval' AND number = 2");
        });
        Assert.Equal(1, await bench.Server.Get<Migrator>().RunAsync());

        Assert.Single((await bench.Service.FileAsync(bench.System, file.Id)).Draft!.Schedules);
        Assert.Null((await bench.Service.FileAsync(bench.System, lost.Id)).Draft);
        await bench.Server.Get<IEnumerable<Setzerei.Core.Operations.IScheduledTask>>().Single(t => t.Name == "approval.repair").RunAsync(default);
        Assert.Equal("draft", await bench.StepAsync(lost.Id));
        bench.Server.Time.Advance(TimeSpan.FromDays(2));
        Assert.Equal(1, await bench.Service.RunDueAsync());
        Assert.Equal("1.0", (await bench.FileAsync(file.Id)).PublishedRevision?.Replace("2.0", "1.0", StringComparison.Ordinal));
    }
}
