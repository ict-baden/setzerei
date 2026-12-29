// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Library;

/// <summary>Dateien, Revisionen, Sperren und Veröffentlichung.</summary>
public sealed class FileTests
{
    [DbTheory]
    public async Task A_template_may_refer_to_folders_beside_one_that_the_upload_creates(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.PutAsync("Bilder/Logo.png", Samples.Png());
        static byte[] Picture(string path) => Samples.Template(change: l => Samples.Add(l, new Plakette.Core.Model.ImageItem { X = 2, Y = 2, WidthMm = 20, HeightMm = 10, Path = path }));
        var file = await server.PutAsync("Kunden/Muster/Paket.plakette", Picture("../../Bilder/Logo.png"));
        Assert.DoesNotContain("library.issue", SetzereiJson.Write(file), StringComparison.Ordinal);
        await server.PutAsync("Kunden/Neu/Tief/Paket.plakette", Picture("../../Muster/Paket.png")); // die Datei fehlt noch, das darf sein
        await server.PutAsync("Andere/Paket.plakette", Picture("../../Paket.png")).Throws(LibraryErrors.TemplateBlocked); // führt wirklich hinaus
        Assert.DoesNotContain((await server.Folders().TreeAsync(server.System)).Items, f => f.Name == "Andere"); // und legt nichts an
        await server.Files().UploadAsync(server.System, new UploadInput { FolderId = await server.FolderAsync("Kunden"), Path = "Drei", Name = "Paket.plakette", Content = Picture("../../Bilder/Logo.png"), Conflict = UploadConflict.Error });
    }

    [DbTheory]
    public async Task Upload_creates_folders_revisions_and_history(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var first = await server.PutAsync("Versand/Paket/Adresse.plakette", Samples.Template(), comment: "Erste Fassung");
        Assert.Equal(("Versand/Paket/Adresse.plakette", "1.0", "1.0", LibraryFileKind.Template), (first.Path, first.Revision, first.PublishedRevision, first.Kind));
        Assert.Equal((60d, 30d), (first.Width, first.Height));

        await server.PutAsync("versand/PAKET/adresse.plakette", Samples.Template("Neu")).Throws(CommonErrors.NameTaken);
        var same = await server.PutAsync("versand/PAKET/adresse.plakette", Samples.Template(), conflict: UploadConflict.Revision);
        Assert.Equal((first.Id, "1.0"), (same.Id, same.Revision));
        var second = await server.PutAsync("Versand/Paket/Adresse.plakette", Samples.Template("Neu"), conflict: UploadConflict.Revision, comment: "Text");
        Assert.Equal((first.Id, "1.1", "1.1", 2), (second.Id, second.Revision, second.PublishedRevision, second.RevisionCount));
        var renamed = await server.PutAsync("Versand/Paket/Adresse.plakette", Samples.Template("Anders"), conflict: UploadConflict.Rename);
        Assert.NotEqual(first.Id, renamed.Id);
        Assert.Matches(@"^Adresse \(?2\)?\.plakette$", renamed.Name);

        var revisions = await server.Files().RevisionsAsync(server.System, first.Id);
        Assert.Equal([("1.1", true, "Text"), ("1.0", false, "Erste Fassung")], revisions.Select(r => (r.Number, r.Latest, r.Comment)));
        Assert.Equal(Samples.Template(), (await server.Files().ContentAsync(server.System, first.Id, "1.0")).Bytes);
        Assert.Equal(["file.revised", "file.created"], (await server.Files().HistoryAsync(server.System, first.Id, 10)).Select(h => h.Action));
        Assert.True((await server.Get<AuditService>().VerifyAsync(server.System)).Ok);
    }

    [DbTheory]
    public async Task Unsuitable_files_are_refused(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.PutAsync("programm.exe", [1]).Throws(LibraryErrors.TypeNotAllowed);
        await server.PutAsync("leer.txt", []).Throws(CommonErrors.Invalid);
        await server.PutAsync("kaputt.plakette", Samples.Text("{")).Throws(LibraryErrors.TemplateInvalid);
        await server.PutAsync("CON.txt", [1]).Throws(CommonErrors.Invalid);
        await server.PutAsync("a/../b.txt", [1]).Throws(CommonErrors.Invalid);
        await SetAsync(server, "library.general", new { maxFileMegabytes = 1, commentRequired = true });
        await server.PutAsync("gross.txt", new byte[1024 * 1024 + 1], comment: "x").Throws(LibraryErrors.FileTooLarge);
        var id = (await server.PutAsync("neu.txt", [65])).Id; // die erste Fassung erklärt sich selbst
        await server.PutAsync("neu.txt", [66], conflict: UploadConflict.Revision).Throws(CommonErrors.Invalid);
        await server.Files().SaveAsync(server.System, id, [66], " ", null).Throws(CommonErrors.Invalid);
        await server.PutAsync("neu.txt", [66], conflict: UploadConflict.Revision, comment: "Grund");
        Assert.Equal(1, await server.Db.ReadAsync(r => r.ScalarAsync<int>("SELECT COUNT(*) FROM library_files")));
    }

    [DbTheory]
    public async Task Only_the_owner_changes_a_checked_out_file(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var files = server.Files();
        await server.FolderAsync("Test"); // Rechte gelten für Ordner, die es beim Laden gab
        var (anna, bert, chef) = (await server.AccessAsync(Samples.Editor), await server.AccessAsync(Samples.Editor), await server.AccessAsync(Samples.Manager));
        var id = (await server.PutAsync("Test/a.plakette", Samples.Template())).Id;
        await files.CheckInAsync(anna, id, null, null).Throws(LibraryErrors.NotCheckedOut);
        Assert.True((await files.CheckOutAsync(anna, id)).CheckedOut!.Mine);
        await files.CheckOutAsync(anna, id); // noch einmal schadet nicht
        Assert.False((await files.GetAsync(bert, id)).CheckedOut!.Mine);
        await files.CheckOutAsync(bert, id).Throws(LibraryErrors.CheckedOut);
        await files.SaveAsync(bert, id, Samples.Template("B"), null, null).Throws(LibraryErrors.CheckedOut);
        await files.UpdateAsync(bert, id, new FileInput { Name = "b.plakette" }, null).Throws(LibraryErrors.CheckedOut);
        await files.RollbackAsync(bert, id, "1.0", null).Throws(LibraryErrors.CheckedOut);
        await server.Get<TrashService>().DeleteFileAsync(bert, id, null).Throws(LibraryErrors.CheckedOut);
        await files.DiscardAsync(bert, id).Throws(LibraryErrors.CheckedOut);
        await files.ReleaseAsync(bert, id).Throws(CommonErrors.Forbidden);

        // Der Zwischenstand gehört nur dem, der ausgecheckt hat.
        await files.SaveWorkingCopyAsync(anna, id, Samples.Template("Zwischenstand"));
        Assert.Equal(Samples.Template("Zwischenstand"), (await files.ContentAsync(anna, id, "working")).Bytes);
        await files.ContentAsync(bert, id, "working").Throws(LibraryErrors.CheckedOut);
        Assert.Equal(Samples.Template(), (await files.ContentAsync(bert, id, null)).Bytes);

        var saved = await files.CheckInAsync(anna, id, null, "Fertig");
        Assert.Equal(("revised", "1.1", null), (saved.Result, saved.File.Revision, saved.File.CheckedOut));
        Assert.Equal(Samples.Template("Zwischenstand"), (await files.ContentAsync(bert, id, null)).Bytes);

        await files.CheckOutAsync(anna, id);
        Assert.Equal("unchanged", (await files.CheckInAsync(anna, id, null, null)).Result);
        await files.CheckOutAsync(anna, id);
        Assert.Null((await files.ReleaseAsync(chef, id)).CheckedOut);
        await files.SaveWorkingCopyAsync(anna, id, Samples.Template("Zu spät")).Throws(LibraryErrors.NotCheckedOut);
        await files.CheckOutAsync(bert, id);
        await files.SaveWorkingCopyAsync(bert, id, Samples.Template("Verworfen"));
        Assert.Equal("1.1", (await files.DiscardAsync(bert, id)).Revision);
    }

    [DbTheory]
    public async Task Rolling_back_adds_a_revision(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var id = (await server.PutAsync("a.plakette", Samples.Template("Eins"))).Id;
        await server.Files().SaveAsync(server.System, id, Samples.Template("Zwei"), null, null);
        var file = await server.Files().RollbackAsync(server.System, id, "1.0", "Zwei war falsch");
        Assert.Equal(("1.2", 3), (file.Revision, file.RevisionCount));
        var latest = (await server.Files().RevisionsAsync(server.System, id))[0];
        Assert.Equal((RevisionOrigin.RolledBack, "1.0", "Zwei war falsch"), (latest.Origin, latest.Source, latest.Comment));
        Assert.Equal(Samples.Template("Eins"), (await server.Files().ContentAsync(server.System, id, null)).Bytes);
        await server.Files().RollbackAsync(server.System, id, "9.9", null).Throws(LibraryErrors.RevisionNotFound);
    }

    [DbTheory]
    public async Task Numbering_and_versioning_follow_the_settings(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await SetAsync(server, "library.general", new { numbering = "majorOnly" });
        var id = (await server.PutAsync("a.txt", Samples.Text("1"))).Id;
        Assert.Equal("2.0", (await server.Files().SaveAsync(server.System, id, Samples.Text("2"), null, null)).File.Revision);
        await SetAsync(server, "library.general", new { versioning = false });
        await server.Files().SaveAsync(server.System, id, Samples.Text("3"), null, null);
        var file = (await server.Files().SaveAsync(server.System, id, Samples.Text("4"), null, null)).File;
        // Die versionierten Revisionen bleiben, die unversionierte wird ersetzt.
        Assert.Equal(["3.0", "2.0", "1.0"], (await server.Files().RevisionsAsync(server.System, id)).Select(r => r.Number));
        Assert.Equal(file.Revision, file.PublishedRevision);
        Assert.Equal("4", System.Text.Encoding.UTF8.GetString((await server.Files().ContentAsync(server.System, id, null)).Bytes));
    }

    [DbTheory]
    public async Task Properties_need_the_current_version(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var file = await server.PutAsync("a.txt", Samples.Text("1"));
        var changed = await server.Files().UpdateAsync(server.System, file.Id, new FileInput { Name = "b.txt", Description = "Notiz", Tags = new Optional<IReadOnlyList<string>>(["Versand", "versand", "Neu"], true) }, file.Version);
        Assert.Equal(("b.txt", "Notiz"), (changed.Name, changed.Description));
        Assert.Equal(["Neu", "Versand"], changed.Tags.Order());
        await server.Files().UpdateAsync(server.System, file.Id, new FileInput { Description = "Alt" }, file.Version).Throws(CommonErrors.Changed);
        await server.Files().UpdateAsync(server.System, file.Id, new FileInput { Name = "b.plakette" }, null).Throws(CommonErrors.Invalid);
        await server.PutAsync("c.txt", Samples.Text("1"));
        await server.Files().UpdateAsync(server.System, file.Id, new FileInput { Name = "C.TXT" }, null).Throws(CommonErrors.NameTaken);
        Assert.Equal([("Neu", 1), ("Versand", 1)], (await server.Files().TagsAsync(server.System)).Select(t => (t.Name, t.Count)).OrderBy(t => t.Name));
    }

    [DbTheory]
    public async Task Lists_filter_search_and_respect_rights(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.PutAsync("Versand/Paket.plakette", Samples.Template("Zerbrechlich {Artikel}"));
        await server.PutAsync("Versand/logo.png", Samples.Png());
        await server.PutAsync("Personal/Ausweis.plakette", Samples.Template("Streng vertraulich"));
        var (versand, personal) = (await server.FolderAsync("Versand"), await server.FolderAsync("Personal"));
        var reader = await server.AccessAsync(Samples.Reader, (personal, []));

        async Task<string[]> Names(IAccess access, FileScope scope, string? search = null, params (string, string)[] filter) =>
            [.. (await server.Files().ListAsync(access, new ListQuery { Text = search, Filters = [.. filter.Select(f => new ListFilter(f.Item1, f.Item2))] }, scope)).Items.Select(f => f.Name)];

        Assert.Empty(await Names(server.System, new FileScope(null, false, false)));
        Assert.Equal(["Ausweis.plakette", "logo.png", "Paket.plakette"], await Names(server.System, new FileScope(null, true, false)));
        Assert.Equal(["logo.png", "Paket.plakette"], await Names(reader, new FileScope(null, true, false)));
        Assert.Equal(["Paket.plakette"], await Names(reader, new FileScope(versand, false, false), null, ("kind", "template")));
        Assert.Equal(["Paket.plakette"], await Names(server.System, new FileScope(null, true, false), "paket"));
        Assert.Empty(await Names(server.System, new FileScope(null, true, false), "zerbrechlich"));
        Assert.Equal(["Paket.plakette"], await Names(server.System, new FileScope(null, true, true), "zerbrechlich"));
        Assert.Empty(await Names(reader, new FileScope(null, true, true), "vertraulich"));
        await Names(reader, new FileScope(personal, false, false)).Throws(CommonErrors.NotFound);

        var secret = (await server.Files().FindAsync(server.System, "personal/ausweis")).Id;
        await server.Files().GetAsync(reader, secret).Throws(CommonErrors.NotFound);
        await server.Files().FindAsync(reader, "Personal/Ausweis.plakette").Throws(CommonErrors.NotFound);
        await server.Files().ContentAsync(reader, secret, null).Throws(CommonErrors.NotFound);
        await server.Get<LibraryService>().GetForPrintAsync(reader, secret).Throws(CommonErrors.NotFound);
    }

    [DbTheory]
    public async Task Workflows_decide_what_is_published(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind, services: s => s.AddSingleton<FakeGate>().AddSingleton<IApprovalGate>(p => p.GetRequiredService<FakeGate>()));
        var gate = server.Get<FakeGate>();
        gate.Folders.Add(await server.FolderAsync("Freigabe"));
        var library = server.Get<ILibrary>();
        var (reader, editor) = (await server.AccessAsync(Samples.Reader), await server.AccessAsync(Samples.Editor));
        var draft = await server.PutAsync("Freigabe/a.plakette", Samples.Template("Entwurf"));
        Assert.Equal(("1.0", null, ApprovalStatus.InWork), (draft.Revision, draft.PublishedRevision, draft.State!.Status));
        await library.GetForPrintAsync(reader, draft.Id).Throws(CommonErrors.NotFound); // Entwürfe sieht nur, wer darf
        await library.GetForPrintAsync(editor, draft.Id).Throws(LibraryErrors.NotPublished);

        Assert.Equal("1.0", await gate.PublishAsync(server.Db, server.System.Actor, draft.RevisionId));
        Assert.Equal("1.0", (await library.GetForPrintAsync(reader, "freigabe/a")).Revision);
        await server.Files().SaveAsync(editor, draft.Id, Samples.Template("Neuer Entwurf"), null, null);
        var (seen, edited) = (await server.Files().GetAsync(reader, draft.Id), await server.Files().GetAsync(editor, draft.Id));
        Assert.Equal(("1.0", "1.1"), (seen.Revision, edited.Revision));
        Assert.Equal("1.0", (await library.GetForPrintAsync(editor, draft.Id)).Revision);
        await library.GetForPrintAsync(reader, draft.Id, "latest").Throws(LibraryErrors.DraftsForbidden);
        Assert.Equal(Samples.Template("Neuer Entwurf"), (await library.GetForPrintAsync(editor, draft.Id, "latest", TemplateUse.Preview)).Content);
        Assert.Single(await server.Files().RevisionsAsync(reader, draft.Id));

        gate.Lock(edited.RevisionId);
        await server.Files().CheckOutAsync(editor, draft.Id).Throws(CommonErrors.Forbidden);
        await server.Files().SaveAsync(editor, draft.Id, Samples.Template("X"), null, null).Throws(CommonErrors.Forbidden);

        Assert.Equal("2.0", await gate.PublishAsync(server.Db, server.System.Actor, edited.RevisionId));
        Assert.Equal("2.0", (await library.GetForPrintAsync(reader, draft.Id)).Revision);

        await server.Db.WriteAsync(tx => server.Get<IRevisionPublishing>().WithdrawAsync(tx, server.System.Actor, edited.RevisionId));
        await library.GetForPrintAsync(reader, draft.Id).Throws(CommonErrors.NotFound);
    }

    [DbTheory]
    public async Task Retired_templates_stay_visible_but_do_not_print(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var (editor, manager) = (await server.AccessAsync(Samples.Editor), await server.AccessAsync(Samples.Manager));
        var id = (await server.PutAsync("a.plakette", Samples.Template())).Id;
        await server.Files().UpdateAsync(editor, id, new FileInput { Retired = true }, null).Throws(CommonErrors.Forbidden);
        Assert.True((await server.Files().UpdateAsync(manager, id, new FileInput { Retired = true }, null)).Retired);
        var library = server.Get<ILibrary>();
        await library.GetForPrintAsync(editor, id).Throws(LibraryErrors.Retired);
        await library.GetForPrintAsync(editor, id, use: TemplateUse.Preview);
        Assert.Empty((await library.TemplatesAsync(editor)).Items);
        await server.Files().BulkAsync(manager, "activate", [id], null);
        Assert.Equal("a.plakette", Assert.Single((await library.TemplatesAsync(editor)).Items).Path);
    }

    [Fact]
    public async Task Printable_templates_are_sorted_by_path_or_name()
    {
        await using var server = await SetzereiFixture.StartAsync();
        foreach (var path in new[] { "b/Adler.plakette", "a/Zange.plakette", "a/Birne.plakette", "Mast.plakette" }) await server.PutAsync(path, Samples.Template());
        var library = server.Get<ILibrary>();
        Assert.Equal(["a/Birne", "a/Zange", "b/Adler", "Mast"], await All(null));
        Assert.Equal(["Mast", "b/Adler", "a/Zange", "a/Birne"], await All("-path"));
        Assert.Equal(["b/Adler", "a/Birne", "Mast", "a/Zange"], await All("name"));
        Assert.Equal(["a/Zange", "Mast", "a/Birne", "b/Adler"], await All("-name"));
        await library.TemplatesAsync(server.System, sort: "size").Throws(CommonErrors.BadRequest);

        // seitenweise, damit auch der Zeiger der Reihenfolge folgt
        async Task<List<string>> All(string? sort)
        {
            var found = new List<string>();
            string? cursor = null;
            do
            {
                var page = await library.TemplatesAsync(server.System, limit: 1, cursor: cursor, sort: sort);
                found.AddRange(page.Items.Select(f => f.Path.Replace(".plakette", "")));
                cursor = page.Next;
            } while (cursor is not null);
            return found;
        }
    }

    [DbTheory]
    public async Task Concurrent_saves_never_lose_a_revision(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var id = (await server.PutAsync("a.txt", Samples.Text("0"))).Id;
        await Task.WhenAll(Enumerable.Range(1, 12).Select(i => server.Files().SaveAsync(server.System, id, Samples.Text($"{i}"), null, null)));
        var revisions = await server.Files().RevisionsAsync(server.System, id);
        Assert.Equal(Enumerable.Range(0, 13).Reverse().Select(i => $"1.{i}"), revisions.Select(r => r.Number));
        // Zwei gleichzeitige Neuanlagen desselben Namens: genau eine gewinnt.
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Record.ExceptionAsync(() => server.PutAsync("Neu/b.txt", Samples.Text($"{i}")))));
        Assert.Equal(1, results.Count(r => r is null));
        Assert.All(results.OfType<Exception>(), e => Assert.Equal(CommonErrors.NameTaken.Code, Assert.IsType<ApiException>(e).Code));
    }

    internal static async Task SetAsync(SetzereiFixture server, string section, object value)
    {
        var client = await server.SignInAsync();
        var version = (int)(await client.GetAsync($"/settings/{section}").Ok())["version"]!;
        await client.PutAsync($"/settings/{section}", new { version, value }).Ok();
    }
}
