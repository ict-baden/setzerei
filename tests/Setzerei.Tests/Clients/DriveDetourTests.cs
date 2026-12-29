// SPDX-License-Identifier: MIT
using System.Net;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Clients;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Tests.Approval;
using Setzerei.Tests.Library;
using static Setzerei.Tests.Clients.Drive;

namespace Setzerei.Tests.Clients;

/// <summary>Umwege über Hilfsdateien, Kopieren und Verschieben: Was die Ablage auf dem geraden Weg nicht erlaubt, geht auch so nicht.</summary>
public sealed class DriveDetourTests
{
    private static readonly FolderRight[] Writer = [FolderRight.See, FolderRight.Read, FolderRight.ReadDrafts, FolderRight.Write];

    private static Task<Answer> CopyAsync(Drive drive, string from, string to) => drive.SendAsync("COPY", from, null, ("Destination", "http://localhost/dav" + to));

    private static async Task<IReadOnlyList<DriveRefusal>> RefusalsAsync(SetzereiFixture server, IAccess access) => (await server.Get<ClientService>().StatusAsync(access)).Refusals;

    // ---- Freigabe ----

    [DbTheory]
    public async Task Copying_never_leads_a_draft_around_the_approval(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var server = bench.Server;
        await bench.FolderAsync("Freigabe");
        await server.PutAsync("Freigabe/Entwurf.plakette", Samples.Template("Geheimer Entwurf"));
        var old = await server.PutAsync("Offen/Alt.plakette", Samples.Template("Alt"));
        var (drive, access) = await ConnectAsync(server);

        await CopyAsync(drive, "/Freigabe/Entwurf.plakette", "/Offen/Neu.plakette").Fails(ApprovalErrors.CopyForbidden);
        await CopyAsync(drive, "/Freigabe/Entwurf.plakette", "/Offen/Alt.plakette").Fails(ApprovalErrors.CopyForbidden);
        await CopyAsync(drive, "/Freigabe/Entwurf.plakette", "/Offen/x.tmp").Fails(ApprovalErrors.CopyForbidden);
        await drive.MoveAsync("/Freigabe/Entwurf.plakette", "/Offen/x.tmp").Fails(ApprovalErrors.CopyForbidden);
        await drive.MoveAsync("/Freigabe/Entwurf.plakette", "/Offen/Alt.plakette").Fails(ApprovalErrors.CopyForbidden);
        Assert.Contains(await RefusalsAsync(server, access), r => r is { Path: "Offen/Alt.plakette", Error.Code: "SET-2533" });

        // Der Umweg: neben dem Entwurf eine Hilfsdatei, davon noch eine, und die bekommt woanders einen richtigen Namen.
        await CopyAsync(drive, "/Freigabe/Entwurf.plakette", "/Freigabe/x.tmp").Ok(HttpStatusCode.Created);
        await drive.MoveAsync("/Freigabe/x.tmp", "/Offen/Neu.plakette").Fails(ApprovalErrors.CopyForbidden);
        await drive.MoveAsync("/Freigabe/x.tmp", "/Offen/y.tmp").Ok(HttpStatusCode.Created);
        await drive.MoveAsync("/Offen/y.tmp", "/Offen/Neu.plakette").Fails(ApprovalErrors.CopyForbidden);
        await drive.MoveAsync("/Offen/y.tmp", "/Offen/Alt.plakette").Fails(ApprovalErrors.CopyForbidden);
        await CopyAsync(drive, "/Offen/y.tmp", "/Offen/Neu.plakette").Fails(ApprovalErrors.CopyForbidden);
        await drive.SendAsync("MKCOL", "/Offen/Neu.plakette.sb-1a2b3c4d-AbCdEf").Ok(HttpStatusCode.Created);
        await CopyAsync(drive, "/Freigabe/Entwurf.plakette", "/Offen/Neu.plakette.sb-1a2b3c4d-AbCdEf/Neu.plakette").Ok(HttpStatusCode.Created);
        await drive.MoveAsync("/Offen/Neu.plakette.sb-1a2b3c4d-AbCdEf/Neu.plakette", "/Offen/Neu.plakette").Fails(ApprovalErrors.CopyForbidden);
        // Dass es den Entwurf inzwischen nicht mehr gibt, ändert daran nichts.
        await drive.SendAsync("DELETE", "/Freigabe/Entwurf.plakette").Ok();
        await server.Get<TrashService>().EmptyAsync(server.System);
        await drive.MoveAsync("/Offen/y.tmp", "/Offen/Neu.plakette").Fails(ApprovalErrors.CopyForbidden);

        Assert.Single(await server.Files().RevisionsAsync(server.System, old.Id));
        await server.Files().FindAsync(server.System, "Offen/Neu.plakette").Throws(CommonErrors.NotFound);
        // Wieder im Ordner mit Ablauf ist es ein Entwurf wie jeder andere.
        await drive.MoveAsync("/Offen/y.tmp", "/Freigabe/Neu.plakette").Ok(HttpStatusCode.Created);
        Assert.Null((await server.Files().FindAsync(server.System, "Freigabe/Neu.plakette")).PublishedRevision);

        // Was ein Programm selbst schreibt, ist kein kopierter Entwurf mehr.
        await CopyAsync(drive, "/Freigabe/Neu.plakette", "/Freigabe/z.tmp").Ok();
        await drive.PutAsync("/Freigabe/z.tmp", Samples.Template("Eigenes")).Ok();
        await drive.MoveAsync("/Freigabe/z.tmp", "/Offen/Neu.plakette").Ok(HttpStatusCode.Created);
    }

    [DbTheory]
    public async Task Approved_revisions_can_be_copied_on_every_way(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var server = bench.Server;
        await bench.FolderAsync("Freigabe");
        var released = await bench.ReleasedAsync("Freigabe/Gut.plakette", "Gut");
        var old = await server.PutAsync("Offen/Alt.plakette", Samples.Template("Alt"));
        var (drive, _) = await ConnectAsync(server);
        await CopyAsync(drive, "/Freigabe/Gut.plakette", "/Offen/Alt.plakette").Ok(HttpStatusCode.NoContent);
        Assert.Equal(2, (await server.Files().RevisionsAsync(server.System, old.Id)).Count);
        await CopyAsync(drive, "/Freigabe/Gut.plakette", "/Offen/x.tmp").Ok(HttpStatusCode.Created);
        await drive.MoveAsync("/Offen/x.tmp", "/Offen/Neu.plakette").Ok(HttpStatusCode.Created);

        // Ein Zwischenstand, den es nur für die Person gibt, ist nicht das Freigegebene.
        var token = await drive.LockAsync("/Freigabe/Gut.plakette");
        await drive.PutAsync("/Freigabe/Gut.plakette", Samples.Template("Halb fertig"), ("If", $"(<{token}>)")).Ok();
        await CopyAsync(drive, "/Freigabe/Gut.plakette", "/Offen/Alt.plakette").Fails(ApprovalErrors.CopyForbidden);
        Assert.Equal(2, (await server.Files().RevisionsAsync(server.System, old.Id)).Count);
        Assert.Equal(released.Id, (await server.Files().FindAsync(server.System, "Freigabe/Gut.plakette")).Id);
    }

    [DbTheory]
    public async Task An_editor_saves_an_approved_template_with_a_program_that_deletes_first(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var server = bench.Server;
        await bench.FolderAsync("Freigabe");
        var file = await bench.ReleasedAsync("Freigabe/Paket.plakette", "Eins");
        var (drive, _) = await ConnectAsync(server);
        await drive.SendAsync("DELETE", "/Freigabe/Paket.plakette").Fails(LibraryErrors.DeletePublished); // wirklich löschen darf er sie nicht
        await drive.PutAsync("/Freigabe/Paket.plakette.tmp", Samples.Template("Zwei")).Ok(HttpStatusCode.Created);
        await drive.SendAsync("DELETE", "/Freigabe/Paket.plakette").Ok(HttpStatusCode.NoContent);
        await drive.MoveAsync("/Freigabe/Paket.plakette.tmp", "/Freigabe/Paket.plakette", overwrite: false).Ok(HttpStatusCode.Created);
        var revisions = await server.Files().RevisionsAsync(server.System, file.Id);
        Assert.Equal([(true, false), (false, true)], revisions.Select(r => (r.Latest, r.Published))); // ein neuer Entwurf, das Freigegebene bleibt
        Assert.Equal(0, (await server.Get<TrashService>().ListAsync(server.System, new ListQuery())).Total);
    }

    // ---- Löschen und Verschieben ----

    [Fact]
    public async Task Only_a_helper_file_of_the_same_file_counts_as_saving()
    {
        await using var server = await SetzereiFixture.StartAsync();
        await server.PutAsync("Liste.csv", Samples.Text("1"));
        await server.PutAsync("Brief.csv", Samples.Text("1"));
        var (drive, _) = await ConnectAsync(server, Writer);
        foreach (var side in new[] { "._Liste.csv", ".DS_Store", "~$Liste.csv", ".~lock.Liste.csv#", ".Liste.csv.swp", "Brief.csv.tmp", "Brief.tmp", "Listen.csv.bak", "Neu.csv.tmp" }) await drive.PutAsync("/" + side, Samples.Text("x")).Ok(HttpStatusCode.Created);
        await drive.SendAsync("DELETE", "/Liste.csv").Fails(CommonErrors.Forbidden);
        await drive.SendAsync("DELETE", "/Brief.csv").Ok(HttpStatusCode.NoContent); // dessen neue Fassung liegt daneben

        foreach (var helper in new[] { "Liste.csv.tmp", "Liste.bak", ".Liste.csv.part", "Liste.csv~", "5F3A9C10", "~WRD0001.tmp", ".goutputstream-AB12CD" })
        {
            await drive.PutAsync("/" + helper, Samples.Text("2")).Ok(HttpStatusCode.Created);
            await drive.SendAsync("DELETE", "/Liste.csv").Ok(HttpStatusCode.NoContent);
            await drive.MoveAsync("/" + helper, "/Liste.csv").Ok(HttpStatusCode.Created);
        }
        await drive.SendAsync("DELETE", "/Liste.csv").Fails(CommonErrors.Forbidden);
    }

    [DbTheory]
    public async Task Moving_over_a_file_happens_completely_or_not_at_all(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var server = bench.Server;
        await bench.FolderAsync("Freigabe");
        await bench.ReleasedAsync("Freigabe/Quelle.plakette", "Quelle");
        var target = await server.PutAsync("Offen/Ziel.plakette", Samples.Template("Ziel"));
        var held = await server.PutAsync("Offen/Geholt.plakette", Samples.Template("Geholt"));
        var (drive, _) = await ConnectAsync(server);
        await drive.MoveAsync("/Freigabe/Quelle.plakette", "/Offen/Ziel.plakette").Fails(LibraryErrors.DeletePublished);
        await bench.RefreshAsync();
        await server.Files().CheckOutAsync(bench.Greta, held.Id);
        Assert.Equal((HttpStatusCode)423, (await drive.MoveAsync("/Offen/Geholt.plakette", "/Offen/Ziel.plakette")).Status);
        Assert.Single(await server.Files().RevisionsAsync(server.System, target.Id));

        // Was die Person an der Quelle gerade speichert, kommt mit, und ihre Sperre endet mit der Datei.
        await server.PutAsync("Offen/Eigene.plakette", Samples.Template("Eigene"));
        var token = await drive.LockAsync("/Offen/Eigene.plakette");
        await drive.PutAsync("/Offen/Eigene.plakette", Samples.Template("Eigene neu"), ("If", $"(<{token}>)")).Ok();
        await drive.MoveAsync("/Offen/Eigene.plakette", "/Offen/Ziel.plakette", headers: ("If", $"(<{token}>)")).Ok(HttpStatusCode.NoContent);
        Assert.Contains("Eigene neu", (await drive.SendAsync("GET", "/Offen/Ziel.plakette")).Text, StringComparison.Ordinal);
        Assert.Equal(2, (await server.Files().RevisionsAsync(server.System, target.Id)).Count);
        Assert.Equal(["Geholt.plakette", "Ziel.plakette"], await drive.NamesAsync("/Offen"));
        Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM clients_locks")));
    }

    [DbTheory]
    public async Task A_folder_is_not_renamed_under_an_open_file(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.PutAsync("Versand/Inland/Paket.plakette", Samples.Template("Eins"));
        var (drive, access) = await ConnectAsync(server);
        var (other, colleague) = await ConnectAsync(server);
        var token = await drive.LockAsync("/Versand/Inland/Paket.plakette");
        foreach (var (from, to) in new[] { ("/Versand", "/Export"), ("/Versand/Inland", "/Versand/National"), ("/Versand/Inland", "/Inland") })
        {
            Assert.Equal((HttpStatusCode)423, (await other.MoveAsync(from, to)).Status);
            Assert.Equal((HttpStatusCode)423, (await drive.MoveAsync(from, to)).Status); // auch die eigene Sperre will genannt sein
        }
        var refused = (await RefusalsAsync(server, colleague)).First(r => r.Path == "Export");
        Assert.Equal(("move", LibraryErrors.CheckedOut.Code), (refused.Action, refused.Error.Code)); // mit dem Namen dessen, der sie offen hat

        // Im Browser geht es weiterhin. Speichert das Programm dann unter dem alten Pfad, erfährt die Person, warum es scheitert.
        await server.Folders().UpdateAsync(server.System, await server.FolderAsync("Versand"), new FolderInput { Name = "Export" }, null);
        Assert.Equal(HttpStatusCode.Conflict, (await drive.PutAsync("/Versand/Inland/Paket.plakette", Samples.Template("Zwei"), ("If", $"(<{token}>)"))).Status);
        var lost = Assert.Single(await RefusalsAsync(server, access), r => r.Action == "save");
        Assert.Equal(("Versand/Inland/Paket.plakette", ClientErrors.FolderGone.Code), (lost.Path, lost.Error.Code));
        Assert.Equal(HttpStatusCode.Conflict, (await other.PutAsync("/Versand/Inland/Neu.csv", Samples.Text("x"), ("If", "(<urn:uuid:fremd>)"))).Status);
        Assert.DoesNotContain(await RefusalsAsync(server, colleague), r => r.Action == "save");

        await drive.UnlockAsync("/Export/Inland/Paket.plakette", token).Ok();
        await other.MoveAsync("/Export", "/Versand").Ok(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_file_manager_gets_no_recycle_bin_of_its_own()
    {
        await using var server = await SetzereiFixture.StartAsync();
        await server.PutAsync("Paket.plakette", Samples.Template());
        var (drive, access) = await ConnectAsync(server);
        foreach (var name in new[] { ".Trash-1000", ".Trash", ".Trashes", "$RECYCLE.BIN" }) await drive.SendAsync("MKCOL", "/" + Uri.EscapeDataString(name)).Fails(ClientErrors.NoTrash);
        await drive.MoveAsync("/Paket.plakette", "/.Trash-1000/files/Paket.plakette").Fails(ClientErrors.NoTrash);
        Assert.Equal(ClientErrors.NoTrash.Code, Assert.Single(await RefusalsAsync(server, access)).Error.Code);
        Assert.Equal(["Paket.plakette"], await drive.NamesAsync("/"));
        // Ohne eigenen Papierkorb löscht der Dateimanager richtig, und das ist von Dauer.
        await drive.SendAsync("DELETE", "/Paket.plakette").Ok(HttpStatusCode.NoContent);
        server.Time.Advance(TimeSpan.FromMinutes(11));
        Assert.Empty(await drive.NamesAsync("/"));
        Assert.Equal(1, (await server.Get<TrashService>().ListAsync(server.System, new ListQuery())).Total);
    }

    // ---- Eigenschaften, Gründe, Anmeldung ----

    [Fact]
    public async Task Properties_of_a_folder_need_the_right_to_write()
    {
        await using var server = await SetzereiFixture.StartAsync();
        await server.FolderAsync("Versand");
        static string Set(int from, int count) => $"""<D:propertyupdate xmlns:D="DAV:" xmlns:E="http://example.com/ns"><D:set><D:prop>{string.Concat(Enumerable.Range(from, count).Select(i => $"<E:p{i}>x</E:p{i}>"))}</D:prop></D:set></D:propertyupdate>""";
        var (reader, _) = await ConnectAsync(server, Samples.Reader);
        await reader.SendAsync("PROPPATCH", "/Versand", Set(0, 1)).Fails(CommonErrors.Forbidden);
        var (editor, _) = await ConnectAsync(server);
        await editor.SendAsync("PROPPATCH", "/Versand", Set(0, 20)).Ok(HttpStatusCode.MultiStatus);
        var full = await editor.SendAsync("PROPPATCH", "/Versand", Set(20, 1)).Fails(ClientErrors.TooManyProperties);
        Assert.Contains("20 properties", full.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_reason_of_a_refusal_can_be_read_in_every_language()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var (drive, access) = await ConnectAsync(server);
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE security_users SET language = 'de' WHERE id = @UserId", new { access.Actor.UserId }));
        await drive.PutAsync("/Kaputt.plakette", Samples.Text("kein JSON")).Fails(LibraryErrors.TemplateInvalid);
        var error = Assert.Single(await RefusalsAsync(server, access)).Error;
        var texts = server.Get<ITexts>();
        Assert.Contains("kein gültiges JSON", texts.Get("de", error.Key, error.Args), StringComparison.Ordinal);
        Assert.Contains("not valid JSON", texts.Get("en", error.Key, error.Args), StringComparison.Ordinal);
        Assert.Equal(5, ProductInfo.Languages.Select(l => texts.Get(l, error.Key, error.Args)).Distinct().Count());
    }

    [DbTheory]
    public async Task Refused_sign_ins_are_in_the_audit_log_once_in_a_while(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var (drive, access) = await ConnectAsync(server, device: "Lager-PC");
        async Task<IReadOnlyList<string>> DeniedAsync() => await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT COALESCE(target_name, '') || ' ' || details FROM audit_log WHERE action = 'session.denied' ORDER BY number"));
        var good = drive.Authorization;
        drive.Authorization = Basic(drive.UserName, "AAAAA-BBBBB-CCCCC-DDDDD-EEEEE");
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await drive.SendAsync("PROPFIND", "/", null, ("Depth", "0"))).Status);
        var denied = Assert.Single(await DeniedAsync());
        Assert.Contains("unknown", denied, StringComparison.Ordinal);
        Assert.Contains(drive.UserName, denied, StringComparison.Ordinal);
        Assert.DoesNotContain("AAAAA", denied, StringComparison.Ordinal);

        // Ein anderer Grund und eine spätere Zeit sind eigene Einträge.
        drive.Authorization = good;
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE security_users SET status = 'locked' WHERE id = @UserId", new { access.Actor.UserId }));
        for (var i = 0; i < 3; i++) await drive.SendAsync("PROPFIND", "/", null, ("Depth", "0"));
        Assert.Equal(2, (await DeniedAsync()).Count);
        Assert.StartsWith("Lager-PC ", (await DeniedAsync())[1], StringComparison.Ordinal);
        server.Time.Advance(TimeSpan.FromMinutes(11));
        await drive.SendAsync("PROPFIND", "/", null, ("Depth", "0"));
        Assert.Equal(3, (await DeniedAsync()).Count);
    }

    [Fact]
    public async Task Programs_may_use_fetch_but_web_pages_may_not()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var (drive, _) = await ConnectAsync(server);
        // So fragt das eingebaute fetch von Node.js.
        await drive.PutAsync("/Liste.csv", Samples.Text("1"), ("Sec-Fetch-Mode", "cors")).Ok(HttpStatusCode.Created);
        Assert.Equal("1", (await drive.SendAsync("GET", "/Liste.csv", null, ("Sec-Fetch-Mode", "cors")).Ok()).Text);
        // Ein Browser sagt, woher er kommt; dann hilft auch das richtige Kennwort nicht.
        foreach (var from in new[] { ("Sec-Fetch-Site", "cross-site"), ("Sec-Fetch-Site", "same-origin"), ("Origin", "https://fremd.example"), ("Origin", "null") })
        {
            var answer = await drive.PutAsync("/Liste.csv", Samples.Text("2"), ("Sec-Fetch-Mode", "cors"), from).Fails(CommonErrors.CrossSite);
            Assert.DoesNotContain("WWW-Authenticate", answer.Headers.Keys);
        }
        Assert.Equal("1", (await drive.SendAsync("GET", "/Liste.csv")).Text);
    }
}
