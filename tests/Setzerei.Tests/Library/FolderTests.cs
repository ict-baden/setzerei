// SPDX-License-Identifier: MIT
using System.IO.Compression;
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Library;

/// <summary>Ordner, Verschieben, Kopieren, Papierkorb, Rechte an Ordnern und Pakete.</summary>
public sealed class FolderTests
{
    [DbTheory]
    public async Task Folders_are_created_renamed_and_shown_by_right(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var folders = server.Folders();
        var parent = await folders.CreateAsync(server.System, new FolderInput { Name = "Standorte", Description = "Alle", Tags = new Optional<IReadOnlyList<string>>(["Bern"], true) });
        var child = await folders.CreateAsync(server.System, new FolderInput { ParentId = parent.Id, Name = "Bern" });
        await folders.CreateAsync(server.System, new FolderInput { ParentId = parent.Id, Name = "Zug" });
        await folders.CreateAsync(server.System, new FolderInput { ParentId = parent.Id, Name = "bern" }).Throws(CommonErrors.NameTaken);
        await folders.CreateAsync(server.System, new FolderInput { ParentId = "gibtesnicht", Name = "x" }).Throws(CommonErrors.NotFound);
        foreach (var bad in new[] { "", "a/b", @"a\b", "..", "x.", "NUL" }) await folders.CreateAsync(server.System, new FolderInput { Name = bad }).Throws(CommonErrors.Invalid);

        // Wer nur einen Unterordner sieht, bekommt den Weg dorthin als Durchgang.
        var guest = await server.AccessAsync([], (child.Id, Samples.Reader));
        var tree = await folders.TreeAsync(guest);
        Assert.Equal([("Standorte", true, 0), ("Bern", false, 3)], tree.Items.Select(f => (f.Name, f.Passage, f.Rights.Count)));
        Assert.Null(tree.Items[0].Description);
        await folders.UpdateAsync(guest, child.Id, new FolderInput { Name = "x" }, null).Throws(CommonErrors.Forbidden);

        var renamed = await folders.UpdateAsync(server.System, parent.Id, new FolderInput { Name = "Orte" }, parent.Version);
        Assert.Equal("Orte/Bern", (await folders.GetAsync(server.System, child.Id)).Path);
        await folders.UpdateAsync(server.System, parent.Id, new FolderInput { Name = "Alt" }, parent.Version).Throws(CommonErrors.Changed);
        Assert.Equal(["Bern"], renamed.Tags);
    }

    [DbTheory]
    public async Task Moving_checks_both_ends(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var transfer = server.Get<TransferService>();
        var file = await server.PutAsync("A/a.txt", Samples.Text("a"));
        await server.PutAsync("B/a.txt", Samples.Text("b"));
        await server.PutAsync("A/Unter/u.txt", Samples.Text("u"));
        var (a, b, sub) = (await server.FolderAsync("A"), await server.FolderAsync("B"), await server.FolderAsync("A/Unter"));

        async Task<string?> MoveAsync(IAccess access, string[] files, string[] folders, string? target) =>
            Assert.Single((await transfer.MoveAsync(access, new TransferInput { FileIds = files, FolderIds = folders, TargetFolderId = target })).Results).Error?.Code;

        Assert.Equal(LibraryErrors.TargetSame.Code, await MoveAsync(server.System, [file.Id], [], a));
        Assert.Equal(LibraryErrors.TargetInside.Code, await MoveAsync(server.System, [], [a], sub));
        Assert.Equal(LibraryErrors.TargetInside.Code, await MoveAsync(server.System, [], [a], a));
        var onlyA = await server.AccessAsync(Samples.Reader, (a, Samples.Editor));
        Assert.Equal(CommonErrors.Forbidden.Code, await MoveAsync(onlyA, [file.Id], [], null));
        var noDelete = await server.AccessAsync([FolderRight.See, FolderRight.Read, FolderRight.Write]);
        Assert.Equal(CommonErrors.Forbidden.Code, await MoveAsync(noDelete, [file.Id], [], null));

        Assert.Null(await MoveAsync(server.System, [], [sub], b));
        Assert.Equal("B/Unter/u.txt", (await server.Files().FindAsync(server.System, "B/Unter/u.txt")).Path);
        Assert.Null(await MoveAsync(server.System, [file.Id], [], null));
        Assert.Equal("a.txt", (await server.Files().GetAsync(server.System, file.Id)).Path);
        // Ein vergebener Name bekommt eine Nummer; überschrieben wird nie.
        Assert.Null(await MoveAsync(server.System, [file.Id], [], b));
        Assert.Matches(@"^B/a \(2\)\.txt$", (await server.Files().GetAsync(server.System, file.Id)).Path);
    }

    [DbTheory]
    public async Task Copies_start_over_with_the_latest_content(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var transfer = server.Get<TransferService>();
        var file = await server.PutAsync("A/a.plakette", Samples.Template("Eins"));
        await server.Files().SaveAsync(server.System, file.Id, Samples.Template("Zwei"), null, null);
        await server.PutAsync("A/Unter/u.txt", Samples.Text("u"));
        var a = await server.FolderAsync("A");
        var same = Assert.Single((await transfer.CopyAsync(server.System, new TransferInput { FileIds = [file.Id], TargetFolderId = a })).Results);
        Assert.True(same.Ok && same.Name != "a.plakette");
        var copy = await server.Files().GetAsync(server.System, same.NewId!);
        Assert.Equal(("1.0", 1), (copy.Revision, copy.RevisionCount));
        Assert.Equal(Samples.Template("Zwei"), (await server.Files().ContentAsync(server.System, copy.Id, null)).Bytes);

        var folder = Assert.Single((await transfer.CopyAsync(server.System, new TransferInput { FolderIds = [a] })).Results);
        Assert.True(folder.Ok);
        var tree = await server.Folders().TreeAsync(server.System);
        Assert.Equal(["A", "A (2)", "A (2)/Unter", "A/Unter"], tree.Items.Select(f => f.Path).Order(StringComparer.Ordinal));
        Assert.Equal(2, (await server.Files().ListAsync(server.System, new ListQuery(), new FileScope(folder.NewId, false, false))).Items.Count);
        Assert.Equal(LibraryErrors.TargetInside.Code, Assert.Single((await transfer.CopyAsync(server.System, new TransferInput { FolderIds = [a], TargetFolderId = a })).Results).Error?.Code);
    }

    [DbTheory]
    public async Task Trash_keeps_everything_until_it_is_purged(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind, services: s => s.AddSingleton<FakeGate>().AddSingleton<IApprovalGate>(p => p.GetRequiredService<FakeGate>()));
        var trash = server.Get<TrashService>();
        var file = await server.PutAsync("A/a.txt", Samples.Text("a"));
        await server.PutAsync("A/Unter/u.txt", Samples.Text("u"));
        var a = await server.FolderAsync("A");
        await trash.DeleteFileAsync(server.System, file.Id, file.Version);
        await server.Files().GetAsync(server.System, file.Id).Throws(CommonErrors.NotFound);
        Assert.Null(await server.Db.ReadAsync(r => server.Get<ILibrary>().RevisionAsync(r, file.RevisionId)));
        await server.PutAsync("A/a.txt", Samples.Text("neu")); // der Name ist wieder frei

        await trash.DeleteFolderAsync(server.System, a, null);
        Assert.Empty((await server.Folders().TreeAsync(server.System)).Items);
        var items = (await trash.ListAsync(server.System, new ListQuery())).Items;
        Assert.Equal([("folder", "A", 2), ("file", "a.txt", 1)], items.Select(i => (i.Kind, i.Name, i.FileCount)));
        Assert.True(items[1].OriginMissing);

        // Der alte Ort liegt selbst im Papierkorb: ohne Ziel ein Fehler, mit Ziel geht es.
        Assert.Equal(LibraryErrors.OriginMissing.Code, Assert.Single((await trash.RestoreAsync(server.System, [items[1].Id], default)).Results).Error?.Code);
        Assert.True(Assert.Single((await trash.RestoreAsync(server.System, [items[0].Id], default)).Results).Ok);
        Assert.Equal("A/Unter/u.txt", (await server.Files().FindAsync(server.System, "a/unter/u.txt")).Path);
        var restored = Assert.Single((await trash.RestoreAsync(server.System, [items[1].Id], default)).Results);
        Assert.True(restored.Ok && restored.Name != "a.txt"); // der Name ist vergeben, nichts wird überschrieben
        Assert.Equal(file.Id, restored.NewId);

        var other = await server.FolderAsync("B");
        await trash.DeleteFileAsync(server.System, file.Id, null);
        var entry = Assert.Single((await trash.ListAsync(server.System, new ListQuery())).Items);
        Assert.True(Assert.Single((await trash.RestoreAsync(server.System, [entry.Id], new Optional<string?>(other, true))).Results).Ok);
        Assert.StartsWith("B/", (await server.Files().GetAsync(server.System, file.Id)).Path);

        await trash.DeleteFileAsync(server.System, file.Id, null);
        Assert.Equal(1, await trash.EmptyAsync(server.System));
        Assert.Equal([file.Id], server.Get<FakeGate>().Purged);
        Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<int>("SELECT COUNT(*) FROM library_revisions WHERE file_id = @Id", new { file.Id })));
    }

    [DbTheory]
    public async Task Trash_is_separated_by_rights(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var trash = server.Get<TrashService>();
        var file = await server.PutAsync("Personal/a.txt", Samples.Text("a"));
        await server.PutAsync("Versand/b.txt", Samples.Text("b"));
        var personal = await server.FolderAsync("Personal");
        foreach (var path in new[] { "Personal/a.txt", "Versand/b.txt" }) await trash.DeleteFileAsync(server.System, (await server.Files().FindAsync(server.System, path)).Id, null);
        var (_, keeper) = await server.AccountAsync(Samples.Editor, [Permissions.LibraryTrashView, Permissions.LibraryTrashRestore], (personal, []));
        var visible = Assert.Single((await trash.ListAsync(keeper, new ListQuery())).Items);
        Assert.Equal("b.txt", visible.Name);
        var hidden = (await trash.ListAsync(server.System, new ListQuery())).Items.Single(i => i.ItemId == file.Id);
        Assert.False(Assert.Single((await trash.RestoreAsync(keeper, [hidden.Id], default)).Results).Ok);
        await trash.PurgeAsync(keeper, [visible.Id]).Throws(CommonErrors.Forbidden);
        await trash.ListAsync(await server.AccessAsync(Samples.Manager), new ListQuery()).Throws(CommonErrors.Forbidden);
    }

    [DbTheory]
    public async Task Cleanup_expires_trash_and_old_drafts(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await FileTests.SetAsync(server, "library.general", new { trashDays = 30, keepDrafts = 2 });
        var file = await server.PutAsync("a.txt", Samples.Text("0"));
        for (var i = 1; i <= 5; i++) await server.Files().SaveAsync(server.System, file.Id, Samples.Text($"{i}"), null, null);
        var old = await server.PutAsync("alt.txt", Samples.Text("alt"));
        await server.Get<TrashService>().DeleteFileAsync(server.System, old.Id, null);
        var task = ActivatorUtilities.CreateInstance<LibraryCleanupTask>(server.Services);
        await task.RunAsync(default);
        Assert.Single((await server.Get<TrashService>().ListAsync(server.System, new ListQuery())).Items);
        Assert.Equal(6, (await server.Files().RevisionsAsync(server.System, file.Id)).Count);
        server.Time.Advance(TimeSpan.FromDays(31));
        await task.RunAsync(default);
        // Ohne Ablauf war jede Revision einmal veröffentlicht; solche bleiben für den Nachdruck.
        Assert.Equal(6, (await server.Files().RevisionsAsync(server.System, file.Id)).Count);
        Assert.Empty((await server.Get<TrashService>().ListAsync(server.System, new ListQuery())).Items);
    }

    [DbTheory]
    public async Task Cleanup_thins_old_drafts_of_a_workflow(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind, services: s => s.AddSingleton<FakeGate>().AddSingleton<IApprovalGate>(p => p.GetRequiredService<FakeGate>()));
        await FileTests.SetAsync(server, "library.general", new { keepDrafts = 2 });
        var gate = server.Get<FakeGate>();
        gate.Folders.Add(await server.FolderAsync("Freigabe"));
        var file = await server.PutAsync("Freigabe/a.txt", Samples.Text("0"));
        var revisions = new List<string> { file.RevisionId };
        for (var i = 1; i <= 5; i++) revisions.Add((await server.Files().SaveAsync(server.System, file.Id, Samples.Text($"{i}"), null, null)).File.RevisionId);
        gate.Lock(revisions[2]); // schon einmal zur Prüfung gegeben
        var task = ActivatorUtilities.CreateInstance<LibraryCleanupTask>(server.Services);
        await task.RunAsync(default);
        Assert.Equal(6, (await server.Files().RevisionsAsync(server.System, file.Id)).Count);
        server.Time.Advance(TimeSpan.FromDays(31));
        await task.RunAsync(default);
        Assert.Equal(["1.5", "1.4", "1.2"], (await server.Files().RevisionsAsync(server.System, file.Id)).Select(r => r.Number));
    }

    [DbTheory]
    public async Task Folders_with_locked_files_cannot_be_moved_or_deleted(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var file = await server.PutAsync("A/Unter/a.txt", Samples.Text("a"));
        var a = await server.FolderAsync("A");
        var b = await server.FolderAsync("B");
        var (anna, bert) = (await server.AccessAsync(Samples.Editor), await server.AccessAsync(Samples.Editor));
        await server.Files().CheckOutAsync(anna, file.Id);
        var error = await server.Get<TrashService>().DeleteFolderAsync(bert, a, null).Throws(LibraryErrors.FolderBlocked);
        Assert.Equal(1, error.Args!["count"]);
        Assert.Equal(LibraryErrors.FolderBlocked.Code, Assert.Single((await server.Get<TransferService>().MoveAsync(bert, new TransferInput { FolderIds = [a], TargetFolderId = b })).Results).Error?.Code);
    }

    [DbTheory]
    public async Task Rights_of_roles_on_a_folder_are_changed_in_place(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var folder = await server.FolderAsync("Personal");
        var (userName, _) = await server.AccountAsync(Samples.Reader, []);
        var admin = await server.SignInAsync();
        var roles = (await admin.GetAsync($"/library/folders/{folder}/rights").Ok())["items"]!.AsArray();
        var role = roles.Single(r => ((string)r!["name"]!).EndsWith(userName, StringComparison.Ordinal))!;
        var id = (string)role["roleId"]!;
        var user = await server.SignInAsync(userName);
        await user.GetAsync($"/library/folders/{folder}").Ok();
        await user.GetAsync($"/library/folders/{folder}/rights").Fails(CommonErrors.Forbidden);
        await admin.PutAsync($"/library/folders/{folder}/rights", new { roles = new[] { new { roleId = id, version = (int)role["version"]!, rights = Array.Empty<string>() } } }).Ok();
        await user.GetAsync($"/library/folders/{folder}").Fails(CommonErrors.NotFound);
        await admin.PutAsync($"/library/folders/{folder}/rights", new { roles = new[] { new { roleId = id, version = (int)role["version"]!, rights = new[] { "see" } } } }).Fails(CommonErrors.Changed);
    }

    [DbTheory]
    public async Task Packs_contain_only_what_may_be_read(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.PutAsync("A/a.txt", Samples.Text("a"));
        await server.PutAsync("A/Geheim/g.txt", Samples.Text("g"));
        var other = await server.PutAsync("B/a.txt", Samples.Text("b"));
        var (a, hidden) = (await server.FolderAsync("A"), await server.FolderAsync("A/Geheim"));
        var reader = await server.AccessAsync(Samples.Reader, (hidden, []));
        var packs = server.Get<PackService>();
        using var stream = new MemoryStream();
        await packs.WriteAsync(await packs.PlanAsync(reader, [other.Id], [a]), stream);
        using var zip = new ZipArchive(stream);
        Assert.Equal(["A/", "A/a.txt", "a.txt"], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        await packs.PlanAsync(reader, [], [hidden]).Throws(CommonErrors.NotFound);
    }
}
