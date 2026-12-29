// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Clients;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Tests.Approval;
using Setzerei.Tests.Library;
using Setzerei.Tests.Operations;

namespace Setzerei.Tests.Clients;

/// <summary>Änderungen seit einem Stand, Beobachten mit Hinweis und Mail, Auskünfte für Programme.</summary>
public sealed class WatchTests
{
    [DbTheory]
    public async Task Programs_ask_for_changes_since_a_position(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.PutAsync("Versand/Alt.plakette", Samples.Template());
        var secret = await server.FolderAsync("Geheim");
        var client = await server.SignInAsync();
        var reader = await server.SignInAsync((await server.AccountAsync(Samples.Reader, [], (secret, []))).UserName);
        var start = await client.GetAsync("/library/changes").Ok();
        Assert.Empty(start["items"]!.AsArray());
        var since = (string)start["next"]!;

        var id = (await server.PutAsync("Versand/Paket.plakette", Samples.Template())).Id;
        await server.PutAsync("Versand/Paket.plakette", Samples.Template("Neu"), conflict: UploadConflict.Revision);
        await server.PutAsync("Geheim/Rezept.plakette", Samples.Template());
        await server.Get<TrashService>().DeleteFileAsync(server.System, id, null, default);

        async Task<IReadOnlyList<string>> ChangesAsync(TestClient who, string from) =>
            [.. (await who.GetAsync($"/library/changes?since={Uri.EscapeDataString(from)}").Ok())["items"]!.AsArray().Select(c => $"{(string)c!["name"]!} {(string)c["change"]!} {(bool)c["available"]!}")];
        Assert.Equal(["Paket.plakette created False", "Paket.plakette revised False", "Rezept.plakette created True", "Paket.plakette trashed False"], await ChangesAsync(client, since));
        Assert.DoesNotContain(await ChangesAsync(reader, since), c => c.StartsWith("Rezept", StringComparison.Ordinal));

        var page = await client.GetAsync($"/library/changes?since={since}&limit=2").Ok();
        Assert.True((bool)page["more"]!);
        Assert.Equal(2, (await ChangesAsync(client, (string)page["next"]!)).Count);
        await client.GetAsync("/library/changes?since=morgen").Fails(CommonErrors.BadRequest);
        await client.GetAsync("/library/changes?limit=0").Fails(CommonErrors.BadRequest);
    }

    [DbTheory]
    public async Task Whoever_saw_a_folder_learns_that_it_moved_out_of_sight(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.PutAsync("Versand/Inland/Paket.plakette", Samples.Template());
        var (parent, inland, hidden) = (await server.FolderAsync("Versand"), await server.FolderAsync("Versand/Inland"), await server.FolderAsync("Geheim"));
        var concealed = await server.FolderAsync("Versand/Rezepturen");
        var kept = await server.FolderAsync("Versand/Ausland");
        // „Rezepturen“ ist eigens verborgen, „Ausland“ eigens sichtbar; „Inland“ erbt und zieht deshalb außer Sicht.
        var (name, me) = await server.AccountAsync(Samples.Reader, [], (hidden, []), (concealed, []), (kept, Samples.Reader));
        var reader = await server.SignInAsync(name);
        await server.Get<WatchService>().SetAsync(me, "folder", parent, new WatchInput(false));
        var since = (string)(await reader.GetAsync("/library/changes").Ok())["next"]!;

        foreach (var id in new[] { inland, concealed, kept }) await server.Get<TransferService>().MoveFolderToAsync(server.System, id, hidden, "Weg " + id[^4..]);
        var changes = (await reader.GetAsync($"/library/changes?since={Uri.EscapeDataString(since)}").Ok())["items"]!.AsArray();
        // Inland verschwindet und erscheint am alten Ort. Was eigens verborgen war, bleibt es; was eigens sichtbar ist, steht an beiden Orten.
        Assert.Equal([("Inland", parent, false), ("Ausland", parent, true), ("Weg " + kept[^4..], hidden, true)], changes.Select(c => ((string)c!["name"]!, (string)c["folderId"]!, (bool)c["available"]!)));
        Assert.All(changes, c => Assert.Equal(("folder", "moved"), ((string)c!["kind"]!, (string)c["change"]!)));
        Assert.Contains((await reader.GetAsync("/me/watches/news").Ok())["items"]!.AsArray(), n => (string)n!["change"]!["name"]! == "Inland");

        // Zurück: Jetzt sieht die Person ihn wieder, und vom verborgenen Ort erfährt sie nichts.
        since = (string)(await reader.GetAsync("/library/changes").Ok())["next"]!;
        await server.Get<TransferService>().MoveFolderToAsync(server.System, inland, parent, "Inland");
        var back = Assert.Single((await reader.GetAsync($"/library/changes?since={Uri.EscapeDataString(since)}").Ok())["items"]!.AsArray())!;
        Assert.Equal(("Inland", parent, true), ((string)back["name"]!, (string)back["folderId"]!, (bool)back["available"]!));
    }

    [DbTheory]
    public async Task Watching_a_folder_shows_changes_by_others(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var folder = await server.FolderAsync("Versand");
        await server.FolderAsync("Versand/Inland");
        var (name, me) = await server.AccountAsync(Samples.Editor, []);
        var client = await server.SignInAsync(name);
        await client.PutAsync($"/me/watches/folder/{folder}", new { mail = false }).Ok();
        await client.PutAsync("/me/watches/folder/gibt-es-nicht", new { mail = false }).Fails(CommonErrors.NotFound);
        await client.PutAsync($"/me/watches/drucker/{folder}", new { mail = false }).Fails(CommonErrors.BadRequest);

        await server.PutAsync("Versand/Inland/Paket.plakette", Samples.Template());
        await server.PutAsync("Versand/Eigenes.plakette", Samples.Template(), me);
        await server.PutAsync("Anderswo.plakette", Samples.Template());
        var news = await client.GetAsync("/me/watches/news").Ok();
        var item = Assert.Single(news["items"]!.AsArray())!;
        Assert.Equal(("Paket.plakette", "created", "Versand/Inland", true, 1), ((string)item["change"]!["name"]!, (string)item["change"]!["change"]!, (string)item["path"]!, (bool)item["unseen"]!, (int)news["unseen"]!));
        Assert.Contains("clients.news", (await client.GetAsync("/notices").Ok()).Text, StringComparison.Ordinal);

        await client.PostAsync("/me/watches/seen", new { position = (long)news["position"]! }).Ok();
        Assert.Equal(0, (int)(await client.GetAsync("/me/watches/news").Ok())["unseen"]!);
        Assert.DoesNotContain("clients.news", (await client.GetAsync("/notices").Ok()).Text, StringComparison.Ordinal);

        var watched = Assert.Single((await client.GetAsync("/me/watches").Ok())["items"]!.AsArray())!;
        Assert.Equal(("Versand", "folder"), ((string)watched["name"]!, (string)watched["kind"]!));
        await client.DeleteAsync($"/me/watches/folder/{folder}").Ok();
        await server.PutAsync("Versand/Danach.plakette", Samples.Template());
        Assert.Empty((await client.GetAsync("/me/watches/news").Ok())["items"]!.AsArray());
    }

    [DbTheory]
    public async Task Watching_never_shows_more_than_the_rights(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var server = bench.Server;
        await bench.FolderAsync("Produktion");
        var watches = server.Get<WatchService>();
        var folder = await server.FolderAsync("Produktion");
        await watches.SetAsync(bench.Olga, "folder", folder, new WatchInput(false));
        await watches.SetAsync(bench.Frank, "folder", folder, new WatchInput(false));

        var id = (await server.PutAsync("Produktion/Schild.plakette", Samples.Template(), bench.Greta)).Id;
        await bench.MoveAsync(bench.Greta, id, "approval");
        Assert.Empty((await watches.NewsAsync(bench.Olga)).Items); // von Entwürfen erfährt sie nichts
        Assert.Contains("created", (await watches.NewsAsync(bench.Frank)).Items.Select(i => i.Change.Change));
        await bench.MoveAsync(bench.Frank, id, "released");
        Assert.Contains("published", (await watches.NewsAsync(bench.Olga)).Items.Select(i => i.Change.Change));
        Assert.DoesNotContain("published", (await watches.NewsAsync(bench.Frank)).Items.Select(i => i.Change.Change)); // das war er selbst
    }

    [DbTheory]
    public async Task News_arrive_as_one_mail_after_a_while(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await using var smtp = new FakeSmtp();
        await MailTests.ConfigureAsync(server, smtp);
        await server.ChangeAsync<GeneralSettings>(s => s with { PublicUrl = "https://etiketten.example" });
        var folder = await server.FolderAsync("Versand");
        var (name, me) = await server.AccountAsync(Samples.Editor, []);
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE security_users SET email = 'ina@example.com', language = 'de' WHERE id = @UserId", new { me.Actor.UserId }));
        await server.Get<WatchService>().SetAsync(me, "folder", folder, new WatchInput(true));
        await server.PutAsync("Versand/Paket.plakette", Samples.Template());
        await server.PutAsync("Versand/Paket.plakette", Samples.Template("Neu"), conflict: UploadConflict.Revision);
        await server.PutAsync("Versand/Palette.plakette", Samples.Template());

        await server.RunAsync("clients.watchMails");
        Assert.Equal(0, await QueuedAsync()); // erst, wenn eine Weile Ruhe ist
        server.Time.Advance(TimeSpan.FromMinutes(11));
        await server.RunAsync("clients.watchMails");
        await server.RunAsync("clients.watchMails");
        Assert.Equal(1, await QueuedAsync());
        await MailTests.UntilAsync(() => !smtp.Received.IsEmpty);
        var (to, message) = Assert.Single(smtp.Received);
        Assert.Equal("ina@example.com", to);
        Assert.Contains("Versand/Paket.plakette", message.TextBody!, StringComparison.Ordinal);
        Assert.Contains("neue Fassung", message.TextBody!, StringComparison.Ordinal);
        Assert.Contains("https://etiketten.example/#/beobachtet", message.TextBody!, StringComparison.Ordinal);
        Assert.Equal(1, message.TextBody!.Split("Paket.plakette").Length - 1); // je Datei eine Zeile

        // Wer schon im Browser nachgesehen hat, bekommt keine.
        await server.PutAsync("Versand/Karton.plakette", Samples.Template());
        var client = await server.SignInAsync(name);
        await client.PostAsync("/me/watches/seen", new { position = (long)(await client.GetAsync("/me/watches/news").Ok())["position"]! }).Ok();
        server.Time.Advance(TimeSpan.FromMinutes(11));
        await server.RunAsync("clients.watchMails");
        Assert.Equal(1, await QueuedAsync());

        Task<long> QueuedAsync() => server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM mails WHERE kind = 'clients.news'"));
    }

    [Fact]
    public async Task Programs_learn_whether_they_fit_before_signing_in()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var program = server.Anonymous();
        var fits = await program.GetAsync("/client/compatibility?program=Plakette&version=1.5.0&api=1").Ok();
        Assert.Equal(("ok", 1, 1), ((string)fits["fit"]!, (int)fits["apiVersion"]!, (int)fits["minimumApiVersion"]!));
        Assert.Contains("webdav", fits["features"]!.AsArray().Select(f => (string)f!));
        Assert.DoesNotContain("serverVersion", fits.Text, StringComparison.Ordinal);
        Assert.Equal("serverTooOld", (string)(await program.GetAsync("/client/compatibility?api=2").Ok())["fit"]!);
        Assert.Equal("clientTooOld", (string)(await program.GetAsync("/client/compatibility?api=0").Ok())["fit"]!);

        var admin = await server.SignInAsync();
        await admin.PutAsync("/settings/clients.programs", new { version = 0, value = new { minimumPlakette = "neueste", message = "" } }).Fails(CommonErrors.Invalid);
        await server.ChangeAsync<ProgramRules>(s => s with { MinimumPlakette = "1.6", Message = "Neue Version bei der EDV" });
        await server.ChangeAsync<DriveSettings>(s => s with { Enabled = false });
        var old = await program.GetAsync("/client/compatibility?program=plakette&version=1.5.9&api=1").Ok();
        Assert.Equal(("clientTooOld", "1.6", "Neue Version bei der EDV"), ((string)old["fit"]!, (string)old["minimumVersion"]!, (string)old["message"]!));
        Assert.DoesNotContain("webdav", old["features"]!.AsArray().Select(f => (string)f!));
        Assert.Equal("ok", (string)(await program.GetAsync("/client/compatibility?program=plakette&version=1.6.0-beta&api=1").Ok())["fit"]!);
        Assert.Equal("ok", (string)(await program.GetAsync("/client/compatibility?program=Anderes&version=0.1").Ok())["fit"]!);
        await program.GetAsync("/client/session").Fails(SecurityErrors.SignInRequired);
        var session = await admin.GetAsync("/client/session").Ok();
        Assert.Equal((server.AdminId, ProductInfo.Version), ((string)session["user"]!["id"]!, (string)session["serverVersion"]!));
        Assert.True((bool)session["library"]!["versioning"]!);

        await program.PostAsync("/client/texts", new { items = new[] { new { key = "common.notFound" } } }).Fails(SecurityErrors.SignInRequired);
        await admin.PostAsync("/client/texts", new { items = Array.Empty<object>() }).Fails(CommonErrors.Invalid);
        await admin.PostAsync("/client/texts", new { items = Enumerable.Repeat(new { key = "common.notFound" }, 101) }).Fails(CommonErrors.Invalid);
        var texts = (await admin.PostAsync("/client/texts", new { items = new object[] { new { key = "clients.locked", args = new { name = "Paket.plakette" } }, new { key = "gibt.es.nicht" } } }, ("Accept-Language", "de-AT,de;q=0.9")).Ok())["items"]!.AsArray();
        Assert.Equal(["Paket.plakette ist gerade zum Bearbeiten gesperrt.", "gibt.es.nicht"], texts.Select(t => (string)t!));
    }

    [DbTheory]
    public async Task A_new_numbering_leaves_old_numbers_alone(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        async Task<string> PutAsync(string text) => (await server.PutAsync("Paket.plakette", Samples.Template(text), conflict: UploadConflict.Revision)).Revision;
        Assert.Equal(["1.0", "1.1"], new[] { await PutAsync("a"), await PutAsync("b") });
        await server.ChangeAsync<LibrarySettings>(s => s with { Numbering = RevisionNumbering.MajorOnly });
        Assert.Equal("2.0", await PutAsync("c"));
        await server.ChangeAsync<LibrarySettings>(s => s with { Numbering = RevisionNumbering.MajorMinor });
        Assert.Equal("2.1", await PutAsync("d"));
        var id = (await server.Files().FindAsync(server.System, "Paket.plakette")).Id;
        Assert.Equal(["2.1", "2.0", "1.1", "1.0"], (await server.Files().RevisionsAsync(server.System, id)).Select(r => r.Number));
    }
}
